using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using S3Desk.Infrastructure.Logging;
using S3Desk.Infrastructure.Persistence;
using S3Desk.TransferEngine;
using Xunit;

namespace S3Desk.Tests;

public sealed class PackageASecurityAndIntegrityTests
{
    [Theory]
    [InlineData("../../evil.bat")]
    [InlineData("..\\..\\Windows\\System32\\cmd.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("folder/CON.txt")]
    [InlineData("NUL")]
    [InlineData("sub/aux.log")]
    [InlineData("bad<name>.txt")]
    [InlineData("a/./b.txt")]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveSafeLocalSubPath_BlocksPathTraversalAndIllegalNames(string maliciousKey)
    {
        var root = Path.Combine(Path.GetTempPath(), $"s3desk-guard-{Guid.NewGuid():N}");
        Assert.Throws<UnauthorizedAccessException>(() =>
            FileSecurityGuard.ResolveSafeLocalSubPath(root, maliciousKey));
    }

    [Theory]
    [InlineData("report..v2.pdf", "report..v2.pdf")]
    [InlineData("2026/q4/finance_summary.xlsx", "2026/q4/finance_summary.xlsx")]
    [InlineData("photos/vacation (1)/img.png", "photos/vacation (1)/img.png")]
    public void ResolveSafeLocalSubPath_AllowsLegitimateNestedPathsInsideRoot(string relativeKey, string expectedSuffix)
    {
        var root = Path.Combine(Path.GetTempPath(), $"s3desk-guard-ok-{Guid.NewGuid():N}");
        var fullRoot = Path.GetFullPath(root);
        var resolved = FileSecurityGuard.ResolveSafeLocalSubPath(root, relativeKey);

        Assert.StartsWith(fullRoot + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(expectedSuffix.Replace('/', Path.DirectorySeparatorChar), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SyncEngine_BlocksPathTraversalKeyFromWritingOutsideLocalRoot()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"s3desk-sync-sec-{Guid.NewGuid():N}");
        var syncDir = Path.Combine(rootDir, "target");
        Directory.CreateDirectory(syncDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "EvilBucket", Alias = "evil" };
            var session = new RecordingMockS3Session(profile);
            session.PutRawObject("bkt", "../../escaped.txt", Encoding.UTF8.GetBytes("pwned"));

            var logger = new ActivityLogger();
            var pool = new SingleSessionPool(session);
            var throttler = new BandwidthThrottler();
            await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger);
            var sync = new SyncEngine(pool, queue, logger);

            var request = new SyncRequest
            {
                Source = new SyncEndpoint
                {
                    Kind = SyncEndpointKind.S3BucketPrefix,
                    AccountId = profile.Id,
                    AccountAlias = profile.Alias,
                    BucketName = "bkt",
                    Prefix = string.Empty
                },
                Destination = new SyncEndpoint
                {
                    Kind = SyncEndpointKind.LocalDirectory,
                    LocalPath = syncDir
                },
                Mode = SyncMode.OneWayCopy
            };

            var plan = await sync.AnalyzeAsync(request);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sync.ExecutePlanAsync(plan, plan.Actions));
            Assert.False(File.Exists(Path.Combine(rootDir, "escaped.txt")));
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true, ClientSideCompressionMode.GZip)]
    [InlineData(true, ClientSideCompressionMode.Brotli)]
    [InlineData(true, ClientSideCompressionMode.None)]
    [InlineData(false, ClientSideCompressionMode.GZip)]
    [InlineData(false, ClientSideCompressionMode.Brotli)]
    public async Task ClientSideCryptoEngine_BoundedPipeStreaming_RoundTripsMultiChunkPayload(
        bool encrypt,
        ClientSideCompressionMode compression)
    {
        // 512 KB (> 8 x 64 KB chunks) to exercise full bounded channel backpressure
        var original = new byte[512 * 1024];
        for (var i = 0; i < original.Length; i++)
        {
            original[i] = (byte)((i * 31 + (i / 1024)) % 251);
        }

        var key = ClientSideCryptoEngine.ParseAes256Key(ClientSideCryptoEngine.GenerateRandomAes256KeyBase64());
        using var src = new MemoryStream(original);
        using var transformed = new MemoryStream();

        var meta = await ClientSideCryptoEngine.TransformForUploadAsync(
            src, transformed, encrypt, encrypt ? key : null, compression, ClientCompressionStrength.Fastest);

        if (encrypt) Assert.Equal(ClientSideCryptoEngine.MetaCseVersion, meta[ClientSideCryptoEngine.MetaCseKey]);
        if (compression != ClientSideCompressionMode.None) Assert.True(meta.ContainsKey(ClientSideCryptoEngine.MetaCompKey));

        transformed.Position = 0;
        using var restored = new MemoryStream();
        await ClientSideCryptoEngine.RestoreAfterDownloadAsync(transformed, restored, meta, encrypt ? key : null);

        Assert.Equal(original, restored.ToArray());
    }

