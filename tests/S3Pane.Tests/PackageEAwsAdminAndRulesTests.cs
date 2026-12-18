using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Aws;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.S3;
using Xunit;

namespace S3Pane.Tests;

public sealed class PackageEAwsAdminAndRulesTests
{
    [Fact]
    public void CloudFrontPathHelper_NormalizeIsIdempotent_AndSplitsOverLimitBatches()
    {
        var once = CloudFrontPathHelper.NormalizeInvalidationPaths(["assets/hello world/pic (1).png", "docs/my folder/*"]);
        var twice = CloudFrontPathHelper.NormalizeInvalidationPaths(once);
        var thrice = CloudFrontPathHelper.NormalizeInvalidationPaths(twice);

        Assert.Equal("/assets/hello%20world/pic%20%281%29.png", once[0]);
        Assert.Equal("/docs/my%20folder/*", once[1]);
        // Must NEVER double- or triple-encode %20 into %2520 / %252520!
        Assert.Equal(once, twice);
        Assert.Equal(once, thrice);

        // Batch splitting: 20 wildcards must split into 2 batches (15 + 5)
        var wildcards = Enumerable.Range(1, 20).Select(i => $"/dir{i}/*").ToList();
        var wildcardBatches = CloudFrontPathHelper.SplitInvalidationBatches(wildcards);
        Assert.Equal(2, wildcardBatches.Count);
        Assert.Equal(15, wildcardBatches[0].Count);
        Assert.Equal(5, wildcardBatches[1].Count);

        // Batch splitting: 3,005 literal paths must split into 2 batches (3,000 + 5)
        var literals = Enumerable.Range(1, 3005).Select(i => $"/file-{i}.txt").ToList();
        var literalBatches = CloudFrontPathHelper.SplitInvalidationBatches(literals);
        Assert.Equal(2, literalBatches.Count);
        Assert.Equal(3000, literalBatches[0].Count);
        Assert.Equal(5, literalBatches[1].Count);
    }

