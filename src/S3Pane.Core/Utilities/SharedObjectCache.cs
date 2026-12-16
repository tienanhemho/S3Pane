using S3Pane.Core.Models;

namespace S3Pane.Core.Utilities;

public sealed record CachedDirectoryListing(
    IReadOnlyList<S3ObjectItem> Items,
    string? NextContinuationToken,
    bool IsTruncated,
    DateTimeOffset CachedAtUtc);

/// <summary>
/// Thread-safe, multi-account isolated in-memory LRU+TTL cache shared across
/// Object Browser, Thumbnails, Bottom Preview, Headers, Gallery, and In-App Lightbox.
/// Prevents duplicate HEAD/GET/ListObjectsV2 calls for recently accessed objects and prefixes.
/// </summary>
public sealed class SharedObjectCache
{
    public const long DefaultMaxPayloadBytes = 48L * 1024L * 1024L;
    public const int DefaultMaxMetadataEntries = 512;
    public const int DefaultMaxDirectoryEntries = 128;

    private readonly long _maxPayloadBytes;
    private readonly int _maxMetadataEntries;
    private readonly int _maxDirectoryEntries;
    private readonly TimeSpan _metadataTtl;
    private readonly TimeSpan _payloadTtl;
    private readonly TimeSpan _directoryTtl;

    private readonly object _lock = new();

    private readonly Dictionary<string, LinkedListNode<TimedEntry<ObjectDetailedMetadata>>> _metaMap = [];
    private readonly LinkedList<TimedEntry<ObjectDetailedMetadata>> _metaLru = [];

    private readonly Dictionary<string, LinkedListNode<PayloadEntry>> _payloadMap = [];
    private readonly LinkedList<PayloadEntry> _payloadLru = [];
    private long _currentPayloadBytes;

    private readonly Dictionary<string, LinkedListNode<TimedEntry<CachedDirectoryListing>>> _dirMap = [];
    private readonly LinkedList<TimedEntry<CachedDirectoryListing>> _dirLru = [];

    public SharedObjectCache(
        long maxPayloadBytes = DefaultMaxPayloadBytes,
        int maxMetadataEntries = DefaultMaxMetadataEntries,
        int maxDirectoryEntries = DefaultMaxDirectoryEntries,
        TimeSpan? metadataTtl = null,
        TimeSpan? payloadTtl = null,
        TimeSpan? directoryTtl = null)
    {
        _maxPayloadBytes = Math.Max(1024 * 1024, maxPayloadBytes);
        _maxMetadataEntries = Math.Max(16, maxMetadataEntries);
        _maxDirectoryEntries = Math.Max(8, maxDirectoryEntries);
        _metadataTtl = metadataTtl ?? TimeSpan.FromMinutes(2);
        _payloadTtl = payloadTtl ?? TimeSpan.FromMinutes(5);
        _directoryTtl = directoryTtl ?? TimeSpan.FromMinutes(2);
    }

    public long CurrentPayloadBytes
    {
        get { lock (_lock) return _currentPayloadBytes; }
    }

    // ── HEAD Metadata Cache ──────────────────────────────────────────

    public bool TryGetMetadata(ObjectAddress address, out ObjectDetailedMetadata? metadata)
    {
        var key = MakeMetadataKey(address);
        lock (_lock)
        {
            if (_metaMap.TryGetValue(key, out var node))
            {
                if (DateTimeOffset.UtcNow - node.Value.StoredAtUtc <= _metadataTtl)
                {
                    _metaLru.Remove(node);
                    _metaLru.AddFirst(node);
                    metadata = node.Value.Value;
                    return true;
                }

                _metaLru.Remove(node);
                _metaMap.Remove(key);
            }
        }

        metadata = null;
        return false;
    }

    public void SetMetadata(ObjectDetailedMetadata metadata)
    {
        var key = MakeMetadataKey(metadata.Address);
        lock (_lock)
        {
            if (_metaMap.TryGetValue(key, out var existing))
            {
                _metaLru.Remove(existing);
                _metaMap.Remove(key);
            }

            var node = _metaLru.AddFirst(new TimedEntry<ObjectDetailedMetadata>(
                key, metadata.Address.AccountId, metadata.Address.BucketName, metadata.Address.Key, metadata, DateTimeOffset.UtcNow));
            _metaMap[key] = node;

            while (_metaLru.Count > _maxMetadataEntries && _metaLru.Last is { } oldest)
            {
                _metaLru.RemoveLast();
                _metaMap.Remove(oldest.Value.CacheKey);
            }
        }
    }

