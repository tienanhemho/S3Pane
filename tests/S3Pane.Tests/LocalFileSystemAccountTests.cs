using System.Collections.Concurrent;
using System.Text;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Local;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.Persistence;
using S3Pane.Infrastructure.S3;
using S3Pane.Infrastructure.Security;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class LocalFileSystemAccountTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _tempBucket;
    private readonly string _tempPrefix;

    public LocalFileSystemAccountTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"S3Pane_LocalPcTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        Assert.True(LocalFileSystemPathHelper.TryParseLocalPath(_tempRoot, out var b, out var k, out _));
        _tempBucket = b;
        _tempPrefix = S3PathHelper.NormalizePrefix(k);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void LocalFileSystemPathHelper_ParsesAndFormatsWindowsAndUnixPaths()
    {
        Assert.Equal("C:", LocalFileSystemPathHelper.NormalizeBucketRoot("c:\\"));
        Assert.Equal("D:", LocalFileSystemPathHelper.NormalizeBucketRoot("d:/"));
        Assert.Equal("/", LocalFileSystemPathHelper.NormalizeBucketRoot("/"));

        Assert.True(LocalFileSystemPathHelper.TryParseLocalPath(@"c:\Users\alice\Downloads\", out var winBucket, out var winKey, out var winFolder));
        Assert.Equal("C:", winBucket);
        Assert.Equal("Users/alice/Downloads/", winKey);
        Assert.True(winFolder);

        Assert.True(LocalFileSystemPathHelper.TryParseLocalPath("/home/alice/report.pdf", out var unixBucket, out var unixKey, out var unixFolder));
        Assert.Equal("/", unixBucket);
        Assert.Equal("home/alice/report.pdf", unixKey);
        Assert.False(unixFolder);

        Assert.Throws<UnauthorizedAccessException>(() =>
            LocalFileSystemPathHelper.ToLocalPath("C:", "Users/alice/../../Windows/System32"));

        var profile = LocalFileSystemPathHelper.CreateBuiltInProfile();
        Assert.True(profile.IsLocalFileSystem);
        Assert.Equal(LocalFileSystemPathHelper.LocalAccountId, profile.Id);
        Assert.Equal("PC", ProviderPresets.Get(StorageProviderType.LocalFileSystem).ShortBadge);
        Assert.DoesNotContain(ProviderPresets.All, p => p.ProviderType == StorageProviderType.LocalFileSystem);
    }

    [Fact]
    public async Task LocalFileSystemSession_FullCrudListingSliceRangeAndMetricsWork()
    {
        var profile = LocalFileSystemPathHelper.CreateBuiltInProfile();
        var logger = new ActivityLogger();
        await using var session = new LocalFileSystemSession(profile, logger);

        await session.TestConnectionAsync();
        Assert.Equal(AccountConnectionState.Connected, session.State);

        var drives = await session.ListBucketsAsync();
        Assert.NotEmpty(drives);

        // Create folder & upload files
        var subFolderKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "docs", isFolder: true);
        await session.CreateFolderAsync(_tempBucket, subFolderKey);

        var fileKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "hello.txt");
        var payload = Encoding.UTF8.GetBytes("Hello from S3Pane Local PC!");
        await using (var ms = new MemoryStream(payload))
        {
            await session.UploadStreamAsync(_tempBucket, fileKey, ms);
        }

        var nestedKey = S3PathHelper.CombinePrefixAndName(subFolderKey, "nested.bin");
        await using (var ms = new MemoryStream(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray()))
        {
            await session.UploadStreamAsync(_tempBucket, nestedKey, ms);
        }

        // ListObjects: folders first, then files; test pagination with maxKeys = 1
        var page1 = await session.ListObjectsAsync(_tempBucket, _tempPrefix, maxKeys: 1);
        Assert.Single(page1.Items);
        Assert.True(page1.Items[0].IsPrefix);
        Assert.Equal("docs/", page1.Items[0].Name);
        Assert.True(page1.IsTruncated);
        Assert.NotNull(page1.NextContinuationToken);

        var page2 = await session.ListObjectsAsync(_tempBucket, _tempPrefix, page1.NextContinuationToken, maxKeys: 10);
        Assert.Single(page2.Items);
        Assert.False(page2.Items[0].IsPrefix);
        Assert.Equal("hello.txt", page2.Items[0].Name);
        Assert.False(page2.IsTruncated);

        // Metadata + Preview slice + Range stream
        var addr = new ObjectAddress(profile.Id, _tempBucket, fileKey);
        var meta = await session.GetObjectMetadataAsync(addr);
        Assert.Equal(payload.Length, meta.ContentLength);
        Assert.Equal("text/plain", meta.ContentType);
        Assert.Equal("LOCAL", meta.StorageClass);

        var slice = await session.ReadObjectSliceAsync(addr, maxBytes: 5);
        Assert.True(slice.IsTruncated);
        Assert.Equal("Hello", Encoding.UTF8.GetString(slice.Bytes));

        await using (var range = await session.OpenReadRangeStreamAsync(addr, startByte: 6, endByteInclusive: 9))
        using (var reader = new StreamReader(range, Encoding.UTF8))
        {
            Assert.Equal("from", await reader.ReadToEndAsync());
        }

        // Recursive list & metrics
        var recursive = await session.ListAllObjectsRecursiveAsync(_tempBucket, _tempPrefix);
        Assert.Equal(2, recursive.Count);
        Assert.Contains(recursive, r => r.Name == "docs/nested.bin");

        var metrics = await session.CalculatePrefixMetricsAsync(_tempBucket, _tempPrefix);
        Assert.Equal(2, metrics.TotalObjects);
        Assert.Equal(payload.Length + 64, metrics.TotalSizeBytes);

        // Copy & Instant Move/Rename
        var copyKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "hello-copy.txt");
        await session.ServerSideCopyAsync(_tempBucket, fileKey, _tempBucket, copyKey);
        Assert.True(File.Exists(LocalFileSystemPathHelper.ToLocalPath(_tempBucket, copyKey)));

        var renamedKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "hello-renamed.txt");
        await session.MoveLocalAsync(_tempBucket, copyKey, _tempBucket, renamedKey, isFolder: false);
        Assert.False(File.Exists(LocalFileSystemPathHelper.ToLocalPath(_tempBucket, copyKey)));
        Assert.True(File.Exists(LocalFileSystemPathHelper.ToLocalPath(_tempBucket, renamedKey)));

        // Cloud-only APIs return clean NotSupportedException
        await Assert.ThrowsAsync<NotSupportedException>(() => session.GetObjectAclAsync(_tempBucket, fileKey));
        await Assert.ThrowsAsync<NotSupportedException>(() => session.ListObjectVersionsAsync(_tempBucket, fileKey));

        // Delete files and folder cleanly
        var deleted = await session.DeleteObjectsAsync(_tempBucket, [nestedKey, subFolderKey, renamedKey, fileKey]);
        Assert.True(deleted >= 3);
        Assert.False(Directory.Exists(LocalFileSystemPathHelper.ToLocalPath(_tempBucket, subFolderKey)));
        Assert.False(File.Exists(LocalFileSystemPathHelper.ToLocalPath(_tempBucket, fileKey)));
    }

    [Fact]
    public async Task MultiAccountConnectionPool_ConnectsLocalAccountWithoutVault()
    {
        var pool = new MultiAccountConnectionPool(new ThrowingVault(), new ActivityLogger());
        var localProfile = LocalFileSystemPathHelper.CreateBuiltInProfile();

        var session = await pool.ConnectAsync(localProfile);
        Assert.IsType<LocalFileSystemSession>(session);
        Assert.Equal(AccountConnectionState.Connected, pool.GetState(localProfile.Id));
        Assert.Same(session, pool.GetSession(localProfile.Id));

        await pool.DisposeAsync();
    }

    [Fact]
    public async Task TransferQueueService_HandlesLocalCopyMove_UploadMove_AndDownloadMove()
    {
        var logger = new ActivityLogger();
        var localProfile = LocalFileSystemPathHelper.CreateBuiltInProfile();
        var cloudProfile = new AccountProfile
        {
            Id = Guid.NewGuid(),
            DisplayName = "Cloud Mock",
            Alias = "cloud",
            ProviderType = StorageProviderType.MinIO
        };

        await using var localSession = new LocalFileSystemSession(localProfile, logger);
        await localSession.TestConnectionAsync();
        var cloudSession = new InMemoryCloudSession(cloudProfile);

        var pool = new FakeMultiAccountPool(localSession, cloudSession);
        var throttler = new BandwidthThrottler();
        throttler.UpdateSettings(new TransferSettings { VerifyIntegrity = false });
        var copier = new CrossAccountStreamCopier(throttler);

        await using var queue = new TransferQueueService(pool, copier, throttler, logger);

        // 1. Local -> Local Copy
        var srcFile = Path.Combine(_tempRoot, "source.txt");
        await File.WriteAllTextAsync(srcFile, "local-copy-content");
        var dstCopyFile = Path.Combine(_tempRoot, "copied.txt");

        var copyJob = queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.SameAccountCopy,
            SourceAccountId = localProfile.Id,
            SourceAccountName = localProfile.Alias,
            SourceBucket = _tempBucket,
            SourceKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "source.txt"),
            SourceLocalPath = srcFile,
            DestinationAccountId = localProfile.Id,
            DestinationAccountName = localProfile.Alias,
            DestinationBucket = _tempBucket,
            DestinationKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "copied.txt"),
            DestinationLocalPath = dstCopyFile,
            TotalBytes = new FileInfo(srcFile).Length
        });

        var doneCopy = await WaitForTerminalAsync(queue, copyJob.Id);
        Assert.Equal(TransferStatus.Completed, doneCopy.Status);
        Assert.True(File.Exists(srcFile));
        Assert.Equal("local-copy-content", await File.ReadAllTextAsync(dstCopyFile));

        // 2. Local -> Local Move (instant rename on same drive)
        var dstMovedFile = Path.Combine(_tempRoot, "moved.txt");
        var moveJob = queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.SameAccountMove,
            SourceAccountId = localProfile.Id,
            SourceAccountName = localProfile.Alias,
            SourceBucket = _tempBucket,
            SourceKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "copied.txt"),
            SourceLocalPath = dstCopyFile,
            DestinationAccountId = localProfile.Id,
            DestinationAccountName = localProfile.Alias,
            DestinationBucket = _tempBucket,
            DestinationKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "moved.txt"),
            DestinationLocalPath = dstMovedFile,
            TotalBytes = new FileInfo(dstCopyFile).Length,
            DeleteSourceOnSuccess = true
        });

        var doneMove = await WaitForTerminalAsync(queue, moveJob.Id);
        Assert.Equal(TransferStatus.Completed, doneMove.Status);
        Assert.False(File.Exists(dstCopyFile));
        Assert.Equal("local-copy-content", await File.ReadAllTextAsync(dstMovedFile));

        // 3. Local -> Cloud Upload with DeleteSourceOnSuccess = true (Shift+Move)
        var uploadMoveJob = queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.Upload,
            SourceAccountId = localProfile.Id,
            SourceAccountName = localProfile.Alias,
            SourceBucket = _tempBucket,
            SourceKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "moved.txt"),
            SourceLocalPath = dstMovedFile,
            DestinationAccountId = cloudProfile.Id,
            DestinationAccountName = cloudProfile.Alias,
            DestinationBucket = "test-bucket",
            DestinationKey = "uploaded/moved.txt",
            TotalBytes = new FileInfo(dstMovedFile).Length,
            DeleteSourceOnSuccess = true
        });

        var doneUploadMove = await WaitForTerminalAsync(queue, uploadMoveJob.Id);
        Assert.Equal(TransferStatus.Completed, doneUploadMove.Status);
        Assert.False(File.Exists(dstMovedFile));
        Assert.True(cloudSession.Objects.ContainsKey("test-bucket/uploaded/moved.txt"));

        // 4. Cloud -> Local Download with DeleteSourceOnSuccess = true (Shift+Move)
        var downloadedLocalPath = Path.Combine(_tempRoot, "downloaded-back.txt");
        var downloadMoveJob = queue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.Download,
            SourceAccountId = cloudProfile.Id,
            SourceAccountName = cloudProfile.Alias,
            SourceBucket = "test-bucket",
            SourceKey = "uploaded/moved.txt",
            DestinationAccountId = localProfile.Id,
            DestinationAccountName = localProfile.Alias,
            DestinationBucket = _tempBucket,
            DestinationKey = S3PathHelper.CombinePrefixAndName(_tempPrefix, "downloaded-back.txt"),
            DestinationLocalPath = downloadedLocalPath,
            TotalBytes = cloudSession.Objects["test-bucket/uploaded/moved.txt"].Length,
            DeleteSourceOnSuccess = true
        });

        var doneDownloadMove = await WaitForTerminalAsync(queue, downloadMoveJob.Id);
        Assert.Equal(TransferStatus.Completed, doneDownloadMove.Status);
        Assert.False(cloudSession.Objects.ContainsKey("test-bucket/uploaded/moved.txt"));
        Assert.Equal("local-copy-content", await File.ReadAllTextAsync(downloadedLocalPath));
    }

    [Fact]
    public async Task SqliteAccountRepository_PersistsLocalBookmarksWithoutForeignKeyError()
    {
        var dbPath = Path.Combine(_tempRoot, "local-bookmarks.db");
        var repo = new SqliteAccountRepository(dbPath);
        await repo.InitializeAsync();

        var localBookmark = new BookmarkItem(
            Guid.NewGuid(),
            LocalFileSystemPathHelper.LocalAccountId,
            _tempBucket,
            _tempPrefix,
            $"💻 {_tempRoot}",
            DateTimeOffset.UtcNow);

        await repo.SaveBookmarkAsync(localBookmark);

        var loaded = await repo.GetBookmarksAsync();
        Assert.Contains(loaded, b => b.Id == localBookmark.Id && b.AccountId == LocalFileSystemPathHelper.LocalAccountId);

        await repo.DeleteBookmarkAsync(localBookmark.Id);
        var afterDelete = await repo.GetBookmarksAsync();
        Assert.DoesNotContain(afterDelete, b => b.Id == localBookmark.Id);
    }

    [Fact]
    public void AccountExportService_NeverExportsLocalFileSystemAccount()
    {
        var vault = new CredentialVault(Path.Combine(_tempRoot, "vault.key"));
        var local = LocalFileSystemPathHelper.CreateBuiltInProfile();
        var cloud = new AccountProfile
        {
            DisplayName = "Prod R2",
            Alias = "prod-r2",
            ProviderType = StorageProviderType.CloudflareR2,
            AccessKeyId = "AKIA123",
            EncryptedSecretKey = vault.Protect("super-secret")
        };

        var exported = AccountExportService.ExportEncrypted([local, cloud], vault, "strong-pass-123");
        var imported = AccountExportService.ImportEncrypted(exported, vault, "strong-pass-123");

        Assert.Single(imported);
        Assert.Equal("prod-r2", imported[0].Alias);
        Assert.False(imported[0].IsLocalFileSystem);
    }

    private static async Task<TransferJobSnapshot> WaitForTerminalAsync(ITransferQueueService queue, Guid jobId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var snap = queue.GetAllJobs().FirstOrDefault(j => j.Id == jobId);
            if (snap is not null && snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                return snap;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Transfer job {jobId} did not complete within timeout.");
    }

    private sealed class ThrowingVault : ICredentialVault
    {
        public string Protect(string plaintext) => throw new InvalidOperationException("Vault should not be called for LocalFileSystem.");
        public string Unprotect(string protectedPayload) => throw new InvalidOperationException("Vault should not be called for LocalFileSystem.");
    }

    private sealed class FakeMultiAccountPool(params IS3AccountSession[] sessions) : IMultiAccountConnectionPool
    {
        private readonly Dictionary<Guid, IS3AccountSession> _map = sessions.ToDictionary(s => s.Profile.Id);
        public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged { add { } remove { } }
        public Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default) => Task.FromResult(_map[profile.Id]);
        public Task DisconnectAsync(Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default) => Task.CompletedTask;
        public IS3AccountSession? GetSession(Guid accountId) => _map.GetValueOrDefault(accountId);
        public AccountConnectionState GetState(Guid accountId) => _map.ContainsKey(accountId) ? AccountConnectionState.Connected : AccountConnectionState.Disconnected;
        public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() => _map.Values.ToArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InMemoryCloudSession(AccountProfile profile) : MockS3SessionBase(profile)
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var bytes = Objects[$"{address.BucketName}/{address.Key}"];
            return Task.FromResult(new ObjectDetailedMetadata(
                address, "application/octet-stream", bytes.Length, "etag-mem", DateTimeOffset.UtcNow,
                "STANDARD", "None", null, null, null, null, null,
                new Dictionary<string, string>(), new Dictionary<string, string>()));
        }

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var bytes = Objects[$"{address.BucketName}/{address.Key}"];
            var slice = bytes.Take(maxBytes).ToArray();
            return Task.FromResult(new ObjectPreviewSlice(address, "application/octet-stream", bytes.Length, slice, slice.Length < bytes.Length));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(Objects[$"{address.BucketName}/{address.Key}"], writable: false));

        public override Task<Stream> OpenReadRangeStreamAsync(ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default)
        {
            var bytes = Objects[$"{address.BucketName}/{address.Key}"];
            var len = (int)Math.Min(bytes.Length - startByte, endByteInclusive - startByte + 1);
            return Task.FromResult<Stream>(new MemoryStream(bytes, (int)startByte, Math.Max(0, len), writable: false));
        }

        public override async Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            Objects[$"{bucketName}/{key}"] = ms.ToArray();
            progress?.Report(ms.Length);
        }

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default)
        {
            Objects[$"{destinationBucket}/{destinationKey}"] = Objects[$"{sourceBucket}/{sourceKey}"].ToArray();
            return Task.CompletedTask;
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            var count = 0;
            foreach (var k in keys)
            {
                if (Objects.TryRemove($"{bucketName}/{k}", out _))
                {
                    count++;
                }
            }

            return Task.FromResult(count);
        }
    }
}