    [Fact]
    public async Task ClientSideCryptoEngine_BoundedPipeStreaming_DetectsTamperingWithoutDeadlock()
    {
        var original = Encoding.UTF8.GetBytes(new string('A', 200_000));
        var key = ClientSideCryptoEngine.ParseAes256Key(ClientSideCryptoEngine.GenerateRandomAes256KeyBase64());

        using var src = new MemoryStream(original);
        using var transformed = new MemoryStream();
        var meta = await ClientSideCryptoEngine.TransformForUploadAsync(
            src, transformed, encrypt: true, key, ClientSideCompressionMode.Brotli, ClientCompressionStrength.Fastest);

        var bytes = transformed.ToArray();
        bytes[bytes.Length / 2] ^= 0xFF; // Flip a ciphertext bit in the middle

        using var tampered = new MemoryStream(bytes);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            ClientSideCryptoEngine.RestoreAfterDownloadAsync(tampered, output, meta, key));
    }

    [Fact]
    public async Task TransferQueueService_ForwardsHttpHeadersAndSse_OnBothSinglePartAndMultipartUploads()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3desk-hdr-fwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "HdrS3", Alias = "hdr" };
            var session = new RecordingMockS3Session(profile);
            var logger = new ActivityLogger();
            var pool = new SingleSessionPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings
            {
                MultipartThresholdMb = 5,
                MultipartPartSizeMb = 5,
                VerifyIntegrity = false
            });

            var settingsRepo = new InMemorySettingsRepo(
                headers: new HeaderRulesConfig
                {
                    DefaultHeaders =
                    [
                        new DefaultHeaderRule { Pattern = "*.js", HeaderName = "Cache-Control", HeaderValue = "public, max-age=31536000, immutable", IsEnabled = true },
                        new DefaultHeaderRule { Pattern = "*.js", HeaderName = "Content-Disposition", HeaderValue = "inline", IsEnabled = true },
                        new DefaultHeaderRule { Pattern = "*.js", HeaderName = "Content-Encoding", HeaderValue = "br", IsEnabled = true }
                    ]
                },
                security: new SecurityAndEncryptionConfig
                {
                    DefaultSseMode = ServerSideEncryptionMode.SseS3
                });

            await using var queue = new TransferQueueService(
                pool, new CrossAccountStreamCopier(throttler), throttler, logger,
                settingsRepository: settingsRepo);

            // 1) Small file (< 1 MB) -> Single-part UploadStreamWithSecurityAsync
            var smallFile = Path.Combine(tempDir, "app.js");
            await File.WriteAllBytesAsync(smallFile, new byte[4096]);
            var smallDone = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = smallFile,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "cdn",
                DestinationKey = "assets/app.js",
                TotalBytes = 4096
            });
            var smallSnap = await smallDone;
            Assert.Equal(TransferStatus.Completed, smallSnap.Status);
            Assert.NotNull(session.LastSingleUploadSecurity);
            Assert.Equal("public, max-age=31536000, immutable", session.LastSingleUploadSecurity!.CacheControl);
            Assert.Equal("inline", session.LastSingleUploadSecurity.ContentDisposition);
            Assert.Equal("br", session.LastSingleUploadSecurity.ContentEncoding);
            Assert.Equal(ServerSideEncryptionMode.SseS3, session.LastSingleUploadSecurity.SseMode);

            // 2) Large file (> 5 MB) -> Multipart InitiateMultipartUploadAsync
            var bigFile = Path.Combine(tempDir, "bundle.js");
            var bigBytes = new byte[6 * 1024 * 1024];
            await File.WriteAllBytesAsync(bigFile, bigBytes);
            var bigDone = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = bigFile,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "cdn",
                DestinationKey = "assets/bundle.js",
                TotalBytes = bigBytes.Length
            });
            var bigSnap = await bigDone;
            Assert.Equal(TransferStatus.Completed, bigSnap.Status);
            Assert.NotNull(session.LastMultipartInitSecurity);
            Assert.Equal("public, max-age=31536000, immutable", session.LastMultipartInitSecurity!.CacheControl);
            Assert.Equal("inline", session.LastMultipartInitSecurity.ContentDisposition);
            Assert.Equal("br", session.LastMultipartInitSecurity.ContentEncoding);
            Assert.Equal(ServerSideEncryptionMode.SseS3, session.LastMultipartInitSecurity.SseMode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_EnforcesDynamicGlobalConcurrencyLimitLive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3desk-conc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "Conc", Alias = "conc", MaxConcurrentTransfers = 16 };
            var session = new RecordingMockS3Session(profile) { ArtificialUploadDelayMs = 150 };
            var logger = new ActivityLogger();
            var pool = new SingleSessionPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });

            await using var queue = new TransferQueueService(
                pool, new CrossAccountStreamCopier(throttler), throttler, logger);

            var file = Path.Combine(tempDir, "tiny.bin");
            await File.WriteAllBytesAsync(file, new byte[1024]);

            // Phase 1: Limit = 1 -> strictly sequential
            queue.GlobalConcurrencyLimit = 1;
            var batch1 = WaitForNCompletedAsync(queue, 3);
            for (var i = 0; i < 3; i++)
            {
                queue.Enqueue(new TransferJobRequest
                {
                    Direction = TransferDirection.Upload,
                    SourceLocalPath = file,
                    DestinationAccountId = profile.Id,
                    DestinationAccountName = profile.Alias,
                    DestinationBucket = "b",
                    DestinationKey = $"seq-{i}.bin",
                    TotalBytes = 1024
                });
            }

            await batch1;
            Assert.Equal(1, session.PeakConcurrentUploads);

            // Phase 2: Raise live limit to 4 -> parallel execution immediately unlocked
            session.ResetPeakConcurrency();
            queue.GlobalConcurrencyLimit = 4;
            var batch2 = WaitForNCompletedAsync(queue, 4);
            for (var i = 0; i < 4; i++)
            {
                queue.Enqueue(new TransferJobRequest
                {
                    Direction = TransferDirection.Upload,
                    SourceLocalPath = file,
                    DestinationAccountId = profile.Id,
                    DestinationAccountName = profile.Alias,
                    DestinationBucket = "b",
                    DestinationKey = $"par-{i}.bin",
                    TotalBytes = 1024
                });
            }

            await batch2;
            Assert.True(session.PeakConcurrentUploads >= 2, $"Expected parallel uploads >= 2 after raising GlobalConcurrencyLimit=4, got {session.PeakConcurrentUploads}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_CseTempFileUploadAndDownload_SupportsMultipartAndTransparentDecrypt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3desk-cse-mp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var profile = new AccountProfile { DisplayName = "CseS3", Alias = "cse" };
            var session = new RecordingMockS3Session(profile);
            var logger = new ActivityLogger();
            var pool = new SingleSessionPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings
            {
                MultipartThresholdMb = 5,
                MultipartPartSizeMb = 5,
                VerifyIntegrity = false
            });

            var vault = new PassThroughTestVault();
            var rawCseKey = ClientSideCryptoEngine.GenerateRandomAes256KeyBase64();
            var settingsRepo = new InMemorySettingsRepo(
                headers: new HeaderRulesConfig(),
                security: new SecurityAndEncryptionConfig
                {
                    EnableClientSideEncryption = true,
                    EncryptedClientSideKeyBase64 = vault.Protect(rawCseKey),
                    CompressionMode = ClientSideCompressionMode.GZip,
                    CompressionStrength = ClientCompressionStrength.Fastest
                });

            await using var queue = new TransferQueueService(
                pool, new CrossAccountStreamCopier(throttler), throttler, logger,
                settingsRepository: settingsRepo, vault: vault);

            // Incompressible random 6 MB payload so compressed+encrypted output > 5 MB -> forces Multipart Upload path!
            var original = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
            var srcFile = Path.Combine(tempDir, "secret.bin");
            var dstFile = Path.Combine(tempDir, "restored.bin");
            await File.WriteAllBytesAsync(srcFile, original);

            var upDone = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Upload,
                SourceLocalPath = srcFile,
                DestinationAccountId = profile.Id,
                DestinationAccountName = profile.Alias,
                DestinationBucket = "vault",
                DestinationKey = "secret.bin",
                TotalBytes = original.Length
            });

            var upSnap = await upDone;
            Assert.Equal(TransferStatus.Completed, upSnap.Status);
            Assert.True(session.MultipartUploadCompletions >= 1);
            Assert.Contains("CSE AES-256-GCM Multipart", upSnap.IntegrityStatus ?? string.Empty);

            // Now download back and verify transparent streaming decrypt + decompress
            var downDone = WaitForTerminalAsync(queue);
            queue.Enqueue(new TransferJobRequest
            {
                Direction = TransferDirection.Download,
                SourceAccountId = profile.Id,
                SourceAccountName = profile.Alias,
                SourceBucket = "vault",
                SourceKey = "secret.bin",
                DestinationLocalPath = dstFile,
                TotalBytes = upSnap.TotalBytes
            });

            var downSnap = await downDone;
            Assert.Equal(TransferStatus.Completed, downSnap.Status);
            Assert.Equal(original, await File.ReadAllBytesAsync(dstFile));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task TransferQueueService_ResumeDownload_RestartsFromZeroWhenRemoteETagChanged_AndWritesMotw()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3desk-etag-res-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbPath = Path.Combine(tempDir, "jobs.db");
            var transferRepo = new SqliteTransferAndSettingsRepository(dbPath);
            var profile = new AccountProfile { DisplayName = "EtagS3", Alias = "etag" };
            var session = new RecordingMockS3Session(profile);

            var newPayload = Encoding.UTF8.GetBytes("FRESH-REMOTE-OBJECT-CONTENT-V2-1234567890");
            session.PutRawObject("docs", "report.txt", newPayload);

            var localTarget = Path.Combine(tempDir, "report.txt");
            var partPath = localTarget + TransferQueueService.PartialDownloadExtension;
            // Stale partial bytes from V1 of the remote object!
            await File.WriteAllBytesAsync(partPath, Encoding.UTF8.GetBytes("STALE-V1-GARBAGE"));

            // Persist a Paused job carrying the old ETag
            var pausedJob = new TransferJobSnapshot
            {
                Id = Guid.NewGuid(),
                Request = new TransferJobRequest
                {
                    Direction = TransferDirection.Download,
                    SourceAccountId = profile.Id,
                    SourceAccountName = profile.Alias,
                    SourceBucket = "docs",
                    SourceKey = "report.txt",
                    DestinationLocalPath = localTarget,
                    TotalBytes = newPayload.Length
                },
                Status = TransferStatus.Paused,
                TotalBytes = newPayload.Length,
                BytesTransferred = 16,
                SourceETag = "old-stale-etag-v1",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            await transferRepo.SaveJobAsync(pausedJob);

            var logger = new ActivityLogger();
            var pool = new SingleSessionPool(session);
            var throttler = new BandwidthThrottler();
            throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = true });

            await using var queue = new TransferQueueService(
                pool, new CrossAccountStreamCopier(throttler), throttler, logger,
                repository: transferRepo, settingsRepository: transferRepo);

            await queue.RestorePersistedJobsAsync();
            var done = WaitForTerminalAsync(queue);
            queue.Resume(pausedJob.Id);
            var snap = await done;

            Assert.Equal(TransferStatus.Completed, snap.Status);
            // Must have detected ETag change and restarted range request from byte 0!
            Assert.Contains(0L, session.RequestedRangeStarts);
            Assert.Equal(newPayload, await File.ReadAllBytesAsync(localTarget));

            if (OperatingSystem.IsWindows())
            {
                var adsPath = $"{localTarget}:Zone.Identifier";
                Assert.True(File.Exists(adsPath), "Expected Windows NTFS Zone.Identifier Mark-of-the-Web ADS on downloaded file.");
                var adsText = await File.ReadAllTextAsync(adsPath);
                Assert.Contains("ZoneId=3", adsText);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteRepositories_EnsureUniqueAlias_PersistHiddenBucketsAndSourceETag_AndHandleConcurrentWrites()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3desk-db-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbPath = Path.Combine(tempDir, "s3desk.db");
            var accRepo = new SqliteAccountRepository(dbPath);
            var transferRepo = new SqliteTransferAndSettingsRepository(dbPath);
            var vault = new PassThroughTestVault();

            // 1) Alias deduplication + HiddenBuckets export/import/save round-trip
            var a1 = new AccountProfile
            {
                DisplayName = "Prod AWS",
                Alias = "prod",
                AccessKeyId = "AKIA123",
                EncryptedSecretKey = vault.Protect("secret-key"),
                HiddenBuckets = ["no-access-403", "archive-hidden"]
            };

            Assert.Equal("prod", await accRepo.EnsureUniqueAliasAsync("prod"));
            await accRepo.SaveAccountAsync(a1);
            Assert.Equal("prod", await accRepo.EnsureUniqueAliasAsync("prod", excludeAccountId: a1.Id));
            Assert.Equal("prod-2", await accRepo.EnsureUniqueAliasAsync("prod"));

            var reloaded = await accRepo.GetAccountByIdAsync(a1.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(2, reloaded!.HiddenBuckets.Count);
            Assert.Contains("no-access-403", reloaded.HiddenBuckets);

            // Export + Import preserves HiddenBuckets
            var backup = AccountExportService.ExportEncrypted([reloaded], vault, "Str0ngPass!");
            var imported = AccountExportService.ImportEncrypted(backup, vault, "Str0ngPass!");
            Assert.Single(imported);
            Assert.Equal(2, imported[0].HiddenBuckets.Count);
            Assert.Contains("archive-hidden", imported[0].HiddenBuckets);

            var uniqueAlias2 = await accRepo.EnsureUniqueAliasAsync(imported[0].Alias);
            Assert.Equal("prod-2", uniqueAlias2);
            await accRepo.SaveAccountAsync(imported[0] with { Alias = uniqueAlias2 });
            Assert.Equal("prod-3", await accRepo.EnsureUniqueAliasAsync("prod"));

            // 2) SourceETag persistence & 30 concurrent SQLite SaveJobAsync writes (zero "database is locked")
            var jobs = Enumerable.Range(0, 30).Select(i => new TransferJobSnapshot
            {
                Id = Guid.NewGuid(),
                Request = new TransferJobRequest
                {
                    Direction = TransferDirection.Download,
                    SourceBucket = "b",
                    SourceKey = $"k-{i}",
                    DestinationLocalPath = $"C:\\tmp\\k-{i}"
                },
                Status = TransferStatus.Paused,
                TotalBytes = 1000 + i,
                BytesTransferred = 500,
                SourceETag = $"etag-{i}",
                CreatedAtUtc = DateTimeOffset.UtcNow
            }).ToList();

            await Task.WhenAll(jobs.Select(j => transferRepo.SaveJobAsync(j)));
            var restored = await transferRepo.GetActiveOrPausedJobsAsync();
            Assert.Equal(30, restored.Count);
            Assert.All(restored, j => Assert.StartsWith("etag-", j.SourceETag));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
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

    private static Task WaitForNCompletedAsync(TransferQueueService queue, int count)
    {
        var remaining = count;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, TransferJobSnapshot snap)
        {
            if (snap.Status == TransferStatus.Completed && Interlocked.Decrement(ref remaining) == 0)
            {
                queue.JobUpdated -= Handler;
                tcs.TrySetResult();
            }
        }

        queue.JobUpdated += Handler;
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class PassThroughTestVault : ICredentialVault
    {
        public string Protect(string plaintext) => "ENC:" + plaintext;
        public string Unprotect(string protectedPayload) =>
            protectedPayload.StartsWith("ENC:", StringComparison.Ordinal) ? protectedPayload[4..] : protectedPayload;
    }

    private sealed class InMemorySettingsRepo(HeaderRulesConfig headers, SecurityAndEncryptionConfig security) : ISettingsRepository
    {
        public Task<TransferSettings> LoadTransferSettingsAsync(CancellationToken ct = default) => Task.FromResult(new TransferSettings());
        public Task SaveTransferSettingsAsync(TransferSettings settings, CancellationToken ct = default) => Task.CompletedTask;
        public Task<HeaderRulesConfig> LoadHeaderRulesAsync(CancellationToken ct = default) => Task.FromResult(headers);
        public Task SaveHeaderRulesAsync(HeaderRulesConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SecurityAndEncryptionConfig> LoadSecurityConfigAsync(CancellationToken ct = default) => Task.FromResult(security);
        public Task SaveSecurityConfigAsync(SecurityAndEncryptionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ViewerAndSecuritySettings> LoadViewerSecuritySettingsAsync(CancellationToken ct = default) => Task.FromResult(new ViewerAndSecuritySettings());
        public Task SaveViewerSecuritySettingsAsync(ViewerAndSecuritySettings settings, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SingleSessionPool(IS3AccountSession session) : IMultiAccountConnectionPool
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

    private sealed class RecordingMockS3Session(AccountProfile profile) : MockS3SessionBase(profile)
    {
        private sealed record StoredObj(byte[] Data, string ETag, Dictionary<string, string> UserMeta);
        private sealed class MpState(string bucket, string key, Dictionary<string, string> userMeta)
        {
            public string Bucket { get; } = bucket;
            public string Key { get; } = key;
            public Dictionary<string, string> UserMeta { get; } = userMeta;
            public ConcurrentDictionary<int, byte[]> Parts { get; } = new();
        }

        private readonly ConcurrentDictionary<(string Bucket, string Key), StoredObj> _objects = new();
        private readonly ConcurrentDictionary<string, MpState> _uploads = new();
        private int _inFlightUploads;
        private int _peakUploads;

        public int ArtificialUploadDelayMs { get; set; }
        public int PeakConcurrentUploads => Volatile.Read(ref _peakUploads);
        public int MultipartUploadCompletions { get; private set; }
        public UploadSecurityOptions? LastSingleUploadSecurity { get; private set; }
        public UploadSecurityOptions? LastMultipartInitSecurity { get; private set; }
        public ConcurrentBag<long> RequestedRangeStarts { get; } = [];

        public void ResetPeakConcurrency() => Volatile.Write(ref _peakUploads, 0);

        public void PutRawObject(string bucket, string key, byte[] data, Dictionary<string, string>? userMeta = null)
        {
            var md5 = ChecksumCalculator.ComputeHex(data, ChecksumMode.Md5);
            _objects[(bucket, key)] = new StoredObj(data, md5, userMeta ?? new(StringComparer.OrdinalIgnoreCase));
        }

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
                new Dictionary<string, string>(), obj.UserMeta));
        }

        public override Task<Stream> OpenReadRangeStreamAsync(
            ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default)
        {
            RequestedRangeStarts.Add(startByte);
            var obj = _objects[(address.BucketName, address.Key)];
            var len = (int)Math.Min(endByteInclusive - startByte + 1, obj.Data.Length - startByte);
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, (int)startByte, len, writable: false));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, writable: false));
        }

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _objects[(address.BucketName, address.Key)];
            var take = Math.Min(maxBytes, obj.Data.Length);
            return Task.FromResult(new ObjectPreviewSlice(address, "application/octet-stream", obj.Data.Length, obj.Data[..take], obj.Data.Length > take));
        }

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default)
        {
            _objects[(destinationBucket, destinationKey)] = _objects[(sourceBucket, sourceKey)];
            return Task.CompletedTask;
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            var removed = 0;
            foreach (var k in keys)
            {
                if (_objects.TryRemove((bucketName, k), out _)) removed++;
            }

            return Task.FromResult(removed);
        }

        public override async Task UploadStreamAsync(
            string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            var cur = Interlocked.Increment(ref _inFlightUploads);
            UpdatePeak(cur);
            try
            {
                if (ArtificialUploadDelayMs > 0) await Task.Delay(ArtificialUploadDelayMs, ct);
                using var ms = new MemoryStream();
                await content.CopyToAsync(ms, ct);
                PutRawObject(bucketName, key, ms.ToArray(),
                    userMetadata is null ? null : new Dictionary<string, string>(userMetadata, StringComparer.OrdinalIgnoreCase));
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightUploads);
            }
        }

        public override async Task UploadStreamWithSecurityAsync(
            string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null,
            IProgress<long>? progress = null, CancellationToken ct = default)
        {
            LastSingleUploadSecurity = securityOptions;
            await UploadStreamAsync(bucketName, key, content, contentLength, contentType, userMetadata, progress, ct);
        }

        public override Task<string> InitiateMultipartUploadAsync(
            string bucketName, string key, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null,
            CancellationToken ct = default)
        {
            LastMultipartInitSecurity = securityOptions;
            var id = "mp-" + Guid.NewGuid().ToString("N");
            _uploads[id] = new MpState(
                bucketName, key,
                userMetadata is null ? new(StringComparer.OrdinalIgnoreCase) : new(userMetadata, StringComparer.OrdinalIgnoreCase));
            return Task.FromResult(id);
        }

        public override async Task<UploadedPartInfo> UploadPartAsync(
            string bucketName, string key, string uploadId, int partNumber, Stream partStream, long partSize, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await partStream.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            _uploads[uploadId].Parts[partNumber] = bytes;
            var md5 = ChecksumCalculator.ComputeHex(bytes, ChecksumMode.Md5);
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

            var allBytes = final.ToArray();
            var etag = ChecksumCalculator.ComputeHex(allBytes, ChecksumMode.Md5);
            _objects[(bucketName, key)] = new StoredObj(allBytes, etag, mp.UserMeta);
            _uploads.TryRemove(uploadId, out _);
            MultipartUploadCompletions++;
            return Task.FromResult(etag);
        }

        private void UpdatePeak(int candidate)
        {
            int current;
            while (candidate > (current = Volatile.Read(ref _peakUploads)))
            {
                if (Interlocked.CompareExchange(ref _peakUploads, candidate, current) == current)
                {
                    break;
                }
            }
        }
    }
}
