using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.TransferEngine;

public sealed class TransferQueueService : ITransferQueueService
{
    public const string PartialDownloadExtension = ".s3panepart";

    private readonly IMultiAccountConnectionPool _pool;
    private readonly ICrossAccountStreamCopier _streamCopier;
    private readonly IBandwidthThrottler _throttler;
    private readonly ITransferRepository? _repository;
    private readonly ISettingsRepository? _settingsRepository;
    private readonly ICredentialVault? _vault;
    private readonly IActivityLogger _logger;
    private readonly IS3ErrorClassifier? _errorClassifier;

    private readonly ConcurrentDictionary<Guid, ManagedJob> _jobs = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _accountLocks = new();
    private readonly ConcurrentDictionary<Guid, Task> _runningTasks = new();
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SemaphoreSlim _slotChanged = new(0, 1);
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly SemaphoreSlim _configCacheLock = new(1, 1);
    private readonly Task _dispatcherTask;

    private HeaderRulesConfig? _cachedHeaderConfig;
    private SecurityAndEncryptionConfig? _cachedSecurityConfig;
    private ViewerAndSecuritySettings? _cachedViewerSettings;
    private int _globalConcurrencyLimit = 6;
    private int _activeWorkers;

    public const int DefaultMaxTransientRetries = 3;
    public int MaxTransientRetries { get; set; } = DefaultMaxTransientRetries;
    public int TransientRetryBaseDelayMs { get; set; } = 1000;

    public event EventHandler<TransferJobSnapshot>? JobUpdated;

    public int GlobalConcurrencyLimit
    {
        get => Volatile.Read(ref _globalConcurrencyLimit);
        set
        {
            Volatile.Write(ref _globalConcurrencyLimit, Math.Clamp(value, 1, 64));
            SignalSlotAvailable();
        }
    }

    public double CurrentTotalBytesPerSecond =>
        _jobs.Values
            .Where(j => j.Snapshot.Status == TransferStatus.Running)
            .Sum(j => j.Snapshot.BytesPerSecond);

    public TransferQueueService(
        IMultiAccountConnectionPool pool,
        ICrossAccountStreamCopier streamCopier,
        IBandwidthThrottler throttler,
        IActivityLogger logger,
        ITransferRepository? repository = null,
        ISettingsRepository? settingsRepository = null,
        ICredentialVault? vault = null,
        IS3ErrorClassifier? errorClassifier = null)
    {
        _pool = pool;
        _streamCopier = streamCopier;
        _throttler = throttler;
        _logger = logger;
        _repository = repository;
        _settingsRepository = settingsRepository;
        _vault = vault;
        _errorClassifier = errorClassifier;

        _dispatcherTask = Task.Run(DispatcherLoopAsync);
    }

    public async Task RestorePersistedJobsAsync(CancellationToken ct = default)
    {
        if (_repository is null)
        {
            return;
        }

        var persisted = await _repository.GetActiveOrPausedJobsAsync(ct);
        foreach (var snapshot in persisted)
        {
            var managed = new ManagedJob(snapshot);
            if (_jobs.TryAdd(snapshot.Id, managed))
            {
                Publish(snapshot);
            }
        }
    }

    public TransferJobSnapshot Enqueue(TransferJobRequest request)
    {
        var snapshot = new TransferJobSnapshot
        {
            Id = Guid.NewGuid(),
            Request = request,
            Status = TransferStatus.Queued,
            TotalBytes = request.TotalBytes,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        var managed = new ManagedJob(snapshot);
        _jobs[snapshot.Id] = managed;
        PublishAndPersist(snapshot);
        _queue.Writer.TryWrite(snapshot.Id);
        return snapshot;
    }

    public void Pause(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var managed))
        {
            return;
        }

        if (managed.Snapshot.Status is not (TransferStatus.Running or TransferStatus.Queued))
        {
            return;
        }

        managed.PauseRequested = true;
        managed.Cts.Cancel();

