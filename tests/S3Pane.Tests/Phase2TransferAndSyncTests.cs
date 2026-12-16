using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.Persistence;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class Phase2TransferAndSyncTests
{
    [Fact]
    public void ChecksumCalculator_MatchesStandardVectorsAndMultipartETag()
    {
        var vector = Encoding.ASCII.GetBytes("123456789");

        Assert.Equal("cbf43926", ChecksumCalculator.ComputeHex(vector, ChecksumMode.Crc32));
        Assert.Equal("e3069283", ChecksumCalculator.ComputeHex(vector, ChecksumMode.Crc32C));
        Assert.Equal("25f9e794323b453885f5181f1b624d0b", ChecksumCalculator.ComputeHex(vector, ChecksumMode.Md5));
        Assert.Equal("f7c3bc1d808e04732adf679965ccc34ca7ae3441", ChecksumCalculator.ComputeHex(vector, ChecksumMode.Sha1));
        Assert.Equal("15e2b0d3c33891ebb0f1ef609ec419420c20e320ce94c65fbc8c3312448eb225", ChecksumCalculator.ComputeHex(vector, ChecksumMode.Sha256));

        var part1 = ChecksumCalculator.ComputeHex("hello"u8, ChecksumMode.Md5);
        var part2 = ChecksumCalculator.ComputeHex("world"u8, ChecksumMode.Md5);
        var mpETag = ChecksumCalculator.ComputeAwsMultipartETag([part1, part2]);
        Assert.EndsWith("-2", mpETag, StringComparison.Ordinal);
        Assert.Equal(34, mpETag.Length);
    }

    [Fact]
    public void TransferFilterEngine_EvaluatesGlobsAndRegexPatterns()
    {
        Assert.False(TransferFilterEngine.ShouldInclude("cache/temp.tmp", "", "*.tmp;Thumbs.db"));
        Assert.False(TransferFilterEngine.ShouldInclude(".git/config", "", ".git/*"));
        Assert.True(TransferFilterEngine.ShouldInclude("data/report.parquet", "*.parquet;*.csv", "*.tmp"));
        Assert.False(TransferFilterEngine.ShouldInclude("data/report.json", "*.parquet;*.csv", "*.tmp"));
        Assert.True(TransferFilterEngine.ShouldInclude("backup_2026.zip", @"re:^backup_\d+\.zip$", ""));
        Assert.False(TransferFilterEngine.ShouldInclude("backup_abc.zip", @"re:^backup_\d+\.zip$", ""));
    }

    [Fact]
    public async Task BandwidthThrottler_EnforcesActiveAndScheduledLimits()
    {
        var throttler = new BandwidthThrottler();
        var settings = new TransferSettings
        {
            EnableBandwidthLimit = true,
            MaxBandwidthKbps = 500, // 500 KB/s
            EnableBandwidthSchedule = true,
            ScheduleStartHour = 9,
            ScheduleEndHour = 17,
            ScheduledBandwidthKbps = 100
        };
        throttler.UpdateSettings(settings);

        Assert.Equal(100 * 1024L, settings.GetActiveBandwidthLimitBytesPerSecond(new DateTime(2026, 12, 16, 10, 0, 0)));
        Assert.Equal(500 * 1024L, settings.GetActiveBandwidthLimitBytesPerSecond(new DateTime(2026, 12, 16, 20, 0, 0)));

        // Active pacing test: 200 KB/s cap -> requesting 2x 128 KB chunks forces throttling delay
        throttler.UpdateSettings(new TransferSettings { EnableBandwidthLimit = true, MaxBandwidthKbps = 200 });
        var sw = Stopwatch.StartNew();
        await throttler.WaitForBudgetAsync(128 * 1024);
        await throttler.WaitForBudgetAsync(128 * 1024);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 150, $"Expected throttling delay >= 150ms, got {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task SqliteTransferAndSettingsRepository_RoundTripsSettingsAndPausedJob()
    {
        var tempDir = CreateTempDir("s3pane-p2-repo-");
        var dbPath = Path.Combine(tempDir, "s3pane.db");
        try
        {
            var repo1 = new SqliteTransferAndSettingsRepository(dbPath);
            var settings = new TransferSettings
            {
                GlobalConcurrencyLimit = 12,
                MultipartThresholdMb = 32,
                MultipartPartSizeMb = 16,
                EnableBandwidthLimit = true,
                MaxBandwidthKbps = 4096,
                ProxyEnabled = true,
                ProxyProtocol = ProxyProtocol.Socks5,
                ProxyHost = "127.0.0.1",
                ProxyPort = 1080
            };

            await repo1.SaveTransferSettingsAsync(settings);

            var job = new TransferJobSnapshot
            {
                Id = Guid.NewGuid(),
                Request = new TransferJobRequest
                {
                    Direction = TransferDirection.Upload,
                    SourceLocalPath = @"C:\data\huge.bin",
                    DestinationAccountId = Guid.NewGuid(),
                    DestinationAccountName = "aws-prod",
                    DestinationBucket = "backups",
                    DestinationKey = "huge.bin",
                    TotalBytes = 50_000_000
                },
                Status = TransferStatus.Running,
                BytesTransferred = 33_554_432,
                TotalBytes = 50_000_000,
                UploadId = "upload-abc-123",
                CompletedParts =
                [
                    new UploadedPartInfo(1, "etag1", 16_777_216, "00112233445566778899aabbccddeeff"),
                    new UploadedPartInfo(2, "etag2", 16_777_216, "ffeeddccbbaa99887766554433221100")
                ]
            };
            await repo1.SaveJobAsync(job);

            // Re-open with brand-new repository instance (simulates app restart)
            var repo2 = new SqliteTransferAndSettingsRepository(dbPath);
            var loadedSettings = await repo2.LoadTransferSettingsAsync();
            Assert.Equal(12, loadedSettings.GlobalConcurrencyLimit);
            Assert.Equal(ProxyProtocol.Socks5, loadedSettings.ProxyProtocol);
            Assert.Equal(1080, loadedSettings.ProxyPort);

            var restoredJobs = await repo2.GetActiveOrPausedJobsAsync();
            Assert.Single(restoredJobs);
            Assert.Equal(TransferStatus.Paused, restoredJobs[0].Status); // Running -> Paused on restart
            Assert.Equal("upload-abc-123", restoredJobs[0].UploadId);
            Assert.Equal(2, restoredJobs[0].CompletedParts.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task TransferQueueService_ResumesMultipartUploadAcrossRestart_WithoutReuploadingCompletedParts()
    {
        var tempDir = CreateTempDir("s3pane-p2-mp-resume-");
        var dbPath = Path.Combine(tempDir, "s3pane.db");
        var localFile = Path.Combine(tempDir, "video_12mb.bin");

        try
        {
            // 12 MB random payload with 5 MB parts -> Part 1 (5 MB), Part 2 (5 MB), Part 3 (2 MB)
            const int partSize = 5 * 1024 * 1024;
            var payload = new byte[12 * 1024 * 1024];
            RandomNumberGenerator.Fill(payload);
            await File.WriteAllBytesAsync(localFile, payload);

            var profile = new AccountProfile { DisplayName = "AWS Prod", Alias = "aws-prod" };
            await using var session = new MockMultipartS3Session(profile);
            var pool = new MockConnectionPool(session);
            var repo = new SqliteTransferAndSettingsRepository(dbPath);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings
            {
                MultipartThresholdMb = 5,
                MultipartPartSizeMb = 5,
                VerifyIntegrity = true
            });

            // Pre-upload Parts 1 & 2 into the mock S3 session and save paused job state into SQLite
            var uploadId = await session.InitiateMultipartUploadAsync("archive", "videos/video_12mb.bin");
            var part1Md5 = ChecksumCalculator.ComputeHex(payload.AsSpan(0, partSize), ChecksumMode.Md5);
            var part2Md5 = ChecksumCalculator.ComputeHex(payload.AsSpan(partSize, partSize), ChecksumMode.Md5);

            var p1 = await session.UploadPartAsync("archive", "videos/video_12mb.bin", uploadId, 1, new MemoryStream(payload, 0, partSize), partSize);
            var p2 = await session.UploadPartAsync("archive", "videos/video_12mb.bin", uploadId, 2, new MemoryStream(payload, partSize, partSize), partSize);
            session.UploadedPartCalls.Clear(); // Reset call tracker before simulating app restart!

            var savedJob = new TransferJobSnapshot
            {
                Id = Guid.NewGuid(),
                Request = new TransferJobRequest
                {
                    Direction = TransferDirection.Upload,
                    SourceLocalPath = localFile,
                    DestinationAccountId = profile.Id,
                    DestinationAccountName = profile.Alias,
                    DestinationBucket = "archive",
                    DestinationKey = "videos/video_12mb.bin",
                    TotalBytes = payload.Length
                },
                Status = TransferStatus.Paused,
                BytesTransferred = 2 * partSize,
                TotalBytes = payload.Length,
                UploadId = uploadId,
                CompletedParts = [p1 with { Md5Hex = part1Md5 }, p2 with { Md5Hex = part2Md5 }]
            };
            await repo.SaveJobAsync(savedJob);

            // Brand-new TransferQueueService restores SQLite state and resumes!
            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, new ActivityLogger(), repo);
            await queue.RestorePersistedJobsAsync();

            var doneTcs = new TaskCompletionSource<TransferJobSnapshot>();
            queue.JobUpdated += (_, snap) =>
            {
                if (snap.Id == savedJob.Id && snap.Status is TransferStatus.Completed or TransferStatus.Failed)
                {
                    doneTcs.TrySetResult(snap);
                }
            };

            queue.Resume(savedJob.Id);
            var finalSnap = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(TransferStatus.Completed, finalSnap.Status);
            Assert.StartsWith("Verified (Multipart ETag", finalSnap.IntegrityStatus, StringComparison.Ordinal);
            // Only Part 3 should have been uploaded after resume!
            Assert.Equal([3], session.UploadedPartCalls.ToArray());

            var stored = session.GetObjectBytes("archive", "videos/video_12mb.bin");
            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), Convert.ToHexString(SHA256.HashData(stored)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task TransferQueueService_ResumesRangeChunkedDownloadFromPartFile_AndVerifiesMd5()
    {
        var tempDir = CreateTempDir("s3pane-p2-dl-resume-");
        var targetFile = Path.Combine(tempDir, "dataset.bin");
        var partFile = targetFile + TransferQueueService.PartialDownloadExtension;

        try
        {
            var payload = new byte[3 * 1024 * 1024]; // 3 MB
            RandomNumberGenerator.Fill(payload);

            // Simulate 1 MB already downloaded in .s3panepart from a previous interrupted session
            const int alreadyDownloaded = 1 * 1024 * 1024;
            await File.WriteAllBytesAsync(partFile, payload[..alreadyDownloaded]);

            var profile = new AccountProfile { DisplayName = "R2 CDN", Alias = "cf-r2" };
            await using var session = new MockMultipartS3Session(profile);
            session.SeedObject("cdn", "dataset.bin", payload);

            var pool = new MockConnectionPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { DownloadChunkSizeMb = 1, VerifyIntegrity = true });

            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, new ActivityLogger());

            var doneTcs = new TaskCompletionSource<TransferJobSnapshot>();
            var job = queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Download,
                SourceAccountId = profile.Id,
                SourceAccountName = profile.Alias,
                SourceBucket = "cdn",
                SourceKey = "dataset.bin",
                DestinationLocalPath = targetFile,
                TotalBytes = payload.Length
            });

            queue.JobUpdated += (_, snap) =>
            {
                if (snap.Id == job.Id && snap.Status is TransferStatus.Completed or TransferStatus.Failed)
                {
                    doneTcs.TrySetResult(snap);
                }
            };

            var finalSnap = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(TransferStatus.Completed, finalSnap.Status);
            Assert.Equal("Verified (MD5)", finalSnap.IntegrityStatus);
            Assert.False(File.Exists(partFile));
            Assert.True(File.Exists(targetFile));
            // Confirm first byte range started at 1 MB (never re-downloaded first 1 MB!)
            Assert.Equal(alreadyDownloaded, session.RequestedRangeStarts.First());

            var downloaded = await File.ReadAllBytesAsync(targetFile);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), Convert.ToHexString(SHA256.HashData(downloaded)));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task SyncEngine_PerformsLocalToS3_AndCrossAccountMirrorSync()
    {
        var tempDir = CreateTempDir("s3pane-p2-sync-");
        try
        {
            var localDir = Path.Combine(tempDir, "local");
            Directory.CreateDirectory(Path.Combine(localDir, "sub"));
            await File.WriteAllTextAsync(Path.Combine(localDir, "keep.txt"), "same-content");
            await File.WriteAllTextAsync(Path.Combine(localDir, "sub", "new.txt"), "brand-new-file");
            await File.WriteAllTextAsync(Path.Combine(localDir, "ignored.tmp"), "should-be-filtered");

            var awsProfile = new AccountProfile { DisplayName = "AWS Prod", Alias = "aws-prod", ProviderType = StorageProviderType.AwsS3 };
            var r2Profile = new AccountProfile { DisplayName = "Cloudflare R2", Alias = "cf-r2", ProviderType = StorageProviderType.CloudflareR2 };

            await using var awsSession = new MockMultipartS3Session(awsProfile);
            await using var r2Session = new MockMultipartS3Session(r2Profile);

            var pool = new MockConnectionPool(awsSession, r2Session);
            var throttler = new BandwidthThrottler();
            var logger = new ActivityLogger();
            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger);
            var syncEngine = new SyncEngine(pool, queue, logger);

            // 1. Local -> AWS S3 sync (must skip ignored.tmp and upload 2 files)
            var localToAwsPlan = await syncEngine.AnalyzeAsync(new SyncRequest
            {
                Source = new SyncEndpoint { Kind = SyncEndpointKind.LocalDirectory, LocalPath = localDir },
                Destination = new SyncEndpoint { Kind = SyncEndpointKind.S3BucketPrefix, AccountId = awsProfile.Id, AccountAlias = awsProfile.Alias, BucketName = "prod-bucket", Prefix = "app/" },
                Mode = SyncMode.OneWayCopy,
                CompareMode = SyncCompareMode.ETagOrMd5,
                ExcludePatterns = "*.tmp"
            });

            Assert.Equal(2, localToAwsPlan.TransferCount);
            Assert.DoesNotContain(localToAwsPlan.Actions, a => a.RelativePath.Contains("ignored.tmp", StringComparison.OrdinalIgnoreCase));

            await ExecuteAndWaitForTransfersAsync(syncEngine, queue, localToAwsPlan);
            Assert.Equal("brand-new-file", Encoding.UTF8.GetString(awsSession.GetObjectBytes("prod-bucket", "app/sub/new.txt")));

            // 2. Cross-Account Mirror Sync: AWS S3 -> Cloudflare R2
            // Seed R2 with identical keep.txt + extraneous stale.old
            r2Session.SeedObject("r2-mirror", "backup/keep.txt", Encoding.UTF8.GetBytes("same-content"));
            r2Session.SeedObject("r2-mirror", "backup/stale.old", Encoding.UTF8.GetBytes("old-garbage"));

            var crossPlan = await syncEngine.AnalyzeAsync(new SyncRequest
            {
                Source = new SyncEndpoint { Kind = SyncEndpointKind.S3BucketPrefix, AccountId = awsProfile.Id, AccountAlias = awsProfile.Alias, BucketName = "prod-bucket", Prefix = "app/" },
                Destination = new SyncEndpoint { Kind = SyncEndpointKind.S3BucketPrefix, AccountId = r2Profile.Id, AccountAlias = r2Profile.Alias, BucketName = "r2-mirror", Prefix = "backup/" },
                Mode = SyncMode.OneWayMirror,
                CompareMode = SyncCompareMode.ETagOrMd5
            });

            Assert.Contains(crossPlan.Actions, a => a.RelativePath == "sub/new.txt" && a.Action == SyncActionKind.CrossAccountStreamCopy);
            Assert.Contains(crossPlan.Actions, a => a.RelativePath == "stale.old" && a.Action == SyncActionKind.DeleteDestination);
            Assert.Contains(crossPlan.Actions, a => a.RelativePath == "keep.txt" && a.Action == SyncActionKind.SkipIdentical);

            await ExecuteAndWaitForTransfersAsync(syncEngine, queue, crossPlan);

            Assert.True(r2Session.ContainsObject("r2-mirror", "backup/sub/new.txt"));
            Assert.Equal("brand-new-file", Encoding.UTF8.GetString(r2Session.GetObjectBytes("r2-mirror", "backup/sub/new.txt")));
            Assert.False(r2Session.ContainsObject("r2-mirror", "backup/stale.old"));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    private static async Task ExecuteAndWaitForTransfersAsync(ISyncEngine engine, ITransferQueueService queue, SyncPlan plan)
    {
        var actionable = plan.Actions.Where(a => a.Action != SyncActionKind.SkipIdentical).ToList();
        var expectedTransfers = plan.TransferCount;
        var completed = 0;
        var tcs = new TaskCompletionSource();

        if (expectedTransfers == 0)
        {
            tcs.SetResult();
        }

        void Handler(object? _, TransferJobSnapshot snap)
        {
            if (snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                if (snap.Status == TransferStatus.Failed)
                {
                    tcs.TrySetException(new Exception(snap.ErrorMessage));
                }
                else if (Interlocked.Increment(ref completed) >= expectedTransfers)
                {
                    tcs.TrySetResult();
                }
            }
        }

        queue.JobUpdated += Handler;
        try
        {
            await engine.ExecutePlanAsync(plan, actionable);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            queue.JobUpdated -= Handler;
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class MockConnectionPool : IMultiAccountConnectionPool
    {
        private readonly Dictionary<Guid, IS3AccountSession> _sessions;

        public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged { add { } remove { } }

        public MockConnectionPool(params IS3AccountSession[] sessions)
        {
            _sessions = sessions.ToDictionary(s => s.Profile.Id);
        }

        public Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default) => Task.FromResult(_sessions[profile.Id]);
        public Task DisconnectAsync(Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default) => Task.CompletedTask;
        public IS3AccountSession? GetSession(Guid accountId) => _sessions.GetValueOrDefault(accountId);
        public AccountConnectionState GetState(Guid accountId) => _sessions.ContainsKey(accountId) ? AccountConnectionState.Connected : AccountConnectionState.Disconnected;
        public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() => _sessions.Values.ToArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MockMultipartS3Session(AccountProfile profile) : MockS3SessionBase(profile)
    {
        private readonly ConcurrentDictionary<(string Bucket, string Key), StoredObj> _objects = new();
        private readonly ConcurrentDictionary<string, MultipartBuffer> _uploads = new();

        public List<int> UploadedPartCalls { get; } = [];
        public List<long> RequestedRangeStarts { get; } = [];

        public void SeedObject(string bucket, string key, byte[] data, string contentType = "application/octet-stream")
        {
            var md5 = ChecksumCalculator.ComputeHex(data, ChecksumMode.Md5);
            _objects[(bucket, key)] = new StoredObj(data, contentType, md5, DateTimeOffset.UtcNow);
        }

        public bool ContainsObject(string bucket, string key) => _objects.ContainsKey((bucket, key));
        public byte[] GetObjectBytes(string bucket, string key) => _objects[(bucket, key)].Data;

        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            return Task.FromResult(new ObjectDetailedMetadata(
                address, obj.ContentType, obj.Data.Length, obj.ETag, obj.LastModifiedUtc,
                "STANDARD", "None", null, null, null, null, null,
                new Dictionary<string, string>(), new Dictionary<string, string>()));
        }

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            var len = Math.Min(maxBytes, obj.Data.Length);
            return Task.FromResult(new ObjectPreviewSlice(address, obj.ContentType, obj.Data.Length, obj.Data[..len], obj.Data.Length > len));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, writable: false));
        }

        public override Task<Stream> OpenReadRangeStreamAsync(ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default)
        {
            RequestedRangeStarts.Add(startByte);
            var obj = _objects[(address.BucketName, address.Key)];
            var len = (int)Math.Min(endByteInclusive - startByte + 1, obj.Data.Length - startByte);
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, (int)startByte, len, writable: false));
        }

        public override Task<string> InitiateMultipartUploadAsync(string bucketName, string key, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null, CancellationToken ct = default)
        {
            var id = "mp-" + Guid.NewGuid().ToString("N");
            _uploads[id] = new MultipartBuffer(bucketName, key, contentType ?? "application/octet-stream");
            return Task.FromResult(id);
        }

        public override async Task<UploadedPartInfo> UploadPartAsync(string bucketName, string key, string uploadId, int partNumber, Stream partStream, long partSize, CancellationToken ct = default)
        {
            UploadedPartCalls.Add(partNumber);
            using var ms = new MemoryStream();
            await partStream.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            var md5 = ChecksumCalculator.ComputeHex(bytes, ChecksumMode.Md5);
            _uploads[uploadId].Parts[partNumber] = (bytes, md5);
            return new UploadedPartInfo(partNumber, md5, bytes.Length, md5);
        }

        public override Task<string> CompleteMultipartUploadAsync(string bucketName, string key, string uploadId, IReadOnlyList<UploadedPartInfo> parts, CancellationToken ct = default)
        {
            var mp = _uploads[uploadId];
            var ordered = parts.OrderBy(p => p.PartNumber).ToList();
            using var final = new MemoryStream();
            var md5s = new List<string>();
            foreach (var p in ordered)
            {
                var (bytes, md5) = mp.Parts[p.PartNumber];
                final.Write(bytes);
                md5s.Add(md5);
            }

            var etag = ChecksumCalculator.ComputeAwsMultipartETag(md5s);
            _objects[(bucketName, key)] = new StoredObj(final.ToArray(), mp.ContentType, etag, DateTimeOffset.UtcNow);
            _uploads.TryRemove(uploadId, out _);
            return Task.FromResult(etag);
        }

        public override Task AbortMultipartUploadAsync(string bucketName, string key, string uploadId, CancellationToken ct = default)
        {
            _uploads.TryRemove(uploadId, out _);
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<IncompleteMultipartUploadInfo>> ListIncompleteMultipartUploadsAsync(string bucketName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IncompleteMultipartUploadInfo>>(
                _uploads
                    .Where(kv => kv.Value.Bucket == bucketName)
                    .Select(kv => new IncompleteMultipartUploadInfo(Profile.Id, bucketName, kv.Value.Key, kv.Key, DateTimeOffset.UtcNow, "STANDARD"))
                    .ToList());

        public override Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(string bucketName, string prefix, bool requesterPays = false, CancellationToken ct = default)
        {
            var norm = S3PathHelper.NormalizePrefix(prefix);
            var items = _objects
                .Where(kv => kv.Key.Bucket == bucketName && kv.Key.Key.StartsWith(norm, StringComparison.Ordinal))
                .Select(kv => new S3ObjectItem(
                    Profile.Id,
                    bucketName,
                    kv.Key.Key,
                    kv.Key.Key[norm.Length..],
                    false,
                    kv.Value.Data.Length,
                    kv.Value.LastModifiedUtc,
                    kv.Value.ETag,
                    "STANDARD"))
                .ToList();
            return Task.FromResult<IReadOnlyList<S3ObjectItem>>(items);
        }

        public override async Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            progress?.Report(bytes.Length);
            SeedObject(bucketName, key, bytes, contentType ?? "application/octet-stream");
        }

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default)
        {
            _objects[(destinationBucket, destinationKey)] = _objects[(sourceBucket, sourceKey)];
            return Task.CompletedTask;
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            var deleted = 0;
            foreach (var k in keys)
            {
                if (_objects.TryRemove((bucketName, k), out _))
                {
                    deleted++;
                }
            }

            return Task.FromResult(deleted);
        }

        private sealed record StoredObj(byte[] Data, string ContentType, string ETag, DateTimeOffset LastModifiedUtc);
        private sealed class MultipartBuffer(string bucket, string key, string contentType)
        {
            public string Bucket { get; } = bucket;
            public string Key { get; } = key;
            public string ContentType { get; } = contentType;
            public ConcurrentDictionary<int, (byte[] Bytes, string Md5)> Parts { get; } = new();
        }
    }
}
