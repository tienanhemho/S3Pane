using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;

namespace S3Desk.App.Services;

/// <summary>
/// Zero-trust, multi-account thumbnail pipeline with encoded-byte L1 RAM LRU cache:
/// - L1 RAM LRU stores sanitized re-encoded PNG byte[] (24 MB cap ~ 1,200 thumbnails) rather than shared Bitmaps.
///   Each visible card decodes and owns its own lightweight Bitmap and disposes it when leaving the viewport,
///   completely eliminating any use-after-dispose crash when LRU evicts old entries across multiple tabs!
/// - Integrates with SharedObjectCache: shares downloaded image bytes (<= 8 MB) across Thumbnail,
///   Bottom Preview, Gallery, and In-App Lightbox with zero duplicate S3 GET requests.
/// - L2 Sanitized Disk Cache (optional, SHA-256 isolated per account/bucket/key/ETag/width).
/// </summary>
public sealed class ThumbnailPipelineService : IDisposable
{
    private const long MaxRamEncodedBytes = 24L * 1024L * 1024L;
    private const long SharedPayloadReuseThresholdBytes = 8L * 1024L * 1024L;
    private const int MaxConcurrentDownloads = 4;

    private readonly IMultiAccountConnectionPool _pool;
    private readonly IThumbnailDiskStore _diskStore;
    private readonly SharedObjectCache _sharedCache;
    private readonly IActivityLogger _logger;
    private readonly SemaphoreSlim _downloadGate = new(MaxConcurrentDownloads, MaxConcurrentDownloads);

    private readonly object _lruLock = new();
    private readonly Dictionary<string, LinkedListNode<EncodedEntry>> _lruMap = [];
    private readonly LinkedList<EncodedEntry> _lruList = new();
    private long _currentRamBytes;
    private int _diskWritesSinceCleanup;
    private long _cacheGeneration;
    private int _disposed;
    private readonly CancellationTokenSource _disposeCts = new();

    private readonly ConcurrentDictionary<string, Lazy<SharedWork>> _inFlight = new();

    public ViewerAndSecuritySettings CurrentSettings { get; private set; } = new();

    public ThumbnailPipelineService(
        IMultiAccountConnectionPool pool,
        IThumbnailDiskStore diskStore,
        SharedObjectCache sharedCache,
        IActivityLogger logger)
    {
        _pool = pool;
        _diskStore = diskStore;
        _sharedCache = sharedCache;
        _logger = logger;
    }

    public void UpdateSettings(ViewerAndSecuritySettings settings)
    {
        CurrentSettings = settings;
        if (settings.ThumbnailsRamOnly)
        {
            Interlocked.Increment(ref _cacheGeneration);
            _ = _diskStore.ClearAllAsync();
        }
    }

    public bool IsEligibleForThumbnail(S3ObjectItem item, bool requesterPays)
    {
        var cfg = CurrentSettings;
        if (!cfg.EnableThumbnails || item.IsPrefix)
        {
            return false;
        }

        if (item.SizeBytes <= 0 || item.SizeBytes > cfg.MaxThumbnailSourceBytes)
        {
            return false;
        }

        if (requesterPays && cfg.SkipThumbnailsOnRequesterPays)
        {
            return false;
        }

        if (FileSecurityGuard.IsGlacierArchivedStorageClass(item.StorageClass, cfg.SkipThumbnailsOnGlacierIr))
        {
            return false;
        }

        return FileSecurityGuard.IsSafeRasterImageExtension(item.Name);
    }

    /// <summary>
    /// Fast synchronous L1 hit returning a freshly decoded Bitmap owned exclusively by the caller.
    /// </summary>
    public Bitmap? TryCreateBitmapFromMemory(AccountProfile account, S3ObjectItem item, int targetWidth)
    {
        var key = _diskStore.ComputeCacheKey(account.Id, item.BucketName, item.Key, item.ETag, Math.Clamp(targetWidth, 64, 512));
        var encoded = TryGetLru(key);
        return encoded is { Length: > 0 } ? DecodeSafeFromSanitizedBytes(encoded) : null;
    }

