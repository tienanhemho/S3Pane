using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Logging;
using S3Pane.TransferEngine;
using Xunit;
using CoreChecksumMode = S3Pane.Core.Models.ChecksumMode;

namespace S3Pane.Tests;

public sealed class PackageBReliabilityAndUxTests
{
    [Fact]
    public void IsTransientTransferException_ClassifiesTransientVsPermanentAccurately()
    {
        using var activeCts = new CancellationTokenSource();
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        Assert.True(TransferQueueService.IsTransientTransferException(new HttpRequestException("reset"), activeCts.Token));
        Assert.True(TransferQueueService.IsTransientTransferException(new TimeoutException("timeout"), activeCts.Token));
        Assert.True(TransferQueueService.IsTransientTransferException(new IOException("broken pipe"), activeCts.Token));
        Assert.True(TransferQueueService.IsTransientTransferException(new TaskCanceledException("http timeout"), activeCts.Token));
        Assert.True(TransferQueueService.IsTransientTransferException(
            new AmazonS3Exception("Slow down") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" },
            activeCts.Token));
        Assert.True(TransferQueueService.IsTransientTransferException(
            new AmazonS3Exception("Too many requests") { StatusCode = HttpStatusCode.TooManyRequests },
            activeCts.Token));

        // Permanent / user-cancelled errors must NOT retry
        Assert.False(TransferQueueService.IsTransientTransferException(
            new AmazonS3Exception("Access Denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" },
            activeCts.Token));
        Assert.False(TransferQueueService.IsTransientTransferException(new FileNotFoundException("missing"), activeCts.Token));
        Assert.False(TransferQueueService.IsTransientTransferException(new InvalidDataException("bad md5"), activeCts.Token));
        Assert.False(TransferQueueService.IsTransientTransferException(new TaskCanceledException("user cancel"), cancelledCts.Token));
    }

