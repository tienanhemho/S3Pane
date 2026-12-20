using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.Persistence;
using S3Pane.Infrastructure.S3;
using Xunit;

namespace S3Pane.Tests;

public sealed class PostReleaseFixesTests
{
    [Theory]
    [InlineData(StorageProviderType.CustomS3, "https://s3.example.com", "us-east-1", true, true, "https://s3.example.com/s3panetest1/docs/test.txt")]
    [InlineData(StorageProviderType.CustomS3, "https://hcm03.vstorage.vngcloud.vn", "hcm03", true, true, "https://hcm03.vstorage.vngcloud.vn/s3panetest1/docs/test.txt")]
    [InlineData(StorageProviderType.CloudflareR2, "https://1234567890abcdef.r2.cloudflarestorage.com", "auto", true, true, "https://1234567890abcdef.r2.cloudflarestorage.com/s3panetest1/docs/test.txt")]
    [InlineData(StorageProviderType.MinIO, "http://127.0.0.1:9000", "us-east-1", true, false, "http://127.0.0.1:9000/s3panetest1/docs/test.txt")]
    [InlineData(StorageProviderType.MinIO, "http://127.0.0.1:9000", "us-east-1", true, true, "http://127.0.0.1:9000/s3panetest1/docs/test.txt")]
    [InlineData(StorageProviderType.Wasabi, "https://s3.wasabisys.com", "us-east-1", false, true, "https://s3panetest1.s3.wasabisys.com/docs/test.txt")]
    public async Task GeneratePresignedUrl_S3CompatibleProviders_WorksWithoutDefaultAwsProfile(
        StorageProviderType providerType,
        string serviceUrl,
        string region,
        bool forcePathStyle,
        bool profileUseHttps,
        string expectedUrlPrefix)
    {
        var profile = new AccountProfile
        {
            DisplayName = $"Test {providerType}",
            Alias = "compat",
            ProviderType = providerType,
            AuthMode = AccountAuthMode.AccessKey,
            ServiceUrl = serviceUrl,
            Region = region,
            ForcePathStyle = forcePathStyle,
            UseHttps = profileUseHttps,
            AccessKeyId = "TESTACCESSKEY0000001"
        };
        var secrets = new AccountSecrets("TESTACCESSKEY0000001", "dummy-secret-access-key-for-unit-tests-only");

        await using var session = new AwsS3AccountSession(profile, secrets, new ActivityLogger());

        var getUrl = session.GeneratePresignedUrl("s3panetest1", "docs/test.txt", PresignedUrlMode.PresignedGet, TimeSpan.FromHours(1));
        var putUrl = session.GeneratePresignedUrl("s3panetest1", "docs/test.txt", PresignedUrlMode.PresignedPut, TimeSpan.FromMinutes(30));

        Assert.StartsWith(expectedUrlPrefix, getUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", getUrl, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Signature=", getUrl, StringComparison.Ordinal);
        Assert.Contains("TESTACCESSKEY0000001", getUrl, StringComparison.Ordinal);

        Assert.StartsWith(expectedUrlPrefix, putUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Amz-Signature=", putUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratePresignedUrl_AwsS3_WithSessionTokenAndCustomDomain_GeneratesValidUrls()
    {
        var profile = new AccountProfile
        {
            DisplayName = "AWS Prod",
            Alias = "aws",
            ProviderType = StorageProviderType.AwsS3,
            AuthMode = AccountAuthMode.AccessKey,
            Region = "ap-southeast-1",
            ForcePathStyle = false,
            UseHttps = true,
            AccessKeyId = "TESTTEMPACCESSKEY001"
        };
        var secrets = new AccountSecrets(
            "TESTTEMPACCESSKEY001",
            "dummy-secret-access-key-for-unit-tests-only",
            "dummy-sts-session-token-for-unit-tests");

        await using var session = new AwsS3AccountSession(profile, secrets, new ActivityLogger());

        var presigned = session.GeneratePresignedUrl("my-prod-bucket", "assets/logo.png", PresignedUrlMode.PresignedGet, TimeSpan.FromHours(2));
        Assert.StartsWith("https://my-prod-bucket.s3.ap-southeast-1.amazonaws.com/assets/logo.png", presigned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Amz-Security-Token=", presigned, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Signature=", presigned, StringComparison.Ordinal);

        // Passing customDomain in PresignedGet must NOT rewrite the signed AWS host (prevents SigV4 SignatureDoesNotMatch)
        var presignedWithCustomDomain = session.GeneratePresignedUrl(
            "my-prod-bucket",
            "assets/logo.png",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(2),
            customDomain: "https://cdn.example.com");
        Assert.StartsWith("https://my-prod-bucket.s3.ap-southeast-1.amazonaws.com/assets/logo.png?", presignedWithCustomDomain, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Amz-Signature=", presignedWithCustomDomain, StringComparison.Ordinal);

        // Custom domain rewrite applies strictly to PublicOrCustomDomain URLs
        var publicCustomDomainUrl = session.GeneratePresignedUrl(
            "my-prod-bucket",
            "assets/logo.png",
            PresignedUrlMode.PublicOrCustomDomain,
            TimeSpan.FromHours(2),
            customDomain: "https://cdn.example.com");
        Assert.Equal("https://cdn.example.com/assets/logo.png", publicCustomDomainUrl);
    }

    [Fact]
    public async Task GeneratePresignedUrl_ResponseDisposition_OverridesInlineAndAttachmentHeaders()
    {
        var profile = new AccountProfile
        {
            DisplayName = "Custom S3",
            Alias = "compat",
            ProviderType = StorageProviderType.CustomS3,
            AuthMode = AccountAuthMode.AccessKey,
            ServiceUrl = "https://s3.example.com",
            Region = "us-east-1",
            ForcePathStyle = true,
            UseHttps = true,
            AccessKeyId = "TESTACCESSKEY0000001"
        };
        var secrets = new AccountSecrets("TESTACCESSKEY0000001", "dummy-secret-access-key-for-unit-tests-only");
        await using var session = new AwsS3AccountSession(profile, secrets, new ActivityLogger());

        // Inline for image overrides both Content-Disposition and Content-Type so browser displays inline
        var inlineImageUrl = session.GeneratePresignedUrl(
            "media",
            "photos/banner.avif",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(1),
            responseDisposition: PresignedResponseDisposition.Inline);
        Assert.Contains("response-content-disposition=inline", inlineImageUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("response-content-type=image%2Favif", inlineImageUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Amz-Signature=", inlineImageUrl, StringComparison.Ordinal);

        // Inline for unknown binary extension sets inline disposition without overriding Content-Type to octet-stream
        var inlineUnknownUrl = session.GeneratePresignedUrl(
            "media",
            "blobs/data.custombin",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(1),
            responseDisposition: PresignedResponseDisposition.Inline);
        Assert.Contains("response-content-disposition=inline", inlineUnknownUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("response-content-type=", inlineUnknownUrl, StringComparison.OrdinalIgnoreCase);

        // Attachment forces download with filename
        var attachmentUrl = session.GeneratePresignedUrl(
            "media",
            "photos/banner.png",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(1),
            responseDisposition: PresignedResponseDisposition.Attachment);
        Assert.Contains("response-content-disposition=attachment", attachmentUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("banner.png", attachmentUrl, StringComparison.OrdinalIgnoreCase);

        // Default omits response header overrides
        var defaultUrl = session.GeneratePresignedUrl(
            "media",
            "photos/banner.png",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(1),
            responseDisposition: PresignedResponseDisposition.Default);
        Assert.DoesNotContain("response-content-disposition=", defaultUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("response-content-type=", defaultUrl, StringComparison.OrdinalIgnoreCase);

        // Presigned PUT never attaches GET response header overrides
        var putUrl = session.GeneratePresignedUrl(
            "media",
            "photos/banner.png",
            PresignedUrlMode.PresignedPut,
            TimeSpan.FromHours(1),
            responseDisposition: PresignedResponseDisposition.Inline);
        Assert.DoesNotContain("response-content-disposition=", putUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("response-content-type=", putUrl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqliteAccountRepository_HideAndUnhideBuckets_PersistsAndSurvivesAccountUpdate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-hidden-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "s3pane.db");

        try
        {
            var repo = new SqliteAccountRepository(dbPath);
            var account = new AccountProfile
            {
                DisplayName = "Restricted IAM Key",
                Alias = "restricted-iam",
                ProviderType = StorageProviderType.CustomS3,
                AuthMode = AccountAuthMode.AccessKey,
                ServiceUrl = "https://s3.example.com",
                Region = "us-east-1",
                AccessKeyId = "AKIA123456"
            };

            await repo.SaveAccountAsync(account);

            // Hide two buckets (and verify duplicate call is idempotent)
            await repo.HideBucketAsync(account.Id, "forbidden-bucket");
            await repo.HideBucketAsync(account.Id, "forbidden-bucket");
            await repo.HideBucketAsync(account.Id, "admin-logs");

            // Re-read using a fresh repository instance
            var repo2 = new SqliteAccountRepository(dbPath);
            var loadedById = await repo2.GetAccountByIdAsync(account.Id);
            Assert.NotNull(loadedById);
            Assert.Equal(["admin-logs", "forbidden-bucket"], loadedById!.HiddenBuckets);

            var loadedByAlias = await repo2.GetAccountByAliasAsync("restricted-iam");
            Assert.NotNull(loadedByAlias);
            Assert.Equal(["admin-logs", "forbidden-bucket"], loadedByAlias!.HiddenBuckets);

            var all = await repo2.GetAllAccountsAsync();
            Assert.Single(all);
            Assert.Equal(["admin-logs", "forbidden-bucket"], all[0].HiddenBuckets);

            // Updating account metadata must preserve hidden_buckets rows
            await repo2.SaveAccountAsync(loadedById with { DisplayName = "Restricted IAM Key Updated" });
            var afterUpdate = await repo2.GetAccountByIdAsync(account.Id);
            Assert.NotNull(afterUpdate);
            Assert.Equal("Restricted IAM Key Updated", afterUpdate!.DisplayName);
            Assert.Equal(["admin-logs", "forbidden-bucket"], afterUpdate.HiddenBuckets);

            // Unhide is case-insensitive and removes only the targeted bucket
            await repo2.UnhideBucketAsync(account.Id, "FORBIDDEN-BUCKET");
            var afterUnhide = await repo2.GetAccountByIdAsync(account.Id);
            Assert.NotNull(afterUnhide);
            Assert.Equal(["admin-logs"], afterUnhide!.HiddenBuckets);

            // Deleting account cascades cleanly
            await repo2.DeleteAccountAsync(account.Id);
            Assert.Null(await repo2.GetAccountByIdAsync(account.Id));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore SQLite file lock on teardown */ }
            }
        }
    }

    [Theory]
    [InlineData("", "file.txt", true)]
    [InlineData("", "nested/dir/file.txt", true)]
    [InlineData("", null, true)]
    [InlineData("photos/", "photos/cat.jpg", true)]
    [InlineData("photos/", "photos/2026/cat.jpg", true)]
    [InlineData("photos", "photos/cat.jpg", true)]
    [InlineData("photos/", "photos\\cat.jpg", true)]
    [InlineData("photos/", "photos2/cat.jpg", false)]
    [InlineData("photos/", "documents/cat.jpg", false)]
    [InlineData("photos/", "", false)]
    [InlineData("photos/", null, false)]
    public void S3PathHelper_IsKeyUnderPrefix_MatchesAutoRefreshTargetsAccurately(
        string prefix,
        string? key,
        bool expectedMatch)
    {
        Assert.Equal(expectedMatch, S3PathHelper.IsKeyUnderPrefix(prefix, key));
    }
}