    // ── Small Object Payload / Slice Cache ───────────────────────────

    public bool TryGetPayloadSlice(
        ObjectAddress address,
        string? etag,
        int requiredMaxBytes,
        out ObjectPreviewSlice? slice)
    {
        var key = MakePayloadKey(address, etag);
        lock (_lock)
        {
            if (_payloadMap.TryGetValue(key, out var node))
            {
                if (DateTimeOffset.UtcNow - node.Value.StoredAtUtc <= _payloadTtl)
                {
                    var cached = node.Value.Slice;
                    // Reuse cached slice if it holds the entire object OR already fetched at least requiredMaxBytes
                    if (!cached.IsTruncated || cached.Bytes.Length >= requiredMaxBytes)
                    {
                        _payloadLru.Remove(node);
                        _payloadLru.AddFirst(node);
                        slice = cached;
                        return true;
                    }
                }
                else
                {
                    RemovePayloadNode(node);
                }
            }
        }

        slice = null;
        return false;
    }

    public void SetPayloadSlice(ObjectPreviewSlice slice, string? etag)
    {
        var byteLen = slice.Bytes.LongLength;
        if (byteLen <= 0 || byteLen > _maxPayloadBytes / 2)
        {
            return;
        }

        var key = MakePayloadKey(slice.Address, etag);
        lock (_lock)
        {
            if (_payloadMap.TryGetValue(key, out var existing))
            {
                // Keep whichever slice holds more data
                if (!existing.Value.Slice.IsTruncated && slice.IsTruncated)
                {
                    return;
                }

                RemovePayloadNode(existing);
            }

            var entry = new PayloadEntry(
                key, slice.Address.AccountId, slice.Address.BucketName, slice.Address.Key,
                slice, byteLen, DateTimeOffset.UtcNow);
            var node = _payloadLru.AddFirst(entry);
            _payloadMap[key] = node;
            _currentPayloadBytes += byteLen;

            while (_currentPayloadBytes > _maxPayloadBytes && _payloadLru.Last is { } oldest && _payloadLru.Count > 1)
            {
                RemovePayloadNode(oldest);
            }
        }
    }

    // ── Directory Listing Cache ──────────────────────────────────────

    public bool TryGetDirectoryListing(Guid accountId, string bucketName, string prefix, out CachedDirectoryListing? listing)
    {
        var normalized = S3PathHelper.NormalizePrefix(prefix);
        var key = MakeDirectoryKey(accountId, bucketName, normalized);
        lock (_lock)
        {
            if (_dirMap.TryGetValue(key, out var node))
            {
                if (DateTimeOffset.UtcNow - node.Value.StoredAtUtc <= _directoryTtl)
                {
                    _dirLru.Remove(node);
                    _dirLru.AddFirst(node);
                    listing = node.Value.Value;
                    return true;
                }

                _dirLru.Remove(node);
                _dirMap.Remove(key);
            }
        }

        listing = null;
        return false;
    }

    public void SetDirectoryListing(
        Guid accountId,
        string bucketName,
        string prefix,
        IReadOnlyList<S3ObjectItem> items,
        string? nextContinuationToken,
        bool isTruncated)
    {
        var normalized = S3PathHelper.NormalizePrefix(prefix);
        var key = MakeDirectoryKey(accountId, bucketName, normalized);
        var snapshot = new CachedDirectoryListing(items.ToArray(), nextContinuationToken, isTruncated, DateTimeOffset.UtcNow);

        lock (_lock)
        {
            if (_dirMap.TryGetValue(key, out var existing))
            {
                _dirLru.Remove(existing);
                _dirMap.Remove(key);
            }

            var node = _dirLru.AddFirst(new TimedEntry<CachedDirectoryListing>(
                key, accountId, bucketName, normalized, snapshot, DateTimeOffset.UtcNow));
            _dirMap[key] = node;

            while (_dirLru.Count > _maxDirectoryEntries && _dirLru.Last is { } oldest)
            {
                _dirLru.RemoveLast();
                _dirMap.Remove(oldest.Value.CacheKey);
            }
        }
    }

    // ── Targeted Invalidation ────────────────────────────────────────