    [Fact]
    public async Task TransferQueueService_RetriesTransientMultipartPartFailure_AndSucceeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-retry-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "FlakyUp", Alias = "flaky-up" };
            var session = new FlakyMockS3Session(profile) { FailPart1Times = 2 };
            var logger = new ActivityLogger();
            var pool = new MultiSessionTestPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings
            {
                MultipartThresholdMb = 5,
                MultipartPartSizeMb = 5,
                VerifyIntegrity = false
            });

            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger)
            {
                MaxTransientRetries = 3,
                TransientRetryBaseDelayMs = 15
            };

            var payload = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
            var localFile = Path.Combine(tempDir, "archive.bin");
            await File.WriteAllBytesAsync(localFile, payload);

            var done = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = localFile,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "backups",
                DestinationKey = "archive.bin",
                TotalBytes = payload.Length
            });

            var snap = await done;
            Assert.Equal(TransferStatus.Completed, snap.Status);
            Assert.Equal(3, session.Part1Attempts); // 2 failures + 1 success
            Assert.Equal(payload, session.GetStoredBytes("backups", "archive.bin"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_RetriesMidStreamDownloadReset_RewindsChunkCleanlyWithoutCorruption()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-retry-dn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "FlakyDn", Alias = "flaky-dn" };
            var session = new FlakyMockS3Session(profile) { FailFirstRangeMidStream = true };
            var payload = RandomNumberGenerator.GetBytes(256 * 1024);
            session.PutObject("cdn", "asset.dat", payload);

            var logger = new ActivityLogger();
            var pool = new MultiSessionTestPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = true });

            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger)
            {
                MaxTransientRetries = 3,
                TransientRetryBaseDelayMs = 15
            };

            var dstPath = Path.Combine(tempDir, "asset.dat");
            var done = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Download,
                SourceAccountId = profile.Id,
                SourceAccountName = profile.Alias,
                SourceBucket = "cdn",
                SourceKey = "asset.dat",
                DestinationLocalPath = dstPath,
                TotalBytes = payload.Length
            });

            var snap = await done;
            Assert.Equal(TransferStatus.Completed, snap.Status);
            Assert.Equal(2, session.RangeOpenAttempts);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dstPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_DoesNotRetryPermanent403Error_AndSupportsRetryAllFailed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-batch-ops-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "BatchAcc", Alias = "batch" };
            var session = new FlakyMockS3Session(profile) { AlwaysThrowForbidden = true };
            var logger = new ActivityLogger();
            var pool = new MultiSessionTestPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });

            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger)
            {
                MaxTransientRetries = 3,
                TransientRetryBaseDelayMs = 15
            };

            var f1 = Path.Combine(tempDir, "a.txt");
            var f2 = Path.Combine(tempDir, "b.txt");
            await File.WriteAllTextAsync(f1, "hello-a");
            await File.WriteAllTextAsync(f2, "hello-b");

            var failed2 = WaitForNStatusAsync(queue, TransferStatus.Failed, 2);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = f1,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "bkt",
                DestinationKey = "a.txt",
                TotalBytes = 7
            });
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = f2,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "bkt",
                DestinationKey = "b.txt",
                TotalBytes = 7
            });

            await failed2;
            // Permanent 403 must fail immediately without retries (2 jobs -> 2 upload attempts total)
            Assert.Equal(2, session.SingleUploadAttempts);

            // Now clear 403 error and trigger RetryAllFailed()
            session.AlwaysThrowForbidden = false;
            var completed2 = WaitForNStatusAsync(queue, TransferStatus.Completed, 2);
            queue.RetryAllFailed();
            await completed2;

            Assert.Equal("hello-a", Encoding.UTF8.GetString(session.GetStoredBytes("bkt", "a.txt")));
            Assert.Equal("hello-b", Encoding.UTF8.GetString(session.GetStoredBytes("bkt", "b.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_PauseAllAndResumeAll_PausesAndCompletesQueuedJobs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-pause-all-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "PauseAcc", Alias = "pause" };
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = new FlakyMockS3Session(profile)
            {
                SingleUploadGate = gate.Task,
                OnSingleUploadStarted = () => firstStarted.TrySetResult()
            };
            var logger = new ActivityLogger();
            var pool = new MultiSessionTestPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });

            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger)
            {
                GlobalConcurrencyLimit = 1
            };

            var file = Path.Combine(tempDir, "p.bin");
            await File.WriteAllBytesAsync(file, [1, 2, 3, 4]);

            for (var i = 0; i < 3; i++)
            {
                queue.Enqueue(new TransferJobRequest
                {
                    Direction = TransferDirection.Upload,
                    SourceLocalPath = file,
                    DestinationAccountId = profile.Id,
                    DestinationAccountName = profile.Alias,
                    DestinationBucket = "bkt",
                    DestinationKey = $"p-{i}.bin",
                    TotalBytes = 4
                });
            }

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var allPaused = WaitForNStatusAsync(queue, TransferStatus.Paused, 3);
            queue.PauseAll();
            await allPaused;

            Assert.All(queue.GetAllJobs(), j => Assert.Equal(TransferStatus.Paused, j.Status));

            // Release gate and ResumeAll -> all 3 complete!
            session.SingleUploadGate = null;
            var allDone = WaitForNStatusAsync(queue, TransferStatus.Completed, 3);
            queue.ResumeAll();
            await allDone;

            Assert.All(queue.GetAllJobs(), j => Assert.Equal(TransferStatus.Completed, j.Status));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_SameAccountCopy_FallsBackToRamStream_On400InvalidArgument()
    {
        var profile = new AccountProfile
        {
            DisplayName = "CompatS3",
            Alias = "compat",
            ProviderType = StorageProviderType.CustomS3,
            ServiceUrl = "https://s3.example.com"
        };
        var payload = Encoding.UTF8.GetBytes("cross-bucket-fallback-payload-2026");
        var session = new FlakyMockS3Session(profile)
        {
            FailServerSideCopyWith = new AmazonS3Exception("InvalidArgument")
            {
                StatusCode = HttpStatusCode.BadRequest,
                ErrorCode = "InvalidArgument"
            }
        };
        session.PutObject("src-bucket", "photo.jpg", payload);

        var logger = new ActivityLogger();
        var pool = new MultiSessionTestPool(session);
        var throttler = new BandwidthThrottler();
        throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });

        await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger);

        // 1. Copy succeeds via RAM Stream fallback when CopyObject returns 400 InvalidArgument
        var doneCopy = WaitForNStatusAsync(queue, TransferStatus.Completed, 1);
        var copySnap = queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.SameAccountCopy,
            SourceAccountId = profile.Id,
            SourceAccountName = profile.Alias,
            SourceBucket = "src-bucket",
            SourceKey = "photo.jpg",
            DestinationAccountId = profile.Id,
            DestinationAccountName = profile.Alias,
            DestinationBucket = "dst-bucket",
            DestinationKey = "photo.jpg",
            TotalBytes = payload.Length
        });
        await doneCopy;

        Assert.True(session.HasObject("src-bucket", "photo.jpg"));
        Assert.True(session.HasObject("dst-bucket", "photo.jpg"));
        Assert.Equal(payload, session.GetStoredBytes("dst-bucket", "photo.jpg"));
        var finishedCopy = queue.GetAllJobs().Single(j => j.Id == copySnap.Id);
        Assert.Equal("RAM Stream Fallback", finishedCopy.IntegrityStatus);

        // 2. Move also succeeds via RAM Stream fallback and deletes source only after verified copy
        var doneMove = WaitForNStatusAsync(queue, TransferStatus.Completed, 2);
        queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.SameAccountMove,
            SourceAccountId = profile.Id,
            SourceAccountName = profile.Alias,
            SourceBucket = "src-bucket",
            SourceKey = "photo.jpg",
            DestinationAccountId = profile.Id,
            DestinationAccountName = profile.Alias,
            DestinationBucket = "dst-bucket",
            DestinationKey = "moved/photo.jpg",
            TotalBytes = payload.Length,
            DeleteSourceOnSuccess = true
        });
        await doneMove;

        Assert.False(session.HasObject("src-bucket", "photo.jpg"));
        Assert.Equal(payload, session.GetStoredBytes("dst-bucket", "moved/photo.jpg"));
    }

    [Fact]
    public async Task SyncEngine_S3ToS3_IsCaseSensitive_AndExecutesDeleteSource()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-sync-b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var srcProfile = new AccountProfile { DisplayName = "SrcS3", Alias = "src" };
            var dstProfile = new AccountProfile { DisplayName = "DstS3", Alias = "dst" };
            var srcSession = new FlakyMockS3Session(srcProfile);
            var dstSession = new FlakyMockS3Session(dstProfile);

            // Two keys differing ONLY in case (valid distinct objects on S3!)
            srcSession.PutObject("src-bkt", "docs/README.md", Encoding.UTF8.GetBytes("UPPER"));
            srcSession.PutObject("src-bkt", "docs/readme.md", Encoding.UTF8.GetBytes("lower"));

            var logger = new ActivityLogger();
            var pool = new MultiSessionTestPool(srcSession, dstSession);
            var throttler = new BandwidthThrottler();
            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger);
            var sync = new SyncEngine(pool, queue, logger);

            var request = new SyncRequest
            {
                Source = new SyncEndpoint
                {
                    Kind = SyncEndpointKind.S3BucketPrefix,
                    AccountId = srcProfile.Id,
                    AccountAlias = srcProfile.Alias,
                    BucketName = "src-bkt",
                    Prefix = "docs/"
                },
                Destination = new SyncEndpoint
                {
                    Kind = SyncEndpointKind.S3BucketPrefix,
                    AccountId = dstProfile.Id,
                    AccountAlias = dstProfile.Alias,
                    BucketName = "dst-bkt",
                    Prefix = "docs/"
                },
                Mode = SyncMode.OneWayCopy
            };

            var plan = await sync.AnalyzeAsync(request);
            Assert.Equal(2, plan.Actions.Count);
            Assert.Contains(plan.Actions, a => a.RelativePath == "README.md" && a.Action == SyncActionKind.CrossAccountStreamCopy);
            Assert.Contains(plan.Actions, a => a.RelativePath == "readme.md" && a.Action == SyncActionKind.CrossAccountStreamCopy);

            // Verify DeleteSource executes for S3 source
            var deleteS3Plan = new SyncPlan
            {
                Request = request,
                Actions = [new SyncActionItem { RelativePath = "readme.md", Action = SyncActionKind.DeleteSource, Reason = "Test S3 delete source" }]
            };
            var deletedS3 = await sync.ExecutePlanAsync(deleteS3Plan, deleteS3Plan.Actions);
            Assert.Equal(1, deletedS3);
            Assert.False(srcSession.HasObject("src-bkt", "docs/readme.md"));
            Assert.True(srcSession.HasObject("src-bkt", "docs/README.md"));

            // Verify DeleteSource executes safely for Local source
            var localFile = Path.Combine(tempDir, "obsolete.txt");
            await File.WriteAllTextAsync(localFile, "bye");
            var localDeletePlan = new SyncPlan
            {
                Request = new SyncRequest
                {
                    Source = new SyncEndpoint { Kind = SyncEndpointKind.LocalDirectory, LocalPath = tempDir },
                    Destination = request.Destination
                },
                Actions = [new SyncActionItem { RelativePath = "obsolete.txt", Action = SyncActionKind.DeleteSource, Reason = "Test local delete source" }]
            };

            var deletedLocal = await sync.ExecutePlanAsync(localDeletePlan, localDeletePlan.Actions);
            Assert.Equal(1, deletedLocal);
            Assert.False(File.Exists(localFile));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // ── Helpers & Mocks ──────────────────────────────────────────────

    private static Task<TransferJobSnapshot> WaitForTerminalAsync(TransferQueueService queue)
    {
        var tcs = new TaskCompletionSource<TransferJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, TransferJobSnapshot snap)
        {
            if (snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                queue.JobUpdated -= Handler;
                tcs.TrySetResult(snap);
            }
        }

        queue.JobUpdated += Handler;
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static Task WaitForNStatusAsync(TransferQueueService queue, TransferStatus target, int count)
    {
        var matchedIds = new ConcurrentDictionary<Guid, byte>();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, TransferJobSnapshot snap)
        {
            if (snap.Status == target)
            {
                matchedIds[snap.Id] = 1;
                if (matchedIds.Count >= count)
                {
                    queue.JobUpdated -= Handler;
                    tcs.TrySetResult();
                }
            }
        }

        queue.JobUpdated += Handler;

        // Also inspect already-reached states in case events fired just before subscription
        foreach (var existing in queue.GetAllJobs())
        {
            if (existing.Status == target)
            {
                matchedIds[existing.Id] = 1;
            }
        }

        if (matchedIds.Count >= count)
        {
            queue.JobUpdated -= Handler;
            tcs.TrySetResult();
        }

        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class MultiSessionTestPool(params IS3AccountSession[] sessions) : IMultiAccountConnectionPool
    {
        private readonly Dictionary<Guid, IS3AccountSession> _map = sessions.ToDictionary(s => s.Profile.Id);
        public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged { add { } remove { } }
        public Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default) => Task.FromResult(_map[profile.Id]);
        public Task DisconnectAsync(Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default) => Task.CompletedTask;
        public IS3AccountSession? GetSession(Guid accountId) => _map.TryGetValue(accountId, out var s) ? s : null;
        public AccountConnectionState GetState(Guid accountId) => _map.ContainsKey(accountId) ? AccountConnectionState.Connected : AccountConnectionState.Disconnected;
        public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() => _map.Values.ToArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FlakyMockS3Session(AccountProfile profile) : MockS3SessionBase(profile)
    {
        private sealed record StoredObj(byte[] Data, string ETag);
        private sealed class MpState(string bucket, string key)
        {
            public string Bucket { get; } = bucket;
            public string Key { get; } = key;
            public ConcurrentDictionary<int, byte[]> Parts { get; } = new();
        }

        private readonly ConcurrentDictionary<(string Bucket, string Key), StoredObj> _objects = new();
        private readonly ConcurrentDictionary<string, MpState> _uploads = new();

        public int FailPart1Times { get; set; }
        public int Part1Attempts { get; private set; }
        public bool FailFirstRangeMidStream { get; set; }
        public int RangeOpenAttempts { get; private set; }
        public bool AlwaysThrowForbidden { get; set; }
        public int SingleUploadAttempts { get; private set; }
        public Task? SingleUploadGate { get; set; }
        public Action? OnSingleUploadStarted { get; set; }
        public Exception? FailServerSideCopyWith { get; set; }

        public void PutObject(string bucket, string key, byte[] data)
        {
            var md5 = ChecksumCalculator.ComputeHex(data, CoreChecksumMode.Md5);
            _objects[(bucket, key)] = new StoredObj(data, md5);
        }

        public bool HasObject(string bucket, string key) => _objects.ContainsKey((bucket, key));
        public byte[] GetStoredBytes(string bucket, string key) => _objects[(bucket, key)].Data;

        public override Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(
            string bucketName, string prefix, bool requesterPays = false, CancellationToken ct = default)
        {
            IReadOnlyList<S3ObjectItem> list = _objects
                .Where(kv => kv.Key.Bucket == bucketName && kv.Key.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kv => new S3ObjectItem(
                    Profile.Id, bucketName, kv.Key.Key, kv.Key.Key[prefix.Length..], false,
                    kv.Value.Data.Length, DateTimeOffset.UtcNow, kv.Value.ETag, "STANDARD"))
                .ToList();
            return Task.FromResult(list);
        }

        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(
            ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            return Task.FromResult(new ObjectDetailedMetadata(
                address, "application/octet-stream", obj.Data.Length, obj.ETag, DateTimeOffset.UtcNow,
                "STANDARD", "None", null, null, null, null, null,
                new Dictionary<string, string>(), new Dictionary<string, string>()));
        }

        public override Task<Stream> OpenReadRangeStreamAsync(
            ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default)
        {
            RangeOpenAttempts++;
            var obj = _objects[(address.BucketName, address.Key)];
            var len = (int)Math.Min(endByteInclusive - startByte + 1, obj.Data.Length - startByte);
            var slice = obj.Data.AsSpan((int)startByte, len).ToArray();

            if (FailFirstRangeMidStream && RangeOpenAttempts == 1)
            {
                return Task.FromResult<Stream>(new FailMidwayStream(slice, failAfterBytes: Math.Min(32_768, slice.Length / 2)));
            }

            return Task.FromResult<Stream>(new MemoryStream(slice, writable: false));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(_objects[(address.BucketName, address.Key)].Data, writable: false));

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            var take = Math.Min(maxBytes, obj.Data.Length);
            return Task.FromResult(new ObjectPreviewSlice(address, "application/octet-stream", obj.Data.Length, obj.Data[..take], obj.Data.Length > take));
        }

        public override async Task UploadStreamAsync(
            string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            SingleUploadAttempts++;
            OnSingleUploadStarted?.Invoke();
            if (SingleUploadGate is { } gate)
            {
                await gate.WaitAsync(ct);
            }

            if (AlwaysThrowForbidden)
            {
                throw new AmazonS3Exception("Access Denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" };
            }

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            PutObject(bucketName, key, ms.ToArray());
        }

        public override Task<string> InitiateMultipartUploadAsync(
            string bucketName, string key, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null,
            CancellationToken ct = default)
        {
            var id = "mp-" + Guid.NewGuid().ToString("N");
            _uploads[id] = new MpState(bucketName, key);
            return Task.FromResult(id);
        }

        public override async Task<UploadedPartInfo> UploadPartAsync(
            string bucketName, string key, string uploadId, int partNumber, Stream partStream, long partSize, CancellationToken ct = default)
        {
            if (partNumber == 1)
            {
                Part1Attempts++;
                if (Part1Attempts <= FailPart1Times)
                {
                    throw new HttpRequestException("Simulated 503 SlowDown transient failure");
                }
            }

            using var ms = new MemoryStream();
            await partStream.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            _uploads[uploadId].Parts[partNumber] = bytes;
            var md5 = ChecksumCalculator.ComputeHex(bytes, CoreChecksumMode.Md5);
            return new UploadedPartInfo(partNumber, md5, bytes.Length, md5);
        }

        public override Task<string> CompleteMultipartUploadAsync(
            string bucketName, string key, string uploadId, IReadOnlyList<UploadedPartInfo> parts, CancellationToken ct = default)
        {
            var mp = _uploads[uploadId];
            using var final = new MemoryStream();
            foreach (var p in parts.OrderBy(x => x.PartNumber))
            {
                final.Write(mp.Parts[p.PartNumber]);
            }

            var bytes = final.ToArray();
            var etag = ChecksumCalculator.ComputeHex(bytes, CoreChecksumMode.Md5);
            _objects[(bucketName, key)] = new StoredObj(bytes, etag);
            _uploads.TryRemove(uploadId, out _);
            return Task.FromResult(etag);
        }

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default)
        {
            if (FailServerSideCopyWith is not null)
            {
                throw FailServerSideCopyWith;
            }

            _objects[(destinationBucket, destinationKey)] = _objects[(sourceBucket, sourceKey)];
            return Task.CompletedTask;
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            var count = 0;
            foreach (var k in keys)
            {
                if (_objects.TryRemove((bucketName, k), out _)) count++;
            }

            return Task.FromResult(count);
        }

        private sealed class FailMidwayStream(byte[] data, int failAfterBytes) : Stream
        {
            private int _pos;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).Result;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_pos >= failAfterBytes)
                {
                    throw new IOException("Simulated TCP connection reset mid-chunk");
                }

                var allowed = Math.Min(buffer.Length, failAfterBytes - _pos);
                data.AsSpan(_pos, allowed).CopyTo(buffer.Span);
                _pos += allowed;
                return ValueTask.FromResult(allowed);
            }
        }
    }
}
