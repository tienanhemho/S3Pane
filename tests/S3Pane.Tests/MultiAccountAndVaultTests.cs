using System.Collections.Concurrent;
using System.Security.Cryptography;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Persistence;
using S3Pane.Infrastructure.Security;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class MultiAccountAndVaultTests
{
    [Fact]
    public void CredentialVault_ProtectsAndUnprotects_WithoutStoringPlaintext()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "s3pane-test-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new CredentialVault(tempDir, preferDpapi: false);
            const string secret = "dummy-secret-access-key-for-vault-unit-test";

            var encrypted = vault.Protect(secret);

            Assert.NotEqual(secret, encrypted);
            Assert.DoesNotContain(secret, encrypted, StringComparison.Ordinal);
            Assert.StartsWith("aesgcm:", encrypted, StringComparison.Ordinal);

            var decrypted = vault.Unprotect(encrypted);
            Assert.Equal(secret, decrypted);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CredentialVault_OnWindows_SupportsDpapiRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "s3pane-test-dpapi-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new CredentialVault(tempDir, preferDpapi: true);
            const string secret = "SuperSecretCloudflareR2Key!@#123";

            var encrypted = vault.Protect(secret);

            Assert.StartsWith("dpapi:", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, encrypted, StringComparison.Ordinal);
            Assert.Equal(secret, vault.Unprotect(encrypted));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SqliteAccountRepository_PersistsMultipleAccountsAndExternalBuckets()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "s3pane-test-db-" + Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(tempDir, "s3pane.db");
        try
        {
            var repo = new SqliteAccountRepository(dbPath);
            var vault = new CredentialVault(tempDir, preferDpapi: false);

            var awsAccount = new AccountProfile
            {
                DisplayName = "AWS Production",
                Alias = "aws-prod",
                ProviderType = StorageProviderType.AwsS3,
                Region = "ap-southeast-1",
                AccessKeyId = "AKIAEXAMPLE1",
                EncryptedSecretKey = vault.Protect("aws-secret-1"),
                AccentColorHex = "#FF9900"
            };

            var r2Account = new AccountProfile
            {
                DisplayName = "Cloudflare R2 CDN",
                Alias = "cf-r2",
                ProviderType = StorageProviderType.CloudflareR2,
                ServiceUrl = "https://abc123.r2.cloudflarestorage.com",
                Region = "auto",
                ForcePathStyle = true,
                AccessKeyId = "R2KEYEXAMPLE",
                EncryptedSecretKey = vault.Protect("r2-secret-2"),
                AccentColorHex = "#F38020"
            };

            await repo.SaveAccountAsync(awsAccount);
            await repo.SaveAccountAsync(r2Account);

            await repo.AddExternalBucketAsync(new ExternalBucketEntry
            {
                AccountId = awsAccount.Id,
                BucketName = "partner-shared-bucket",
                Prefix = "incoming/",
                DisplayLabel = "Partner Shared",
                IsRequesterPays = true
            });

            var all = await repo.GetAllAccountsAsync();
            Assert.Equal(2, all.Count);

            var loadedAws = await repo.GetAccountByAliasAsync("aws-prod");
            Assert.NotNull(loadedAws);
            Assert.Equal("AWS Production", loadedAws.DisplayName);
            Assert.Single(loadedAws.ExternalBuckets);
            Assert.Equal("partner-shared-bucket", loadedAws.ExternalBuckets[0].BucketName);
            Assert.True(loadedAws.ExternalBuckets[0].IsRequesterPays);
            Assert.Equal("aws-secret-1", vault.Unprotect(loadedAws.EncryptedSecretKey));

            var loadedR2 = await repo.GetAccountByAliasAsync("cf-r2");
            Assert.NotNull(loadedR2);
            Assert.Equal(StorageProviderType.CloudflareR2, loadedR2.ProviderType);
            Assert.True(loadedR2.ForcePathStyle);
            Assert.Equal("r2-secret-2", vault.Unprotect(loadedR2.EncryptedSecretKey));
        }
        finally
        {
            // Release SQLite shared pool handles before cleanup
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CrossAccountStreamCopier_StreamsLargePayloadDirectlyInMemory_WithIdenticalSha256()
    {
        // 5 MB pseudo-random payload streamed between two separate account sessions without touching disk
        var payload = new byte[5 * 1024 * 1024 + 1337];
        RandomNumberGenerator.Fill(payload);
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload));

        var sourceProfile = new AccountProfile
        {
            DisplayName = "Account A (AWS)",
            Alias = "acct-a",
            ProviderType = StorageProviderType.AwsS3
        };
        var destProfile = new AccountProfile
        {
            DisplayName = "Account B (R2)",
            Alias = "acct-b",
            ProviderType = StorageProviderType.CloudflareR2
        };

        await using var sourceSession = new InMemoryS3Session(sourceProfile);
        await using var destSession = new InMemoryS3Session(destProfile);

        sourceSession.SeedObject(
            "prod-bucket",
            "exports/archive.bin",
            payload,
            "application/octet-stream",
            new Dictionary<string, string> { ["origin"] = "account-a" });

        var copier = new CrossAccountStreamCopier();
        long lastReportedBytes = 0;
        var progress = new SyncProgress<long>(b => lastReportedBytes = b);

        var srcAddr = new ObjectAddress(sourceProfile.Id, "prod-bucket", "exports/archive.bin");
        var dstAddr = new ObjectAddress(destProfile.Id, "r2-backup", "mirror/archive.bin");

        await copier.CopyDirectAsync(sourceSession, srcAddr, destSession, dstAddr, progress);

        var (copiedBytes, contentType, userMeta) = destSession.GetStoredObject("r2-backup", "mirror/archive.bin");
        var actualHash = Convert.ToHexString(SHA256.HashData(copiedBytes));

        Assert.Equal(payload.Length, copiedBytes.Length);
        Assert.Equal(expectedHash, actualHash);
        Assert.Equal("application/octet-stream", contentType);
        Assert.Equal("account-a", userMeta["origin"]);
        Assert.Equal(payload.Length, lastReportedBytes);
    }

    [Theory]
    [InlineData("my-valid-bucket-01", true)]
    [InlineData("ab", false)]
    [InlineData("MyUpperCaseBucket", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("bad..dots", false)]
    [InlineData("-leading-dash", false)]
    public void ValidateBucketName_FollowsS3Rules(string name, bool expectedValid)
    {
        var (isValid, _) = S3PathHelper.ValidateBucketName(name);
        Assert.Equal(expectedValid, isValid);
    }

    [Fact]
    public void S3PathHelper_NormalizesAndComputesParentPrefixes()
    {
        Assert.Equal("logs/2026/", S3PathHelper.NormalizePrefix(@"\logs\2026"));
        Assert.Equal("logs/", S3PathHelper.GetParentPrefix("logs/2026/"));
        Assert.Equal(string.Empty, S3PathHelper.GetParentPrefix("logs/"));
        Assert.Equal("file.json", S3PathHelper.GetDisplayName("logs/2026/file.json", "logs/2026/"));
        Assert.Equal("1.5 MB", S3PathHelper.FormatByteSize(1572864));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class InMemoryS3Session(AccountProfile profile) : MockS3SessionBase(profile)
    {
        private readonly ConcurrentDictionary<(string Bucket, string Key), StoredObject> _store = new();

        public void SeedObject(
            string bucket,
            string key,
            byte[] data,
            string contentType,
            IReadOnlyDictionary<string, string>? metadata = null)
        {
            _store[(bucket, key)] = new StoredObject(
                data,
                contentType,
                metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(metadata));
        }

        public (byte[] Data, string ContentType, IReadOnlyDictionary<string, string> Metadata) GetStoredObject(string bucket, string key)
        {
            var entry = _store[(bucket, key)];
            return (entry.Data, entry.ContentType, entry.Metadata);
        }

        public override Task<IReadOnlyList<BucketItem>> ListBucketsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BucketItem>>(
                _store.Keys.Select(k => k.Bucket).Distinct().Select(b => new BucketItem(Profile.Id, b, DateTimeOffset.UtcNow)).ToList());

        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _store[(address.BucketName, address.Key)];
            return Task.FromResult(new ObjectDetailedMetadata(
                address,
                obj.ContentType,
                obj.Data.Length,
                "etag-mock",
                DateTimeOffset.UtcNow,
                "STANDARD",
                "None",
                null,
                null,
                null,
                null,
                null,
                new Dictionary<string, string> { ["Content-Type"] = obj.ContentType },
                obj.Metadata));
        }

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _store[(address.BucketName, address.Key)];
            var len = Math.Min(obj.Data.Length, maxBytes);
            return Task.FromResult(new ObjectPreviewSlice(address, obj.ContentType, obj.Data.Length, obj.Data[..len], obj.Data.Length > len));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _store[(address.BucketName, address.Key)];
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, writable: false));
        }

        public override Task<Stream> OpenReadRangeStreamAsync(ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default)
        {
            var obj = _store[(address.BucketName, address.Key)];
            var len = (int)Math.Min(endByteInclusive - startByte + 1, obj.Data.Length - startByte);
            return Task.FromResult<Stream>(new MemoryStream(obj.Data, (int)startByte, len, writable: false));
        }

        public override async Task UploadStreamAsync(
            string bucketName,
            string key,
            Stream content,
            long? contentLength = null,
            string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null,
            IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                total += read;
                progress?.Report(total);
            }

            _store[(bucketName, key)] = new StoredObject(
                ms.ToArray(),
                contentType ?? "application/octet-stream",
                userMetadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(userMetadata));
        }

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default)
        {
            _store[(destinationBucket, destinationKey)] = _store[(sourceBucket, sourceKey)];
            return Task.CompletedTask;
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            var count = 0;
            foreach (var key in keys)
            {
                if (_store.TryRemove((bucketName, key), out _))
                {
                    count++;
                }
            }

            return Task.FromResult(count);
        }

        private sealed record StoredObject(byte[] Data, string ContentType, Dictionary<string, string> Metadata);
    }
}