    public void InvalidateObject(Guid accountId, string bucketName, string key)
    {
        var normalizedKey = key.Replace('\\', '/').TrimStart('/');
        lock (_lock)
        {
            foreach (var node in _metaLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase) &&
                         e.KeyOrPrefix.Equals(normalizedKey, StringComparison.Ordinal)).ToList())
            {
                if (_metaMap.Remove(node.CacheKey, out var listNode))
                {
                    _metaLru.Remove(listNode);
                }
            }

            foreach (var entry in _payloadLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase) &&
                         e.ObjectKey.Equals(normalizedKey, StringComparison.Ordinal)).ToList())
            {
                if (_payloadMap.TryGetValue(entry.CacheKey, out var listNode))
                {
                    RemovePayloadNode(listNode);
                }
            }

            // Invalidate any cached parent directory listing that could contain this key
            foreach (var dir in _dirLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase) &&
                         S3PathHelper.IsKeyUnderPrefix(e.KeyOrPrefix, normalizedKey)).ToList())
            {
                if (_dirMap.Remove(dir.CacheKey, out var listNode))
                {
                    _dirLru.Remove(listNode);
                }
            }
        }
    }

    public void InvalidatePrefix(Guid accountId, string bucketName, string prefix)
    {
        var normalized = S3PathHelper.NormalizePrefix(prefix);
        var key = MakeDirectoryKey(accountId, bucketName, normalized);
        lock (_lock)
        {
            if (_dirMap.Remove(key, out var listNode))
            {
                _dirLru.Remove(listNode);
            }
        }
    }

    public void InvalidateBucket(Guid accountId, string bucketName)
    {
        lock (_lock)
        {
            foreach (var item in _metaLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                if (_metaMap.Remove(item.CacheKey, out var node)) _metaLru.Remove(node);
            }

            foreach (var item in _payloadLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                if (_payloadMap.TryGetValue(item.CacheKey, out var node)) RemovePayloadNode(node);
            }

            foreach (var item in _dirLru.Where(e =>
                         e.AccountId == accountId &&
                         e.Bucket.Equals(bucketName, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                if (_dirMap.Remove(item.CacheKey, out var node)) _dirLru.Remove(node);
            }
        }
    }

    public void InvalidateAccount(Guid accountId)
    {
        lock (_lock)
        {
            foreach (var item in _metaLru.Where(e => e.AccountId == accountId).ToList())
            {
                if (_metaMap.Remove(item.CacheKey, out var node)) _metaLru.Remove(node);
            }

            foreach (var item in _payloadLru.Where(e => e.AccountId == accountId).ToList())
            {
                if (_payloadMap.TryGetValue(item.CacheKey, out var node)) RemovePayloadNode(node);
            }

            foreach (var item in _dirLru.Where(e => e.AccountId == accountId).ToList())
            {
                if (_dirMap.Remove(item.CacheKey, out var node)) _dirLru.Remove(node);
            }
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _metaMap.Clear();
            _metaLru.Clear();
            _payloadMap.Clear();
            _payloadLru.Clear();
            _currentPayloadBytes = 0;
            _dirMap.Clear();
            _dirLru.Clear();
        }
    }

    private void RemovePayloadNode(LinkedListNode<PayloadEntry> node)
    {
        _payloadLru.Remove(node);
        _payloadMap.Remove(node.Value.CacheKey);
        _currentPayloadBytes -= node.Value.SizeBytes;
    }

    private static string MakeMetadataKey(ObjectAddress a) =>
        $"{a.AccountId:D}|{a.BucketName}|{a.Key}|{a.VersionId ?? string.Empty}";

    private static string MakePayloadKey(ObjectAddress a, string? etag) =>
        $"{a.AccountId:D}|{a.BucketName}|{a.Key}|{etag ?? string.Empty}|{a.VersionId ?? string.Empty}";

    private static string MakeDirectoryKey(Guid accountId, string bucketName, string normalizedPrefix) =>
        $"{accountId:D}|{bucketName}|{normalizedPrefix}";

    private sealed record TimedEntry<T>(
        string CacheKey,
        Guid AccountId,
        string Bucket,
        string KeyOrPrefix,
        T Value,
        DateTimeOffset StoredAtUtc);

    private sealed record PayloadEntry(
        string CacheKey,
        Guid AccountId,
        string Bucket,
        string ObjectKey,
        ObjectPreviewSlice Slice,
        long SizeBytes,
        DateTimeOffset StoredAtUtc);
}
