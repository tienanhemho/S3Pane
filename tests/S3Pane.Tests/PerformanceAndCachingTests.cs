using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Logging;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class PerformanceAndCachingTests
{
    [Fact]
    public void SharedObjectCache_CachesMetadataPayloadAndDirectoryListings_WithMultiAccountIsolationAndInvalidation()
    {
        var cache = new SharedObjectCache(maxPayloadBytes: 2 * 1024 * 1024);
        var acc1 = Guid.NewGuid();
        var acc2 = Guid.NewGuid();

        var addr1 = new ObjectAddress(acc1, "assets", "images/hero.png");
        var addr2 = new ObjectAddress(acc2, "assets", "images/hero.png");

        // 1) Metadata cache is isolated by AccountId
        var meta1 = new ObjectDetailedMetadata(addr1, "image/png", 1024, "etag1", DateTimeOffset.UtcNow, "STANDARD", "None", null, null, null, null, null, new Dictionary<string, string>(), new Dictionary<string, string>());
        cache.SetMetadata(meta1);
        Assert.True(cache.TryGetMetadata(addr1, out var hitMeta));
        Assert.Equal("etag1", hitMeta!.ETag);
        Assert.False(cache.TryGetMetadata(addr2, out _));

        // 2) Payload slice reuse: full non-truncated slice satisfies any requested maxBytes
        var bytes = new byte[4096];
        Array.Fill(bytes, (byte)0x55);
        var fullSlice = new ObjectPreviewSlice(addr1, "image/png", 4096, bytes, IsTruncated: false);
        cache.SetPayloadSlice(fullSlice, "etag1");

        Assert.True(cache.TryGetPayloadSlice(addr1, "etag1", requiredMaxBytes: 262_144, out var hitSlice));
        Assert.Equal(4096, hitSlice!.Bytes.Length);
        // ETag change automatically misses cache!
        Assert.False(cache.TryGetPayloadSlice(addr1, "etag2", requiredMaxBytes: 262_144, out _));

        // Truncated slice (1 KB of 10 MB) satisfies 1 KB request but misses 4 KB request
        var bigAddr = new ObjectAddress(acc1, "assets", "logs/huge.log");
        var truncatedSlice = new ObjectPreviewSlice(bigAddr, "text/plain", 10_000_000, new byte[1024], IsTruncated: true);
        cache.SetPayloadSlice(truncatedSlice, "etag-big");
        Assert.True(cache.TryGetPayloadSlice(bigAddr, "etag-big", requiredMaxBytes: 1024, out _));
        Assert.False(cache.TryGetPayloadSlice(bigAddr, "etag-big", requiredMaxBytes: 4096, out _));

        // 3) Directory listing cache & targeted invalidation on object mutation
        var items = new List<S3ObjectItem>
        {
            new(acc1, "assets", "images/hero.png", "hero.png", false, 4096, DateTimeOffset.UtcNow, "etag1", "STANDARD")
        };
        cache.SetDirectoryListing(acc1, "assets", "images/", items, "token-page-2", isTruncated: true);
        cache.SetDirectoryListing(acc1, "assets", "other/", items, null, isTruncated: false);

        Assert.True(cache.TryGetDirectoryListing(acc1, "assets", "images", out var dirHit));
        Assert.Equal("token-page-2", dirHit!.NextContinuationToken);
        Assert.True(dirHit.IsTruncated);

        // Invalidating "images/hero.png" clears metadata, payload, AND "images/" dir cache, but preserves "other/"!
        cache.InvalidateObject(acc1, "assets", "images/hero.png");
        Assert.False(cache.TryGetMetadata(addr1, out _));
        Assert.False(cache.TryGetPayloadSlice(addr1, "etag1", 1024, out _));
        Assert.False(cache.TryGetDirectoryListing(acc1, "assets", "images/", out _));
        Assert.True(cache.TryGetDirectoryListing(acc1, "assets", "other/", out _));

        // Invalidating account wipes remaining entries for acc1
        cache.InvalidateAccount(acc1);
        Assert.False(cache.TryGetDirectoryListing(acc1, "assets", "other/", out _));
    }

    [Fact]
    public void SharedObjectCache_EnforcesPayloadMemoryBudgetViaLruEviction()
    {
        var cache = new SharedObjectCache(maxPayloadBytes: 1_048_576); // 1 MB budget
        var acc = Guid.NewGuid();

        // Store 4 objects of 400 KB each -> total 1.6 MB > 1 MB cap -> oldest evicted cleanly
        for (var i = 0; i < 4; i++)
        {
            var addr = new ObjectAddress(acc, "media", $"pic-{i}.jpg");
            cache.SetPayloadSlice(new ObjectPreviewSlice(addr, "image/jpeg", 400_000, new byte[400_000], false), $"e{i}");
        }

        Assert.True(cache.CurrentPayloadBytes <= 1_048_576);
        Assert.False(cache.TryGetPayloadSlice(new ObjectAddress(acc, "media", "pic-0.jpg"), "e0", 1024, out _));
        Assert.True(cache.TryGetPayloadSlice(new ObjectAddress(acc, "media", "pic-3.jpg"), "e3", 1024, out _));
    }

    [Fact]
    public async Task TransferQueueService_CachesUploadRulesAndSecurityConfigAcrossBatchUploads()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-batch-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile
            {
                DisplayName = "Batch S3",
                Alias = "batch",
                ProviderType = StorageProviderType.AwsS3,
                AuthMode = AccountAuthMode.AccessKey,
                Region = "us-east-1"
            };

            var pool = new SingleSessionTestPool(new NoOpUploadSession(profile));
            var countingSettings = new CountingSettingsRepository();
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });
            var logger = new ActivityLogger();
            var copier = new CrossAccountStreamCopier(throttler);

            await using var queue = new TransferQueueService(pool, copier, throttler, logger, null, countingSettings, null);
            queue.GlobalConcurrencyLimit = 1; // Sequential to make counting deterministic

            // Upload 3 files -> settings repository should be read ONLY ONCE (cached in RAM!)
            for (var i = 0; i < 3; i++)
            {
                var filePath = Path.Combine(tempDir, $"f{i}.txt");
                await File.WriteAllTextAsync(filePath, $"hello {i}");
                await EnqueueAndWaitAsync(queue, profile, filePath, $"batch/f{i}.txt");
            }

            Assert.Equal(1, countingSettings.HeaderLoadCount);
            Assert.Equal(1, countingSettings.SecurityLoadCount);

            // After InvalidateCachedConfigs(), the next upload reloads fresh config once
            queue.InvalidateCachedConfigs();
            var file4 = Path.Combine(tempDir, "f4.txt");
            await File.WriteAllTextAsync(file4, "hello 4");
            await EnqueueAndWaitAsync(queue, profile, file4, "batch/f4.txt");

            Assert.Equal(2, countingSettings.HeaderLoadCount);
            Assert.Equal(2, countingSettings.SecurityLoadCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    private static async Task EnqueueAndWaitAsync(TransferQueueService queue, AccountProfile profile, string localPath, string key)
    {
        var tcs = new TaskCompletionSource<TransferJobSnapshot>();
        Guid targetId = Guid.Empty;
        void Handler(object? _, TransferJobSnapshot snap)
        {
            if (snap.Id == targetId && snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                tcs.TrySetResult(snap);
            }
        }

        queue.JobUpdated += Handler;
        try
        {
            var job = queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceAccountName = "Local",
                SourceLocalPath = localPath,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "test-bucket",
                DestinationKey = key,
                TotalBytes = new FileInfo(localPath).Length
            });
            targetId = job.Id;

            var existing = queue.GetAllJobs().FirstOrDefault(j => j.Id == targetId);
            if (existing is { Status: TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled })
            {
                tcs.TrySetResult(existing);
            }

            var final = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferStatus.Completed, final.Status);
        }
        finally
        {
            queue.JobUpdated -= Handler;
        }
    }

    private sealed class CountingSettingsRepository : ISettingsRepository
    {
        public int HeaderLoadCount;
        public int SecurityLoadCount;

        public Task<TransferSettings> LoadTransferSettingsAsync(CancellationToken ct = default) => Task.FromResult(new TransferSettings());
        public Task SaveTransferSettingsAsync(TransferSettings settings, CancellationToken ct = default) => Task.CompletedTask;
        public Task<HeaderRulesConfig> LoadHeaderRulesAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref HeaderLoadCount);
            return Task.FromResult(new HeaderRulesConfig());
        }
        public Task SaveHeaderRulesAsync(HeaderRulesConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SecurityAndEncryptionConfig> LoadSecurityConfigAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref SecurityLoadCount);
            return Task.FromResult(new SecurityAndEncryptionConfig());
        }
        public Task SaveSecurityConfigAsync(SecurityAndEncryptionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ViewerAndSecuritySettings> LoadViewerSecuritySettingsAsync(CancellationToken ct = default) => Task.FromResult(new ViewerAndSecuritySettings());
        public Task SaveViewerSecuritySettingsAsync(ViewerAndSecuritySettings settings, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SingleSessionTestPool(IS3AccountSession session) : IMultiAccountConnectionPool
    {
        public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged { add { } remove { } }
        public Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default) => Task.FromResult(session);
        public Task DisconnectAsync(Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default) => Task.CompletedTask;
        public IS3AccountSession? GetSession(Guid accountId) => accountId == session.Profile.Id ? session : null;
        public AccountConnectionState GetState(Guid accountId) => accountId == session.Profile.Id ? AccountConnectionState.Connected : AccountConnectionState.Disconnected;
        public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() => [session];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpUploadSession(AccountProfile profile) : MockS3SessionBase(profile)
    {
        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectDetailedMetadata(address, "text/plain", 0, "etag", DateTimeOffset.UtcNow, "STANDARD", "None", null, null, null, null, null, new Dictionary<string, string>(), new Dictionary<string, string>()));
        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectPreviewSlice(address, "text/plain", 0, [], false));
        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream());
        public override Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default) =>
            Task.CompletedTask;
        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default) =>
            Task.CompletedTask;
        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