    /// <summary>
    /// Returns a freshly decoded Bitmap owned exclusively by the caller (disposed when card leaves viewport).
    /// </summary>
    public async Task<Bitmap?> GetOrLoadThumbnailAsync(
        AccountProfile account,
        S3ObjectItem item,
        int targetWidth,
        bool requesterPays,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsEligibleForThumbnail(item, requesterPays))
        {
            return null;
        }

        var clampedWidth = Math.Clamp(targetWidth, 64, 512);
        var cacheKey = _diskStore.ComputeCacheKey(account.Id, item.BucketName, item.Key, item.ETag, clampedWidth);

        try
        {
            if (TryGetLru(cacheKey) is { Length: > 0 } ramEncoded)
            {
                return await Task.Run(() => DecodeSafeFromSanitizedBytes(ramEncoded), ct);
            }

            // Lazy<SharedWork> guarantees only ONE download starts per key, and ref-counted cancellation
            // aborts scrolled-off downloads immediately when all waiters leave the viewport!
            var lazy = _inFlight.GetOrAdd(cacheKey, _ => new Lazy<SharedWork>(() =>
            {
                var work = new SharedWork(_disposeCts.Token);
                work.Task = LoadCleanThumbBytesAsync(account, item, clampedWidth, cacheKey, requesterPays, work);
                return work;
            }));

            var shared = lazy.Value;
            shared.AddWaiter();
            try
            {
                var encodedBytes = await shared.Task.WaitAsync(ct);
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || encodedBytes is not { Length: > 0 })
                {
                    return null;
                }

                return await Task.Run(() => DecodeSafeFromSanitizedBytes(encodedBytes), ct);
            }
            finally
            {
                shared.ReleaseWaiter();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<byte[]?> LoadCleanThumbBytesAsync(
        AccountProfile account,
        S3ObjectItem item,
        int targetWidth,
        string cacheKey,
        bool requesterPays,
        SharedWork work)
    {
        var workCt = work.Token;
        var startGeneration = Volatile.Read(ref _cacheGeneration);

        try
        {
            var cfg = CurrentSettings;

            // 1) L2 Sanitized Disk Cache check
            if (!cfg.ThumbnailsRamOnly)
            {
                var diskBytes = await Task.Run(() => _diskStore.TryRead(cacheKey, cfg.ThumbnailDiskCacheTtl), workCt);
                if (diskBytes is { Length: > 0 })
                {
                    if (Volatile.Read(ref _cacheGeneration) == startGeneration && Volatile.Read(ref _disposed) == 0)
                    {
                        PutLru(cacheKey, diskBytes);
                    }

                    return diskBytes;
                }
            }

            // 2) Check SharedObjectCache first — reuse full image bytes if Preview/Gallery/Lightbox already loaded it!
            byte[]? rawBytes = null;
            if (_sharedCache.TryGetPayloadSlice(item.Address, item.ETag, (int)Math.Min(item.SizeBytes, int.MaxValue), out var sharedSlice) &&
                sharedSlice is { IsTruncated: false, Bytes.Length: > 0 })
            {
                rawBytes = sharedSlice.Bytes;
            }

            if (rawBytes is null)
            {
                var session = _pool.GetSession(account.Id);
                if (session is null)
                {
                    return null;
                }

                await _downloadGate.WaitAsync(workCt);
                try
                {
                    workCt.ThrowIfCancellationRequested();
                    if (TryGetLru(cacheKey) is { Length: > 0 } alreadyCached)
                    {
                        return alreadyCached;
                    }

                    rawBytes = await DownloadCappedAsync(session, item.Address, cfg.MaxThumbnailSourceBytes, requesterPays, workCt);
                }
                finally
                {
                    try { _downloadGate.Release(); } catch (ObjectDisposedException) { }
                }
            }

            if (rawBytes is null || rawBytes.Length == 0 || workCt.IsCancellationRequested)
            {
                return null;
            }

            // 3) Gate: Magic bytes & pixel dimension bomb inspection BEFORE touching native decoder
            var headerInfo = ImageHeaderInspector.Inspect(rawBytes);
            if (!headerInfo.IsSafeDimensions)
            {
                _logger.LogWarning(
                    account.Id,
                    account.DisplayName,
                    "Security:ThumbnailRejected",
                    headerInfo.RejectionReason ?? "Rejected unsafe image header.",
                    bucket: item.BucketName,
                    key: item.Key);
                return null;
            }

            // Share verified raw bytes (<= 8 MB) only if cache wasn't cleared while downloading
            if (rawBytes.LongLength <= SharedPayloadReuseThresholdBytes &&
                Volatile.Read(ref _cacheGeneration) == startGeneration &&
                Volatile.Read(ref _disposed) == 0)
            {
                _sharedCache.SetPayloadSlice(
                    new ObjectPreviewSlice(item.Address, S3PathHelper.GuessContentType(item.Key), rawBytes.LongLength, rawBytes, IsTruncated: false),
                    item.ETag);
            }

            // 4) Decode strictly bounded (NEVER upscale extreme 1x16384 aspect ratios!) + re-encode clean PNG
            var cleanBytes = await Task.Run(() => DownsampleAndSanitizeToPng(rawBytes, headerInfo, targetWidth), workCt);
            if (cleanBytes is not { Length: > 0 })
            {
                return null;
            }

            // Re-check live settings & generation counter so RAM-only toggle or ClearCacheAsync can never be violated by an in-flight download
            var liveCfg = CurrentSettings;
            if (Volatile.Read(ref _cacheGeneration) != startGeneration || Volatile.Read(ref _disposed) != 0)
            {
                return cleanBytes;
            }

            PutLru(cacheKey, cleanBytes);

            if (!liveCfg.ThumbnailsRamOnly)
            {
                var capturedGen = startGeneration;
                _ = Task.Run(async () =>
                {
                    if (Volatile.Read(ref _cacheGeneration) != capturedGen ||
                        Volatile.Read(ref _disposed) != 0 ||
                        CurrentSettings.ThumbnailsRamOnly)
                    {
                        return;
                    }

                    _diskStore.WriteAtomic(cacheKey, cleanBytes);
                    if (Interlocked.Increment(ref _diskWritesSinceCleanup) % 30 == 0)
                    {
                        await _diskStore.EnforceBudgetAsync(liveCfg.ThumbnailDiskCacheMaxBytes, liveCfg.ThumbnailDiskCacheTtl);
                    }
                });
            }

            return cleanBytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (_inFlight.TryGetValue(cacheKey, out var currentLazy) && currentLazy.IsValueCreated && ReferenceEquals(currentLazy.Value, work))
            {
                _inFlight.TryRemove(new KeyValuePair<string, Lazy<SharedWork>>(cacheKey, currentLazy));
            }

            work.Dispose();
        }
    }

    private static async Task<byte[]?> DownloadCappedAsync(
        IS3AccountSession session,
        ObjectAddress address,
        long maxBytes,
        bool requesterPays,
        CancellationToken callerCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        await using var remote = await session.OpenReadStreamAsync(address, requesterPays, cts.Token);
        using var ms = new MemoryStream();
        var buffer = new byte[32_768];
        long total = 0;

        while (true)
        {
            var read = await remote.ReadAsync(buffer.AsMemory(), cts.Token);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    internal static byte[]? DownsampleAndSanitizeToPng(byte[] rawBytes, ImageHeaderInfo headerInfo, int targetMaxSide)
    {
        try
        {
            var clampedMax = Math.Clamp(targetMaxSide, 64, 512);
            using var inputMs = new MemoryStream(rawBytes, writable: false);
            Bitmap decoded;

            // CRITICAL SECURITY: NEVER upscale! Always bound by the LARGER dimension so a 1x16384 PNG
            // decodes to 1x256 (~1 KB RAM) instead of upscaling to 256x4,194,304 (~4.3 GB native OOM)!
            if (headerInfo.Width > 0 && headerInfo.Height > 0 &&
                headerInfo.Width <= clampedMax && headerInfo.Height <= clampedMax)
            {
                decoded = new Bitmap(inputMs);
            }
            else if (headerInfo.Height > headerInfo.Width && headerInfo.Height > 0)
            {
                var safeHeight = Math.Min(clampedMax, headerInfo.Height);
                decoded = Bitmap.DecodeToHeight(inputMs, safeHeight, BitmapInterpolationMode.MediumQuality);
            }
            else
            {
                var safeWidth = headerInfo.Width > 0 ? Math.Min(clampedMax, headerInfo.Width) : clampedMax;
                decoded = Bitmap.DecodeToWidth(inputMs, safeWidth, BitmapInterpolationMode.MediumQuality);
            }

            using (decoded)
            {
                using var cleanMs = new MemoryStream();
                decoded.Save(cleanMs, new PngBitmapEncoderOptions());
                return cleanMs.ToArray();
            }
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? DecodeSafeFromSanitizedBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private byte[]? TryGetLru(string key)
    {
        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                return node.Value.EncodedBytes;
            }

            return null;
        }
    }

    private void PutLru(string key, byte[] encodedBytes)
    {
        var byteLen = encodedBytes.LongLength;
        if (byteLen <= 0 || byteLen > MaxRamEncodedBytes / 2)
        {
            return;
        }

        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var existing))
            {
                _lruList.Remove(existing);
                _currentRamBytes -= existing.Value.EncodedBytes.LongLength;
                _lruMap.Remove(key);
            }

            var node = _lruList.AddFirst(new EncodedEntry(key, encodedBytes));
            _lruMap[key] = node;
            _currentRamBytes += byteLen;

            while (_currentRamBytes > MaxRamEncodedBytes && _lruList.Last is { } oldest && _lruList.Count > 1)
            {
                _lruList.RemoveLast();
                _lruMap.Remove(oldest.Value.Key);
                _currentRamBytes -= oldest.Value.EncodedBytes.LongLength;
            }
        }
    }

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _cacheGeneration);
        lock (_lruLock)
        {
            _lruList.Clear();
            _lruMap.Clear();
            _currentRamBytes = 0;
        }

        _sharedCache.ClearAll();
        await _diskStore.ClearAllAsync(ct);
    }

    public ThumbnailCacheStats GetCacheStats()
    {
        int memCount;
        long memBytes;
        lock (_lruLock)
        {
            memCount = _lruMap.Count;
            memBytes = _currentRamBytes;
        }

        var (diskCount, diskBytes) = _diskStore.GetDiskStats();
        return new ThumbnailCacheStats(memCount, memBytes, diskCount, diskBytes);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _cacheGeneration);
        try { _disposeCts.Cancel(); } catch { /* ignore */ }
        _disposeCts.Dispose();
        lock (_lruLock)
        {
            _lruList.Clear();
            _lruMap.Clear();
            _currentRamBytes = 0;
        }
    }

    private sealed class SharedWork(CancellationToken disposeToken) : IDisposable
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
        private int _waiters;
        private int _disposed;

        public Task<byte[]?> Task { get; set; } = System.Threading.Tasks.Task.FromResult<byte[]?>(null);
        public CancellationToken Token => _cts.Token;

        public void AddWaiter() => Interlocked.Increment(ref _waiters);

        public void ReleaseWaiter()
        {
            if (Interlocked.Decrement(ref _waiters) <= 0 && Volatile.Read(ref _disposed) == 0)
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cts.Dispose();
            }
        }
    }

    private sealed record EncodedEntry(string Key, byte[] EncodedBytes);
}
