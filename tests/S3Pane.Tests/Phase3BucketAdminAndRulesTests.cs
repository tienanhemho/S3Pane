using System.Text.Json;
using Microsoft.Data.Sqlite;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Persistence;
using Xunit;

namespace S3Pane.Tests;

public sealed class Phase3BucketAdminAndRulesTests
{
    [Fact]
    public void HeaderRulesEngine_ResolvesCustomMimeAndBucketScopedHeaders()
    {
        var config = new HeaderRulesConfig
        {
            CustomMimeTypes =
            [
                new CustomMimeMapping(".avif", "image/avif"),
                new CustomMimeMapping("duckdb", "application/x-duckdb")
            ],
            DefaultHeaders =
            [
                new DefaultHeaderRule { Pattern = "*.avif;*.webp", BucketFilter = "cdn-*", HeaderName = "Cache-Control", HeaderValue = "public, max-age=31536000, immutable", IsEnabled = true },
                new DefaultHeaderRule { Pattern = "*.avif", BucketFilter = "", HeaderName = "x-amz-meta-pipeline", HeaderValue = "s3pane-v3", IsEnabled = true },
                new DefaultHeaderRule { Pattern = "*.avif", BucketFilter = "private-*", HeaderName = "Cache-Control", HeaderValue = "private, no-store", IsEnabled = true },
                new DefaultHeaderRule { Pattern = "*", HeaderName = "x-amz-meta-disabled", HeaderValue = "nope", IsEnabled = false }
            ]
        };

        var cdnResolved = HeaderRulesEngine.ResolveForUpload(config, "cdn-assets", "photos/hero.avif");
        Assert.Equal("image/avif", cdnResolved.ContentType);
        Assert.Equal("public, max-age=31536000, immutable", cdnResolved.CacheControl);
        Assert.Equal("s3pane-v3", cdnResolved.UserMetadata["pipeline"]);
        Assert.False(cdnResolved.UserMetadata.ContainsKey("disabled"));

        var privateResolved = HeaderRulesEngine.ResolveForUpload(config, "private-docs", "photos/hero.avif");
        Assert.Equal("private, no-store", privateResolved.CacheControl);
    }

    [Fact]
    public void WebUrlFormatter_FormatsAllSupportedOutputsAndCustomDomains()
    {
        const string key = "releases/v1.0/my file.zip";
        var customUrl = WebUrlFormatter.BuildCustomDomainUrl("cdn.example.com", key, useHttps: true);
        Assert.Equal("https://cdn.example.com/releases/v1.0/my%20file.zip", customUrl);

        Assert.Equal(customUrl, WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.Plain));
        Assert.Equal($"<a href=\"{customUrl}\">my file.zip</a>", WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.HtmlAnchor));
        Assert.Equal($"[my file.zip]({customUrl})", WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.Markdown));
        Assert.Equal($"[url={customUrl}]my file.zip[/url]", WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.BBCode));
        Assert.StartsWith("curl -L -o \"my file.zip\"", WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.Curl, PresignedUrlMode.PresignedGet));
        Assert.StartsWith("curl -X PUT --upload-file \"my file.zip\"", WebUrlFormatter.Format(key, customUrl, UrlOutputFormat.Curl, PresignedUrlMode.PresignedPut));
    }

    [Fact]
    public void BucketPolicyTemplates_ProduceValidJsonWithBucketArn()
    {
        const string bucket = "prod-assets-2026";
        string[] templates =
        [
            BucketPolicyTemplates.PublicReadOnly(bucket),
            BucketPolicyTemplates.EnforceHttpsOnly(bucket),
            BucketPolicyTemplates.CrossAccountReadAccess(bucket, "999888777666")
        ];

        foreach (var json in templates)
        {
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("2012-10-17", doc.RootElement.GetProperty("Version").GetString());
            Assert.Contains($"arn:aws:s3:::{bucket}", json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SqliteTransferAndSettingsRepository_RoundTripsHeaderRulesAndCustomDomains()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "s3pane-p3-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "s3pane.db");

        try
        {
            var accountId = Guid.NewGuid();
            var domainKey = HeaderRulesConfig.MakeBucketDomainKey(accountId, "r2-cdn");

            var repo1 = new SqliteTransferAndSettingsRepository(dbPath);
            var rules = new HeaderRulesConfig
            {
                DefaultHeaders =
                [
                    new DefaultHeaderRule { Pattern = "*.woff2", HeaderName = "Cache-Control", HeaderValue = "public, max-age=31536000", IsEnabled = true }
                ],
                CustomMimeTypes =
                [
                    new CustomMimeMapping(".br", "application/brotli")
                ],
                BucketCustomDomains = new Dictionary<string, string>
                {
                    [domainKey] = "https://cdn.my-r2-domain.com"
                }
            };

            await repo1.SaveHeaderRulesAsync(rules);

            var repo2 = new SqliteTransferAndSettingsRepository(dbPath);
            var loaded = await repo2.LoadHeaderRulesAsync();

            Assert.Single(loaded.DefaultHeaders);
            Assert.Equal("*.woff2", loaded.DefaultHeaders[0].Pattern);
            Assert.Single(loaded.CustomMimeTypes);
            Assert.Equal("application/brotli", loaded.CustomMimeTypes[0].ContentType);
            Assert.Equal("https://cdn.my-r2-domain.com", loaded.BucketCustomDomains[domainKey]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