    [Fact]
    public void AwsCredentialFactory_BlocksNonAwsAndAnonymous_AndNormalizesProxyUrisSafely()
    {
        var r2 = new AccountProfile { DisplayName = "R2", Alias = "r2", ProviderType = StorageProviderType.CloudflareR2, AuthMode = AccountAuthMode.AccessKey };
        var anonAws = new AccountProfile { DisplayName = "Anon", Alias = "anon", ProviderType = StorageProviderType.AwsS3, AuthMode = AccountAuthMode.Anonymous };
        var validAws = new AccountProfile { DisplayName = "AWS", Alias = "aws", ProviderType = StorageProviderType.AwsS3, AuthMode = AccountAuthMode.AccessKey };

        Assert.Throws<InvalidOperationException>(() => AwsCredentialFactory.EnsureAwsNativeAccount(r2, "CloudFront"));
        Assert.Throws<InvalidOperationException>(() => AwsCredentialFactory.EnsureAwsNativeAccount(anonAws, "IAM"));
        AwsCredentialFactory.EnsureAwsNativeAccount(validAws, "CloudFront");

        // Proxy normalization: accidental scheme prefix & IPv6 bracketing & whitespace rejection
        Assert.True(AwsCredentialFactory.TryBuildProxyUri(ProxyProtocol.Http, "http://proxy.corp.local", 8080, out var httpUri, out _));
        Assert.Equal("http://proxy.corp.local:8080/", httpUri!.ToString());

        Assert.True(AwsCredentialFactory.TryBuildProxyUri(ProxyProtocol.Socks5, "::1", 1080, out var ipv6Uri, out _));
        Assert.Equal("socks5://[::1]:1080/", ipv6Uri!.ToString());

        Assert.False(AwsCredentialFactory.TryBuildProxyUri(ProxyProtocol.Http, "bad host with spaces", 8080, out _, out var err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void AwsS3WebsiteEndpoint_UsesHyphenForLegacyAndDotForModernRegions()
    {
        Assert.Equal("http://my-site.s3-website-us-east-1.amazonaws.com", AwsS3AccountSession.BuildAwsWebsiteEndpoint("my-site", "us-east-1"));
        Assert.Equal("http://my-site.s3-website-ap-southeast-1.amazonaws.com", AwsS3AccountSession.BuildAwsWebsiteEndpoint("my-site", "ap-southeast-1"));
        Assert.Equal("http://my-site.s3-website.eu-central-1.amazonaws.com", AwsS3AccountSession.BuildAwsWebsiteEndpoint("my-site", "eu-central-1"));
        Assert.Equal("http://my-site.s3-website.us-east-2.amazonaws.com", AwsS3AccountSession.BuildAwsWebsiteEndpoint("my-site", "us-east-2"));
        Assert.Equal("http://my-site.s3-website.ap-southeast-3.amazonaws.com", AwsS3AccountSession.BuildAwsWebsiteEndpoint("my-site", "ap-southeast-3"));
    }

    [Fact]
    public async Task PresignedUrl_PreservesSigV4Host_SanitizesAttachmentDisposition_AndSupportsVirtualHostedPublicUrl()
    {
        var disposition = AwsS3AccountSession.BuildSafeAttachmentDisposition("reports/báo cáo \"Q1\";\r\nX-Injected: yes.pdf");
        Assert.DoesNotContain("\r", disposition);
        Assert.DoesNotContain("\n", disposition);
        Assert.Contains("filename*=UTF-8''", disposition, StringComparison.Ordinal);

        var awsProfile = new AccountProfile
        {
            DisplayName = "AWS Prod",
            Alias = "aws-prod",
            ProviderType = StorageProviderType.AwsS3,
            Region = "us-east-1",
            UseHttps = true
        };
        await using var awsSession = new AwsS3AccountSession(
            awsProfile,
            new AccountSecrets("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"),
            new ActivityLogger());

        // Passing a customDomain in PresignedGet MUST NOT rewrite the signed AWS host!
        var signedUrl = awsSession.GeneratePresignedUrl(
            "my-bucket",
            "photos/cat.png",
            PresignedUrlMode.PresignedGet,
            TimeSpan.FromHours(1),
            customDomain: "https://cdn.example.com",
            useHttps: true,
            responseDisposition: PresignedResponseDisposition.Inline);
        var signedUri = new Uri(signedUrl);
        Assert.Contains("amazonaws.com", signedUri.Host, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdn.example.com", signedUri.Host, StringComparison.OrdinalIgnoreCase);

        // PublicOrCustomDomain with virtual-hosted S3-compatible provider (ForcePathStyle = false)
        var wasabiProfile = new AccountProfile
        {
            DisplayName = "Wasabi",
            Alias = "wasabi",
            ProviderType = StorageProviderType.Wasabi,
            Region = "us-east-1",
            ServiceUrl = "https://s3.wasabisys.com",
            ForcePathStyle = false,
            UseHttps = true
        };
        await using var wasabiSession = new AwsS3AccountSession(
            wasabiProfile,
            new AccountSecrets("AKIAEXAMPLE", "SECRETEXAMPLE"),
            new ActivityLogger());

        var publicVirtualHosted = wasabiSession.GeneratePresignedUrl(
            "media-bucket",
            "img/hero.webp",
            PresignedUrlMode.PublicOrCustomDomain,
            TimeSpan.FromHours(1),
            useHttps: true);
        Assert.Equal("https://media-bucket.s3.wasabisys.com/img/hero.webp", publicVirtualHosted);
    }

    [Fact]
    public async Task SseC_RefusesPlaintextHttpEndpointBeforeSendingCustomerKey()
    {
        var httpProfile = new AccountProfile
        {
            DisplayName = "Local HTTP MinIO",
            Alias = "minio-http",
            ProviderType = StorageProviderType.MinIO,
            ServiceUrl = "http://127.0.0.1:9000",
            UseHttps = false,
            ForcePathStyle = true
        };
        await using var session = new AwsS3AccountSession(
            httpProfile,
            new AccountSecrets("minioadmin", "minioadmin"),
            new ActivityLogger());

        var validKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var ms = new MemoryStream([1, 2, 3, 4]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.UploadStreamWithSecurityAsync(
                "test-bucket",
                "secret.bin",
                ms,
                contentLength: 4,
                securityOptions: new UploadSecurityOptions
                {
                    SseMode = ServerSideEncryptionMode.SseC,
                    SseCustomerKeyBase64 = validKey
                }));
    }

    [Fact]
    public void HeaderRulesEngine_AppliesCustomMimeWhenRequestContentTypeIsNull()
    {
        var rules = new HeaderRulesConfig
        {
            CustomMimeTypes = [new CustomMimeMapping(".myext", "application/x-custom-s3pane")]
        };

        var resolved = HeaderRulesEngine.ResolveForUpload(rules, "assets", "folder/data.myext");
        Assert.Equal("application/x-custom-s3pane", resolved.ContentType);
    }

    [Fact]
    public void AwsS3AccountSession_DetectsGarageSignedRangeRejection_AndNotImplementedErrors()
    {
        var garageRangeErr = new AmazonS3Exception("Bad request: signed header `range` is not present")
        {
            StatusCode = HttpStatusCode.BadRequest
        };
        Assert.True(AwsS3AccountSession.IsRangeRequestRejectedError(garageRangeErr));

        var invalidRangeErr = new AmazonS3Exception("Invalid range")
        {
            StatusCode = HttpStatusCode.BadRequest,
            ErrorCode = "InvalidRange"
        };
        Assert.True(AwsS3AccountSession.IsRangeRequestRejectedError(invalidRangeErr));

        var accessDeniedErr = new AmazonS3Exception("Access denied")
        {
            StatusCode = HttpStatusCode.Forbidden,
            ErrorCode = "AccessDenied"
        };
        Assert.False(AwsS3AccountSession.IsRangeRequestRejectedError(accessDeniedErr));
        Assert.False(AwsS3AccountSession.IsNotImplementedError(accessDeniedErr));

        var garageAcl501 = new AmazonS3Exception("Unimplemented action: GetObjectAcl")
        {
            StatusCode = HttpStatusCode.NotImplemented,
            ErrorCode = "NotImplemented"
        };
        Assert.True(AwsS3AccountSession.IsNotImplementedError(garageAcl501));
    }
}