        if (managed.Snapshot.Status == TransferStatus.Queued)
        {
            managed.Snapshot = managed.Snapshot with
            {
                Status = TransferStatus.Paused,
                BytesPerSecond = 0
            };
            PublishAndPersist(managed.Snapshot);
        }
    }

    public void Resume(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var managed))
        {
            return;
        }

        if (managed.Snapshot.Status is not (TransferStatus.Paused or TransferStatus.Failed))
        {
            return;
        }

        managed.ResetForResume();
        managed.Snapshot = managed.Snapshot with
        {
            Status = TransferStatus.Queued,
            ErrorMessage = null,
            BytesPerSecond = 0
        };
        PublishAndPersist(managed.Snapshot);
        _queue.Writer.TryWrite(jobId);
    }

    public void Cancel(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var managed))
        {
            return;
        }

        managed.PauseRequested = false;
        managed.CancelRequested = true;
        managed.Cts.Cancel();

        if (managed.Snapshot.Status is TransferStatus.Queued or TransferStatus.Paused)
        {
            _ = CleanupCancelledArtifactsAsync(managed.Snapshot);
            managed.Snapshot = managed.Snapshot with
            {
                Status = TransferStatus.Cancelled,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                BytesPerSecond = 0
            };
            PublishAndPersist(managed.Snapshot);
        }
    }

    public void Retry(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var existing))
        {
            return;
        }

        if (existing.Snapshot.Status == TransferStatus.Failed &&
            (!string.IsNullOrEmpty(existing.Snapshot.UploadId) ||
             existing.Snapshot.Request.Direction == TransferDirection.Download))
        {
            Resume(jobId);
            return;
        }

        Enqueue(existing.Snapshot.Request);
    }

    public void PauseAll()
    {
        foreach (var (id, managed) in _jobs)
        {
            if (managed.Snapshot.Status is TransferStatus.Running or TransferStatus.Queued)
            {
                Pause(id);
            }
        }
    }

    public void ResumeAll()
    {
        foreach (var (id, managed) in _jobs)
        {
            if (managed.Snapshot.Status == TransferStatus.Paused)
            {
                Resume(id);
            }
        }
    }

    public void RetryAllFailed()
    {
        var failedIds = _jobs
            .Where(kv => kv.Value.Snapshot.Status == TransferStatus.Failed)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var id in failedIds)
        {
            Retry(id);
        }
    }

    public void ClearFinished()
    {
        foreach (var (id, managed) in _jobs)
        {
            if (managed.Snapshot.Status is TransferStatus.Completed or TransferStatus.Cancelled or TransferStatus.Failed)
            {
                _jobs.TryRemove(id, out _);
            }
        }

        if (_repository is not null)
        {
            _ = DeleteFinishedSerializedAsync();
        }
    }

    public void InvalidateCachedConfigs()
    {
        _cachedHeaderConfig = null;
        _cachedSecurityConfig = null;
        _cachedViewerSettings = null;
    }

    public IReadOnlyList<TransferJobSnapshot> GetAllJobs() =>
        _jobs.Values
            .Select(j => j.Snapshot)
            .OrderByDescending(s => s.CreatedAtUtc)
            .ToArray();

    private void SignalSlotAvailable()
    {
        try
        {
            if (_slotChanged.CurrentCount == 0)
            {
                _slotChanged.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signaled
        }
        catch (ObjectDisposedException)
        {
            // Shutting down
        }
    }

    private async Task DispatcherLoopAsync()
    {
        try
        {
            await foreach (var jobId in _queue.Reader.ReadAllAsync(_shutdownCts.Token))
            {
                if (!_jobs.TryGetValue(jobId, out var managed) ||
                    managed.Cts.IsCancellationRequested ||
                    managed.Snapshot.Status != TransferStatus.Queued ||
                    _runningTasks.ContainsKey(jobId))
                {
                    continue;
                }

                while (Volatile.Read(ref _activeWorkers) >= Volatile.Read(ref _globalConcurrencyLimit))
                {
                    await _slotChanged.WaitAsync(_shutdownCts.Token);
                }

                // Re-check status in case the job was paused/cancelled/completed or already started while awaiting a slot
                if (managed.Cts.IsCancellationRequested ||
                    managed.Snapshot.Status != TransferStatus.Queued ||
                    _runningTasks.ContainsKey(jobId))
                {
                    continue;
                }

                Interlocked.Increment(ref _activeWorkers);
                _runningTasks[jobId] = Task.Run(() => RunJobAndReleaseSlotAsync(jobId, managed));
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task RunJobAndReleaseSlotAsync(Guid jobId, ManagedJob managed)
    {
        try
        {
            await ExecuteJobAsync(managed);
        }
        finally
        {
            _runningTasks.TryRemove(jobId, out _);
            Interlocked.Decrement(ref _activeWorkers);
            SignalSlotAvailable();
        }
    }

    private async Task ExecuteJobAsync(ManagedJob managed)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, managed.Cts.Token);
        var ct = linkedCts.Token;
        var req = managed.Snapshot.Request;
        var sw = Stopwatch.StartNew();
        var startingBytes = managed.Snapshot.BytesTransferred;

        managed.Snapshot = managed.Snapshot with
        {
            Status = TransferStatus.Running,
            StartedAtUtc = managed.Snapshot.StartedAtUtc ?? DateTimeOffset.UtcNow,
            ErrorMessage = null
        };
        PublishAndPersist(managed.Snapshot);

        var throttleAccountId = req.Direction == TransferDirection.Download
            ? (req.SourceAccountId ?? req.DestinationAccountId)
            : (req.DestinationAccountId ?? req.SourceAccountId);
        SemaphoreSlim? accountGate = null;

        try
        {
            if (throttleAccountId is Guid accId)
            {
                var maxPerAccount = _pool.GetSession(accId)?.Profile.MaxConcurrentTransfers ?? 4;
                accountGate = _accountLocks.GetOrAdd(accId, _ => new SemaphoreSlim(Math.Clamp(maxPerAccount, 1, 32)));
                await accountGate.WaitAsync(ct);
            }

            var lastReportTick = Environment.TickCount64;
            IProgress<long> progress = new SynchronousProgress<long>(bytes =>
            {
                var snap = managed.Snapshot;
                if (snap.Status != TransferStatus.Running)
                {
                    return;
                }

                var nowTick = Environment.TickCount64;
                if (nowTick - lastReportTick < 120 && bytes < snap.TotalBytes)
                {
                    return;
                }

                lastReportTick = nowTick;
                var deltaBytes = Math.Max(0, bytes - startingBytes);
                var elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                managed.Snapshot = snap with
                {
                    BytesTransferred = bytes,
                    BytesPerSecond = deltaBytes / elapsedSec
                };
                Publish(managed.Snapshot);
            });

            switch (req.Direction)
            {
                case TransferDirection.Upload:
                    await RunResumableUploadAsync(managed, progress, ct);
                    break;
                case TransferDirection.Download:
                    await RunResumableDownloadAsync(managed, progress, ct);
                    break;
                case TransferDirection.SameAccountCopy:
                case TransferDirection.SameAccountMove:
                    await RunSameAccountCopyAsync(managed, progress, ct);
                    break;
                case TransferDirection.CrossAccountStreamCopy:
                case TransferDirection.CrossAccountStreamMove:
                    await RunCrossAccountStreamCopyAsync(managed, progress, ct);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported transfer direction: {req.Direction}");
            }

            managed.Snapshot = managed.Snapshot with
            {
                Status = TransferStatus.Completed,
                BytesTransferred = Math.Max(managed.Snapshot.BytesTransferred, managed.Snapshot.TotalBytes),
                TotalBytes = Math.Max(managed.Snapshot.BytesTransferred, managed.Snapshot.TotalBytes),
                BytesPerSecond = 0,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };
            PublishAndPersist(managed.Snapshot);
        }
        catch (OperationCanceledException)
        {
            if (managed.PauseRequested || _shutdownCts.IsCancellationRequested)
            {
                managed.Snapshot = managed.Snapshot with
                {
                    Status = TransferStatus.Paused,
                    BytesPerSecond = 0
                };
                PublishAndPersist(managed.Snapshot);
            }
            else
            {
                await CleanupCancelledArtifactsAsync(managed.Snapshot);
                managed.Snapshot = managed.Snapshot with
                {
                    Status = TransferStatus.Cancelled,
                    BytesPerSecond = 0,
                    CompletedAtUtc = DateTimeOffset.UtcNow
                };
                PublishAndPersist(managed.Snapshot);
            }
        }
        catch (Exception ex)
        {
            managed.Snapshot = managed.Snapshot with
            {
                Status = TransferStatus.Failed,
                BytesPerSecond = 0,
                ErrorMessage = ex.Message,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };
            PublishAndPersist(managed.Snapshot);

            _logger.LogError(
                req.DestinationAccountId ?? req.SourceAccountId,
                req.DestinationAccountName,
                req.Direction.ToString(),
                $"Transfer failed ({req.SourceDisplay} -> {req.DestinationDisplay}): {ex.Message}",
                durationMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            accountGate?.Release();
        }
    }

    private async Task<(HeaderRulesConfig? Headers, SecurityAndEncryptionConfig? Security)> GetUploadConfigsCachedAsync(CancellationToken ct)
    {
        if (_settingsRepository is null)
        {
            return (null, null);
        }

        var h = _cachedHeaderConfig;
        var s = _cachedSecurityConfig;
        if (h is not null && s is not null)
        {
            return (h, s);
        }

        await _configCacheLock.WaitAsync(ct);
        try
        {
            _cachedHeaderConfig ??= await _settingsRepository.LoadHeaderRulesAsync(ct);
            _cachedSecurityConfig ??= await _settingsRepository.LoadSecurityConfigAsync(ct);
            return (_cachedHeaderConfig, _cachedSecurityConfig);
        }
        finally
        {
            _configCacheLock.Release();
        }
    }

    private async Task<ViewerAndSecuritySettings> GetViewerSecuritySettingsCachedAsync(CancellationToken ct)
    {
        if (_settingsRepository is null)
        {
            return new ViewerAndSecuritySettings();
        }

        var cached = _cachedViewerSettings;
        if (cached is not null)
        {
            return cached;
        }

        await _configCacheLock.WaitAsync(ct);
        try
        {
            _cachedViewerSettings ??= await _settingsRepository.LoadViewerSecuritySettingsAsync(ct);
            return _cachedViewerSettings;
        }
        finally
        {
            _configCacheLock.Release();
        }
    }

    private async Task RunResumableUploadAsync(ManagedJob managed, IProgress<long> progress, CancellationToken ct)
    {
        var req = managed.Snapshot.Request;
        var destSession = RequireSession(req.DestinationAccountId, req.DestinationAccountName);
        var localPath = req.SourceLocalPath ?? throw new InvalidOperationException("SourceLocalPath is required.");
        var bucket = req.DestinationBucket ?? throw new InvalidOperationException("DestinationBucket is required.");
        var key = req.DestinationKey ?? throw new InvalidOperationException("DestinationKey is required.");

        var settings = _throttler.CurrentSettings;
        var fileInfo = new FileInfo(localPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"Local file not found: {localPath}", localPath);
        }

        var totalBytes = fileInfo.Length;
        managed.Snapshot = managed.Snapshot with { TotalBytes = totalBytes };
        Publish(managed.Snapshot);

        var (headerConfig, securityConfig) = await GetUploadConfigsCachedAsync(ct);

        var resolvedHeaders = HeaderRulesEngine.ResolveForUpload(headerConfig, bucket, key, req.ContentType);
        var contentType = resolvedHeaders.ContentType;
        var userMetaDict = new Dictionary<string, string>(resolvedHeaders.UserMetadata, StringComparer.OrdinalIgnoreCase);

        string? decryptedSseC = null;
        if (securityConfig is not null &&
            securityConfig.DefaultSseMode == ServerSideEncryptionMode.SseC &&
            !string.IsNullOrEmpty(securityConfig.EncryptedSseCustomerKeyBase64) &&
            _vault is not null)
        {
            decryptedSseC = _vault.Unprotect(securityConfig.EncryptedSseCustomerKeyBase64);
        }

        var baseSecurity = ObjectLockRuleEngine.ResolveUploadSecurity(securityConfig, bucket, key, decryptedSseC);
        var uploadSecurity = baseSecurity with
        {
            CacheControl = resolvedHeaders.CacheControl,
            ContentDisposition = resolvedHeaders.ContentDisposition,
            ContentEncoding = resolvedHeaders.ContentEncoding
        };

        // Client-Side Encryption (AES-256-GCM) and/or On-the-fly Compression path:
        // Stream to an isolated temp file (zero OOM on multi-GB files) then reuse the normal single/multipart upload pipeline.
        var useClientTransform = securityConfig is not null &&
                                 (securityConfig.EnableClientSideEncryption || securityConfig.CompressionMode != ClientSideCompressionMode.None);

        var effectiveLocalPath = localPath;
        var effectiveTotalBytes = totalBytes;
        string? tempCryptoPath = null;

        try
        {
            if (useClientTransform && securityConfig is not null)
            {
                byte[]? cseKey = null;
                try
                {
                    if (securityConfig.EnableClientSideEncryption)
                    {
                        if (string.IsNullOrEmpty(securityConfig.EncryptedClientSideKeyBase64) || _vault is null)
                        {
                            throw new InvalidOperationException("Client-Side Encryption is enabled, but no CSE key is configured.");
                        }

                        cseKey = ClientSideCryptoEngine.ParseAes256Key(_vault.Unprotect(securityConfig.EncryptedClientSideKeyBase64));
                    }

                    var tempDir = Path.Combine(Path.GetTempPath(), "S3Pane-CryptoTemp");
                    Directory.CreateDirectory(tempDir);
                    tempCryptoPath = Path.Combine(tempDir, $"{managed.Snapshot.Id:N}_{Guid.NewGuid():N}.tmp");

                    await using (var rawFs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true))
                    await using (var outFs = new FileStream(tempCryptoPath, FileMode.Create, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
                    {
                        var cryptoMeta = await ClientSideCryptoEngine.TransformForUploadAsync(
                            rawFs,
                            outFs,
                            securityConfig.EnableClientSideEncryption,
                            cseKey,
                            securityConfig.CompressionMode,
                            securityConfig.CompressionStrength,
                            ct);

                        foreach (var (k, v) in cryptoMeta)
                        {
                            userMetaDict[k] = v;
                        }
                    }

                    effectiveLocalPath = tempCryptoPath;
                    effectiveTotalBytes = new FileInfo(tempCryptoPath).Length;

                    // Fresh encryption produces a new random nonce -> start clean multipart if previously paused
                    if (!string.IsNullOrEmpty(managed.Snapshot.UploadId))
                    {
                        try
                        {
                            await destSession.AbortMultipartUploadAsync(bucket, key, managed.Snapshot.UploadId, CancellationToken.None);
                        }
                        catch
                        {
                            // Best-effort abort of old upload
                        }
                    }

                    managed.Snapshot = managed.Snapshot with
                    {
                        TotalBytes = effectiveTotalBytes,
                        UploadId = null,
                        CompletedParts = []
                    };
                    Publish(managed.Snapshot);
                }
                finally
                {
                    if (cseKey is not null)
                    {
                        CryptographicOperations.ZeroMemory(cseKey);
                    }
                }
            }

            var userMeta = userMetaDict.Count > 0 ? userMetaDict : null;

            // Single-part fast path for smaller files (with transient retry backoff)
            if (effectiveTotalBytes < settings.MultipartThresholdBytes && string.IsNullOrEmpty(managed.Snapshot.UploadId))
            {
                await ExecuteWithTransientRetryAsync(
                    async attemptCt =>
                    {
                        await using var fs = new FileStream(effectiveLocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true);
                        await using var throttled = new ThrottledStream(fs, _throttler, progress, leaveOpen: true);

                        if (uploadSecurity.HasSecurityOrHeaders)
                        {
                            await destSession.UploadStreamWithSecurityAsync(
                                bucket,
                                key,
                                throttled,
                                contentLength: effectiveTotalBytes,
                                contentType: contentType,
                                userMetadata: userMeta,
                                securityOptions: uploadSecurity,
                                progress: null,
                                ct: attemptCt);
                        }
                        else
                        {
                            await destSession.UploadStreamAsync(
                                bucket,
                                key,
                                throttled,
                                contentLength: effectiveTotalBytes,
                                contentType: contentType,
                                userMetadata: userMeta,
                                progress: null,
                                ct: attemptCt);
                        }
                    },
                    req.DestinationAccountId,
                    req.DestinationAccountName,
                    "Upload",
                    bucket,
                    key,
                    ct);

                if (useClientTransform && securityConfig is not null)
                {
                    managed.Snapshot = managed.Snapshot with
                    {
                        IntegrityStatus = securityConfig.EnableClientSideEncryption
                            ? $"CSE AES-256-GCM ({securityConfig.CompressionMode})"
                            : $"Compressed ({securityConfig.CompressionMode})"
                    };
                }
                else if (settings.VerifyIntegrity)
                {
                    var objAddress = new ObjectAddress(destSession.Profile.Id, bucket, key);
                    var head = uploadSecurity.SseMode == ServerSideEncryptionMode.SseC
                        ? await destSession.GetObjectMetadataWithSseCAsync(objAddress, uploadSecurity.SseCustomerKeyBase64, ct: ct)
                        : await destSession.GetObjectMetadataAsync(objAddress, ct: ct);
                    var (ok, summary) = await ChecksumCalculator.VerifyLocalFileAgainstETagAsync(effectiveLocalPath, head.ETag, settings.MultipartPartSizeBytes, ct);
                    managed.Snapshot = managed.Snapshot with { IntegrityStatus = summary };
                    if (!ok)
                    {
                        throw new InvalidDataException($"Upload integrity verification failed: {summary}");
                    }
                }

                DeleteLocalSourceIfMoveRequested(req, localPath);
                return;
            }

            // Resumable Multipart Upload (supports up to 5 TB, persists UploadId & every PartETag in SQLite)
            var partSize = settings.MultipartPartSizeBytes;
            var totalParts = (int)Math.Max(1, (effectiveTotalBytes + partSize - 1) / partSize);
            if (totalParts > 10_000)
            {
                // AWS S3 max 10,000 parts -> dynamically widen part size for multi-TB files
                partSize = (int)Math.Ceiling((double)effectiveTotalBytes / 10_000);
                totalParts = (int)((effectiveTotalBytes + partSize - 1) / partSize);
            }

            var uploadId = managed.Snapshot.UploadId;
            var completedParts = managed.Snapshot.CompletedParts.ToDictionary(p => p.PartNumber);

            if (string.IsNullOrEmpty(uploadId))
            {
                uploadId = await destSession.InitiateMultipartUploadAsync(
                    bucket,
                    key,
                    contentType,
                    userMeta,
                    uploadSecurity.HasSecurityOrHeaders ? uploadSecurity : null,
                    ct);
                managed.Snapshot = managed.Snapshot with { UploadId = uploadId };
                PublishAndPersist(managed.Snapshot);
            }

            var uploadedSoFar = completedParts.Values.Sum(p => p.SizeBytes);
            progress.Report(uploadedSoFar);

            await using var fileStream = new FileStream(effectiveLocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true);
            var partBuffer = new byte[partSize];

            for (var partNumber = 1; partNumber <= totalParts; partNumber++)
            {
                ct.ThrowIfCancellationRequested();

                if (completedParts.ContainsKey(partNumber))
                {
                    continue;
                }

                var offset = (long)(partNumber - 1) * partSize;
                var expectedPartLen = (int)Math.Min(partSize, effectiveTotalBytes - offset);

                fileStream.Seek(offset, SeekOrigin.Begin);
                var readTotal = 0;
                while (readTotal < expectedPartLen)
                {
                    var read = await fileStream.ReadAsync(partBuffer.AsMemory(readTotal, expectedPartLen - readTotal), ct);
                    if (read == 0)
                    {
                        break;
                    }

                    readTotal += read;
                }

                var partMd5Hex = settings.VerifyIntegrity
                    ? ChecksumCalculator.ComputeHex(partBuffer.AsSpan(0, readTotal), ChecksumMode.Md5)
                    : null;

                var capturedPartNum = partNumber;
                var capturedReadTotal = readTotal;
                var capturedUploadedBase = uploadedSoFar;

                var uploadedInfo = await ExecuteWithTransientRetryAsync(
                    async attemptCt =>
                    {
                        using var rawPartStream = new MemoryStream(partBuffer, 0, capturedReadTotal, writable: false);
                        await using var throttledPart = new ThrottledStream(rawPartStream, _throttler, progress, capturedUploadedBase, leaveOpen: true);

                        return await destSession.UploadPartAsync(
                            bucket,
                            key,
                            uploadId,
                            capturedPartNum,
                            throttledPart,
                            capturedReadTotal,
                            uploadSecurity.HasSecurityOrHeaders ? uploadSecurity : null,
                            attemptCt);
                    },
                    req.DestinationAccountId,
                    req.DestinationAccountName,
                    $"UploadPart#{capturedPartNum}",
                    bucket,
                    key,
                    ct);

                var enrichedPart = uploadedInfo with { Md5Hex = partMd5Hex };
                completedParts[partNumber] = enrichedPart;
                uploadedSoFar += readTotal;

                managed.Snapshot = managed.Snapshot with
                {
                    BytesTransferred = uploadedSoFar,
                    CompletedParts = completedParts.Values.OrderBy(p => p.PartNumber).ToList()
                };
                PublishAndPersist(managed.Snapshot);
            }

            var orderedParts = completedParts.Values.OrderBy(p => p.PartNumber).ToList();
            var finalETag = await destSession.CompleteMultipartUploadAsync(bucket, key, uploadId, orderedParts, ct);

            if (useClientTransform && securityConfig is not null)
            {
                managed.Snapshot = managed.Snapshot with
                {
                    IntegrityStatus = securityConfig.EnableClientSideEncryption
                        ? $"CSE AES-256-GCM Multipart ({orderedParts.Count} parts)"
                        : $"Compressed Multipart ({orderedParts.Count} parts)"
                };
            }
            else if (settings.VerifyIntegrity && orderedParts.All(p => !string.IsNullOrEmpty(p.Md5Hex)))
            {
                var expectedETag = ChecksumCalculator.ComputeAwsMultipartETag(orderedParts.Select(p => p.Md5Hex!).ToList());
                var cleanRemote = finalETag.Trim('"');
                if (!string.IsNullOrEmpty(cleanRemote) && cleanRemote.Contains('-') &&
                    !expectedETag.Equals(cleanRemote, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Multipart ETag mismatch (computed={expectedETag} vs remote={cleanRemote}).");
                }

                managed.Snapshot = managed.Snapshot with { IntegrityStatus = $"Verified (Multipart ETag, {orderedParts.Count} parts)" };
            }

            DeleteLocalSourceIfMoveRequested(req, localPath);
        }
        finally
        {
            if (tempCryptoPath is not null)
            {
                try
                {
                    if (File.Exists(tempCryptoPath))
                    {
                        File.Delete(tempCryptoPath);
                    }
                }
                catch
                {
                    // Best-effort cleanup of temp crypto payload
                }
            }
        }
    }

    private async Task RunResumableDownloadAsync(ManagedJob managed, IProgress<long> progress, CancellationToken ct)
    {
        var req = managed.Snapshot.Request;
        var sourceSession = RequireSession(req.SourceAccountId, req.SourceAccountName);
        var bucket = req.SourceBucket ?? throw new InvalidOperationException("SourceBucket is required.");
        var key = req.SourceKey ?? throw new InvalidOperationException("SourceKey is required.");
        var localPath = req.DestinationLocalPath ?? throw new InvalidOperationException("DestinationLocalPath is required.");

        var parentDir = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var settings = _throttler.CurrentSettings;
        var viewerSettings = await GetViewerSecuritySettingsCachedAsync(ct);
        var address = new ObjectAddress(sourceSession.Profile.Id, bucket, key);
        string? activeSseCKey = null;
        ObjectDetailedMetadata meta;
        try
        {
            meta = await sourceSession.GetObjectMetadataAsync(address, ct: ct);
        }
        catch (Exception ex) when (IsHttpBadRequestException(ex))
        {
            // Object may be encrypted with SSE-C: retry HeadObject with the configured SSE-C customer key if available
            var (_, secCfg) = await GetUploadConfigsCachedAsync(ct);
            if (secCfg is not null &&
                !string.IsNullOrEmpty(secCfg.EncryptedSseCustomerKeyBase64) &&
                _vault is not null)
            {
                activeSseCKey = _vault.Unprotect(secCfg.EncryptedSseCustomerKeyBase64);
                meta = await sourceSession.GetObjectMetadataWithSseCAsync(address, activeSseCKey, ct: ct);
            }
            else
            {
                throw;
            }
        }

        var totalBytes = meta.ContentLength;
        var currentETag = (meta.ETag ?? string.Empty).Trim('"');
        var partPath = localPath + PartialDownloadExtension;

        // Handle 0-byte objects cleanly
        if (totalBytes == 0)
        {
            managed.Snapshot = managed.Snapshot with { TotalBytes = 0, SourceETag = currentETag };
            Publish(managed.Snapshot);

            await File.WriteAllBytesAsync(localPath, [], ct);
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }

            if (viewerSettings.WriteMarkOfTheWeb)
            {
                FileSecurityGuard.TryWriteMarkOfTheWeb(localPath);
            }

            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Verified (0 B)" };
            if (req.DeleteSourceOnSuccess)
            {
                await sourceSession.DeleteObjectsAsync(bucket, [key], ct);
            }

            return;
        }

        long existingOffset = 0;
        if (File.Exists(partPath))
        {
            var previousETag = managed.Snapshot.SourceETag;
            var etagChanged = !string.IsNullOrEmpty(previousETag) &&
                              !string.IsNullOrEmpty(currentETag) &&
                              !string.Equals(previousETag, currentETag, StringComparison.OrdinalIgnoreCase);

            var existingLen = new FileInfo(partPath).Length;
            if (etagChanged)
            {
                _logger.LogWarning(
                    req.SourceAccountId,
                    req.SourceAccountName,
                    "ResumeDownload",
                    $"Remote object '{key}' changed on S3 (ETag '{previousETag}' -> '{currentETag}'); restarting download from byte 0.");
                File.Delete(partPath);
                existingOffset = 0;
            }
            else
            {
                existingOffset = Math.Min(existingLen, totalBytes);
            }
        }

        managed.Snapshot = managed.Snapshot with
        {
            TotalBytes = totalBytes,
            SourceETag = currentETag,
            BytesTransferred = existingOffset
        };
        PublishAndPersist(managed.Snapshot);

        var chunkSize = settings.DownloadChunkSizeBytes;
        await using (var fs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
        {
            fs.SetLength(existingOffset);
            fs.Seek(existingOffset, SeekOrigin.Begin);

            var offset = existingOffset;
            progress.Report(offset);
            var buffer = new byte[131_072];

            while (offset < totalBytes)
            {
                ct.ThrowIfCancellationRequested();

                var chunkStartOffset = offset;
                var endByte = Math.Min(totalBytes - 1, chunkStartOffset + chunkSize - 1);

                try
                {
                    offset = await ExecuteWithTransientRetryAsync(
                        async attemptCt =>
                        {
                            // Rewind partial file cleanly to chunk start before each retry so no duplicate bytes can ever be written
                            fs.SetLength(chunkStartOffset);
                            fs.Seek(chunkStartOffset, SeekOrigin.Begin);
                            var chunkCursor = chunkStartOffset;

                            await using var rangeStream = activeSseCKey is not null
                                ? await sourceSession.OpenReadRangeStreamWithSseCAsync(address, chunkStartOffset, endByte, activeSseCKey, ct: attemptCt)
                                : await sourceSession.OpenReadRangeStreamAsync(address, chunkStartOffset, endByte, ct: attemptCt);

                            int read;
                            while ((read = await rangeStream.ReadAsync(buffer, attemptCt)) > 0)
                            {
                                await _throttler.WaitForBudgetAsync(read, attemptCt);
                                await fs.WriteAsync(buffer.AsMemory(0, read), attemptCt);
                                chunkCursor += read;
                                progress.Report(chunkCursor);
                            }

                            return chunkCursor;
                        },
                        req.SourceAccountId,
                        req.SourceAccountName,
                        $"DownloadRange[{chunkStartOffset}..{endByte}]",
                        bucket,
                        key,
                        ct);
                }
                catch (Exception ex) when (chunkStartOffset > 0 && IsRangeRejectionException(ex))
                {
                    // Provider/proxy rejected HTTP Range resume (e.g. Garage "signed header `range` is not present");
                    // rewind partial file to byte 0 so next iteration falls back to a full non-Range streaming GET.
                    _logger.LogWarning(
                        req.SourceAccountId,
                        req.SourceAccountName,
                        "ResumeDownload",
                        $"HTTP Range resume rejected on '{key}' ({ex.Message}); restarting full download from byte 0.");
                    offset = 0;
                    fs.SetLength(0);
                    fs.Seek(0, SeekOrigin.Begin);
                    progress.Report(0);
                    continue;
                }

                await fs.FlushAsync(ct);
                managed.Snapshot = managed.Snapshot with { BytesTransferred = offset };
                PublishAndPersist(managed.Snapshot);
            }
        }

        if (settings.VerifyIntegrity)
        {
            var (ok, summary) = await ChecksumCalculator.VerifyLocalFileAgainstETagAsync(
                partPath,
                meta.ETag,
                settings.MultipartPartSizeBytes,
                ct);
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = summary };
            if (!ok)
            {
                throw new InvalidDataException($"Download integrity verification failed: {summary}");
            }
        }

        // Transparently decrypt / decompress if object carries S3Pane CSE or Compression metadata (handles both bare & x-amz-meta- keys)
        var needsClientRestore = ClientSideCryptoEngine.RequiresClientRestore(meta.UserMetadata);

        if (needsClientRestore)
        {
            byte[]? cseKey = null;
            try
            {
                if (ClientSideCryptoEngine.IsClientSideEncrypted(meta.UserMetadata))
                {
                    var (_, secCfg) = await GetUploadConfigsCachedAsync(ct);
                    if (secCfg is not null && !string.IsNullOrEmpty(secCfg.EncryptedClientSideKeyBase64) && _vault is not null)
                    {
                        cseKey = ClientSideCryptoEngine.ParseAes256Key(_vault.Unprotect(secCfg.EncryptedClientSideKeyBase64));
                    }
                }

                await using (var encFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true))
                await using (var plainFs = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
                {
                    await ClientSideCryptoEngine.RestoreAfterDownloadAsync(encFs, plainFs, meta.UserMetadata, cseKey, ct);
                }

                File.Delete(partPath);
                if (viewerSettings.WriteMarkOfTheWeb)
                {
                    FileSecurityGuard.TryWriteMarkOfTheWeb(localPath);
                }

                managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Decrypted & Verified (GCM)" };
                if (req.DeleteSourceOnSuccess)
                {
                    await sourceSession.DeleteObjectsAsync(bucket, [key], ct);
                }

                return;
            }
            finally
            {
                if (cseKey is not null)
                {
                    CryptographicOperations.ZeroMemory(cseKey);
                }
            }
        }

        File.Move(partPath, localPath, overwrite: true);
        if (viewerSettings.WriteMarkOfTheWeb)
        {
            FileSecurityGuard.TryWriteMarkOfTheWeb(localPath);
        }

        if (req.DeleteSourceOnSuccess)
        {
            await sourceSession.DeleteObjectsAsync(bucket, [key], ct);
        }
    }

    private void DeleteLocalSourceIfMoveRequested(TransferJobRequest req, string localPath)
    {
        if (!req.DeleteSourceOnSuccess || string.IsNullOrEmpty(localPath) || !File.Exists(localPath))
        {
            return;
        }

        try
        {
            var attrs = File.GetAttributes(localPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(localPath, attrs & ~FileAttributes.ReadOnly);
            }

            File.Delete(localPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                req.SourceAccountId,
                req.SourceAccountName,
                "UploadMoveCleanup",
                $"Uploaded '{localPath}' successfully, but could not remove source local file: {ex.Message}");
        }
    }

    private async Task RunSameAccountCopyAsync(ManagedJob managed, IProgress<long> progress, CancellationToken ct)
    {
        var req = managed.Snapshot.Request;
        var session = RequireSession(req.SourceAccountId, req.SourceAccountName);
        var srcBucket = req.SourceBucket ?? throw new InvalidOperationException("SourceBucket is required.");
        var srcKey = req.SourceKey ?? throw new InvalidOperationException("SourceKey is required.");
        var dstBucket = req.DestinationBucket ?? throw new InvalidOperationException("DestinationBucket is required.");
        var dstKey = req.DestinationKey ?? throw new InvalidOperationException("DestinationKey is required.");

        if (session.Profile.IsLocalFileSystem)
        {
            await RunLocalCopyOrMoveAsync(managed, srcBucket, srcKey, dstBucket, dstKey, progress, ct);
            return;
        }

        try
        {
            await session.ServerSideCopyAsync(srcBucket, srcKey, dstBucket, dstKey, ct);
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Server-Side Verified" };
        }
        catch (Exception ex) when (IsServerSideCopyFallbackEligible(ex))
        {
            // Some S3-compatible providers (or cross-region/cross-zone buckets within the same account) reject
            // server-side CopyObject with HTTP 400 InvalidArgument / 501 NotImplemented / 301 PermanentRedirect.
            // Fall back seamlessly to Zero-Disk RAM Streaming Copy (GetObject -> Pipelines -> PutObject).
            _logger.LogWarning(
                session.Profile.Id,
                session.Profile.DisplayName,
                "SameAccountCopyFallback",
                $"Server-side CopyObject rejected ({ex.Message}); falling back to Zero-Disk RAM Streaming Copy.",
                bucket: dstBucket,
                key: dstKey);

            var src = new ObjectAddress(session.Profile.Id, srcBucket, srcKey);
            var dst = new ObjectAddress(session.Profile.Id, dstBucket, dstKey);
            await _streamCopier.CopyDirectAsync(session, src, session, dst, progress, ct);
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "RAM Stream Fallback" };
        }

        if (req.DeleteSourceOnSuccess || req.Direction == TransferDirection.SameAccountMove)
        {
            await session.DeleteObjectsAsync(srcBucket, [srcKey], ct);
        }
    }

    private async Task RunLocalCopyOrMoveAsync(
        ManagedJob managed,
        string srcBucket,
        string srcKey,
        string dstBucket,
        string dstKey,
        IProgress<long> progress,
        CancellationToken ct)
    {
        var req = managed.Snapshot.Request;
        var isMove = req.DeleteSourceOnSuccess || req.Direction == TransferDirection.SameAccountMove;
        var srcPath = !string.IsNullOrEmpty(req.SourceLocalPath)
            ? req.SourceLocalPath
            : LocalFileSystemPathHelper.ToLocalPath(srcBucket, srcKey);
        var dstPath = !string.IsNullOrEmpty(req.DestinationLocalPath)
            ? req.DestinationLocalPath
            : LocalFileSystemPathHelper.ToLocalPath(dstBucket, dstKey);

        var srcInfo = new FileInfo(srcPath);
        if (!srcInfo.Exists)
        {
            throw new FileNotFoundException($"Local source file not found: {srcPath}", srcPath);
        }

        var fullSrc = Path.GetFullPath(srcPath);
        var fullDst = Path.GetFullPath(dstPath);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(fullSrc, fullDst, pathComparison))
        {
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Skipped (Same Path)" };
            return;
        }

        var totalBytes = srcInfo.Length;
        managed.Snapshot = managed.Snapshot with { TotalBytes = totalBytes };
        Publish(managed.Snapshot);

        var parentDir = Path.GetDirectoryName(fullDst);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var sameVolume = string.Equals(
            Path.GetPathRoot(fullSrc),
            Path.GetPathRoot(fullDst),
            pathComparison);

        // Instant O(1) OS rename when moving within the same volume/drive
        if (isMove && sameVolume)
        {
            File.Move(fullSrc, fullDst, overwrite: true);
            progress.Report(totalBytes);
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Local Move (Instant)" };
            return;
        }

        // Streamed copy with live progress reporting & cancellation safety
        await using (var srcFs = new FileStream(fullSrc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262_144, useAsync: true))
        await using (var dstFs = new FileStream(fullDst, FileMode.Create, FileAccess.Write, FileShare.None, 262_144, useAsync: true))
        {
            var buffer = new byte[262_144];
            long copied = 0;
            int read;
            while ((read = await srcFs.ReadAsync(buffer, ct)) > 0)
            {
                await dstFs.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;
                progress.Report(copied);
            }
        }

        if (isMove)
        {
            DeleteLocalSourceIfMoveRequested(req with { DeleteSourceOnSuccess = true }, fullSrc);
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Local Move Complete" };
        }
        else
        {
            managed.Snapshot = managed.Snapshot with { IntegrityStatus = "Local Copy Complete" };
        }
    }

    private async Task RunCrossAccountStreamCopyAsync(ManagedJob managed, IProgress<long> progress, CancellationToken ct)
    {
        var req = managed.Snapshot.Request;
        var sourceSession = RequireSession(req.SourceAccountId, req.SourceAccountName);
        var destSession = RequireSession(req.DestinationAccountId, req.DestinationAccountName);

        var src = new ObjectAddress(
            sourceSession.Profile.Id,
            req.SourceBucket ?? throw new InvalidOperationException("SourceBucket is required."),
            req.SourceKey ?? throw new InvalidOperationException("SourceKey is required."));

        var dst = new ObjectAddress(
            destSession.Profile.Id,
            req.DestinationBucket ?? throw new InvalidOperationException("DestinationBucket is required."),
            req.DestinationKey ?? throw new InvalidOperationException("DestinationKey is required."));

        await _streamCopier.CopyDirectAsync(sourceSession, src, destSession, dst, progress, ct);
        managed.Snapshot = managed.Snapshot with { IntegrityStatus = "RAM Stream Complete" };

        if (req.DeleteSourceOnSuccess || req.Direction == TransferDirection.CrossAccountStreamMove)
        {
            await sourceSession.DeleteObjectsAsync(src.BucketName, [src.Key], ct);
        }
    }

    private async Task CleanupCancelledArtifactsAsync(TransferJobSnapshot snapshot)
    {
        try
        {
            if (snapshot.Request.Direction == TransferDirection.Upload &&
                !string.IsNullOrEmpty(snapshot.UploadId) &&
                snapshot.Request.DestinationAccountId is Guid accId &&
                !string.IsNullOrEmpty(snapshot.Request.DestinationBucket) &&
                !string.IsNullOrEmpty(snapshot.Request.DestinationKey))
            {
                var session = _pool.GetSession(accId);
                if (session is not null)
                {
                    await session.AbortMultipartUploadAsync(
                        snapshot.Request.DestinationBucket,
                        snapshot.Request.DestinationKey,
                        snapshot.UploadId,
                        CancellationToken.None);
                }
            }

            if (snapshot.Request.Direction == TransferDirection.Download &&
                !string.IsNullOrEmpty(snapshot.Request.DestinationLocalPath))
            {
                var partPath = snapshot.Request.DestinationLocalPath + PartialDownloadExtension;
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of cancelled temp fragments
        }
    }

    private Task ExecuteWithTransientRetryAsync(
        Func<CancellationToken, Task> action,
        Guid? accountId,
        string accountName,
        string operation,
        string? bucket,
        string? key,
        CancellationToken ct) =>
        ExecuteWithTransientRetryAsync(
            async token =>
            {
                await action(token);
                return true;
            },
            accountId,
            accountName,
            operation,
            bucket,
            key,
            ct);

    private async Task<T> ExecuteWithTransientRetryAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Guid? accountId,
        string accountName,
        string operation,
        string? bucket,
        string? key,
        CancellationToken ct)
    {
        var maxRetries = Math.Clamp(MaxTransientRetries, 0, 8);
        var baseDelayMs = Math.Clamp(TransientRetryBaseDelayMs, 5, 30_000);

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action(ct);
            }
            catch (Exception ex) when (attempt < maxRetries && IsTransientTransferException(ex, ct, _errorClassifier))
            {
                var expMs = baseDelayMs * (1 << attempt);
                var jitterMs = Random.Shared.Next(0, Math.Max(10, baseDelayMs / 4));
                var delayMs = expMs + jitterMs;

                _logger.LogWarning(
                    accountId,
                    accountName,
                    operation,
                    $"Transient error ({ex.Message}); retry {attempt + 1}/{maxRetries} in {delayMs} ms.",
                    bucket: bucket,
                    key: key);

                await Task.Delay(delayMs, ct);
            }
        }
    }

    public static bool IsTransientTransferException(
        Exception ex,
        CancellationToken callerToken,
        IS3ErrorClassifier? errorClassifier = null)
    {
        if (callerToken.IsCancellationRequested)
        {
            return false;
        }

        if (ex is HttpRequestException or TimeoutException)
        {
            return true;
        }

        if (ex is TaskCanceledException && !callerToken.IsCancellationRequested)
        {
            // HTTP client timeout (not user Pause/Cancel)
            return true;
        }

        if (ex is IOException &&
            ex is not FileNotFoundException &&
            ex is not DirectoryNotFoundException &&
            ex is not PathTooLongException &&
            ex is not InvalidDataException)
        {
            return true;
        }

        if (TryExtractS3Metadata(ex, errorClassifier, out var meta))
        {
            if (meta.StatusCode is HttpStatusCode statusCode &&
                (int)statusCode is 408 or 429 or 500 or 502 or 503 or 504)
            {
                return true;
            }

            if (meta.ErrorCode is "SlowDown" or "ServiceUnavailable" or "InternalError" or "RequestTimeout" or "Throttling" or "ThrottlingException" or "ProvisionedThroughputExceededException")
            {
                return true;
            }
        }

        return ex.InnerException is not null && IsTransientTransferException(ex.InnerException, callerToken, errorClassifier);
    }

    private bool IsHttpBadRequestException(Exception ex) =>
        TryExtractS3Metadata(ex, _errorClassifier, out var meta) &&
        meta.StatusCode == HttpStatusCode.BadRequest;

    private bool IsRangeRejectionException(Exception ex)
    {
        if (TryExtractS3Metadata(ex, _errorClassifier, out var meta) &&
            meta.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
        {
            var msg = ex.Message ?? string.Empty;
            if (msg.Contains("range", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (meta.ErrorCode is "InvalidRange" or "NotImplemented")
            {
                return true;
            }
        }

        return ex.InnerException is not null && IsRangeRejectionException(ex.InnerException);
    }

    private bool IsServerSideCopyFallbackEligible(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return false;
        }

        if (TryExtractS3Metadata(ex, _errorClassifier, out var meta))
        {
            if (meta.StatusCode is HttpStatusCode.BadRequest
                or HttpStatusCode.NotImplemented
                or HttpStatusCode.MovedPermanently
                or HttpStatusCode.RedirectKeepVerb)
            {
                return true;
            }

            if (meta.ErrorCode is "InvalidArgument" or "NotImplemented" or "InvalidRequest" or "PermanentRedirect" or "IllegalLocationConstraintException")
            {
                return true;
            }
        }

        return ex.InnerException is not null && IsServerSideCopyFallbackEligible(ex.InnerException);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Production DI injects zero-reflection AwsS3ErrorClassifier; reflection fallback is only used when unit tests construct TransferQueueService without DI.")]
    private static bool TryExtractS3Metadata(
        Exception ex,
        IS3ErrorClassifier? errorClassifier,
        out S3ExceptionMetadata metadata)
    {
        if (errorClassifier is not null && errorClassifier.TryClassify(ex, out metadata))
        {
            return true;
        }

        var type = ex.GetType();
        var statusCode = type.GetProperty("StatusCode")?.GetValue(ex) as HttpStatusCode?;
        var errorCode = type.GetProperty("ErrorCode")?.GetValue(ex) as string;
        if (statusCode.HasValue || !string.IsNullOrEmpty(errorCode))
        {
            metadata = new S3ExceptionMetadata(statusCode, errorCode);
            return true;
        }

        metadata = default;
        return false;
    }

    private IS3AccountSession RequireSession(Guid? accountId, string accountName)
    {
        if (accountId is not Guid id)
        {
            throw new InvalidOperationException($"Account ID missing for '{accountName}'.");
        }

        return _pool.GetSession(id)
               ?? throw new InvalidOperationException($"Account '{accountName}' is not connected. Connect it first.");
    }

    private void Publish(TransferJobSnapshot snapshot) => JobUpdated?.Invoke(this, snapshot);

    private void PublishAndPersist(TransferJobSnapshot snapshot)
    {
        Publish(snapshot);
        if (_repository is not null)
        {
            _ = PersistSerializedAsync(snapshot);
        }
    }

    private async Task PersistSerializedAsync(TransferJobSnapshot snapshot)
    {
        if (_repository is null)
        {
            return;
        }

        try
        {
            await _persistLock.WaitAsync();
            try
            {
                // Persist the latest known snapshot for this job so out-of-order tasks never regress status
                var latest = _jobs.TryGetValue(snapshot.Id, out var managed) ? managed.Snapshot : snapshot;
                await _repository.SaveJobAsync(latest, CancellationToken.None);
            }
            finally
            {
                _persistLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Service shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                snapshot.Request.DestinationAccountId ?? snapshot.Request.SourceAccountId,
                snapshot.Request.DestinationAccountName,
                "PersistTransfer",
                $"Failed to persist transfer state: {ex.Message}");
        }
    }

    private async Task DeleteFinishedSerializedAsync()
    {
        if (_repository is null)
        {
            return;
        }

        try
        {
            await _persistLock.WaitAsync();
            try
            {
                await _repository.DeleteFinishedJobsAsync(CancellationToken.None);
            }
            finally
            {
                _persistLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Service shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(null, "TransferQueue", "ClearFinished", $"Failed to prune finished transfers: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _shutdownCts.CancelAsync();
        SignalSlotAvailable();

        try
        {
            await _dispatcherTask;
            var active = _runningTasks.Values.ToArray();
            if (active.Length > 0)
            {
                await Task.WhenAll(active);
            }
        }
        catch
        {
            // Ignore cancellation exceptions on shutdown
        }

        // Wait for any final serialized SQLite write before disposing locks
        try
        {
            await _persistLock.WaitAsync(TimeSpan.FromSeconds(2));
            _persistLock.Release();
        }
        catch
        {
            // Ignore timeout on shutdown
        }

        foreach (var (_, job) in _jobs)
        {
            job.Cts.Dispose();
        }

        foreach (var (_, sem) in _accountLocks)
        {
            sem.Dispose();
        }

        _slotChanged.Dispose();
        _persistLock.Dispose();
        _configCacheLock.Dispose();
        _shutdownCts.Dispose();
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class ManagedJob(TransferJobSnapshot snapshot)
    {
        public TransferJobSnapshot Snapshot { get; set; } = snapshot;
        public CancellationTokenSource Cts { get; private set; } = new();
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }

        public void ResetForResume()
        {
            PauseRequested = false;
            CancelRequested = false;
            Cts.Dispose();
            Cts = new CancellationTokenSource();
        }
    }
}
