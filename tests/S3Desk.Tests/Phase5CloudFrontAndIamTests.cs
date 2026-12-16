using System.Text.Json;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using Xunit;

namespace S3Desk.Tests;

public sealed class Phase5CloudFrontAndIamTests
{
    [Theory]
    [InlineData(BucketShareAccessLevel.ReadOnly, "s3:GetObject", false)]
    [InlineData(BucketShareAccessLevel.ReadWrite, "s3:PutObject", false)]
    [InlineData(BucketShareAccessLevel.ReadWriteDelete, "s3:DeleteObject", false)]
    [InlineData(BucketShareAccessLevel.FullBucketAdmin, "s3:*", false)]
    [InlineData(BucketShareAccessLevel.ReadWrite, "s3:PutObject", true)]
    public void IamPolicyBuilder_GeneratesValidScopedJsonForBucketAndSubfolder(
        BucketShareAccessLevel level,
        string expectedAction,
        bool useSubfolder)
    {
        var prefix = useSubfolder ? "clients/acme/reports" : string.Empty;
        var json = IamPolicyBuilder.BuildScopedS3BucketPolicy("enterprise-data", prefix, level);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("2012-10-17", doc.RootElement.GetProperty("Version").GetString());

        var statements = doc.RootElement.GetProperty("Statement");

        if (useSubfolder)
        {
            // Least-privilege multi-tenant subfolder isolation:
            // [0] Ancestor prefix traversal strictly gated by StringEquals + s3:delimiter="/"
            // [1] Recursive listing strictly within shared prefix via StringLike
            // [2] Object permissions scoped to arn:aws:s3:::bucket/prefix/*
            Assert.Equal(3, statements.GetArrayLength());

            var navStmt = statements[0];
            var listStmt = statements[1];
            var objStmt = statements[2];

            Assert.Equal("arn:aws:s3:::enterprise-data", navStmt.GetProperty("Resource").GetString());
            var delimiters = navStmt.GetProperty("Condition").GetProperty("StringEquals").GetProperty("s3:delimiter")
                .EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("/", delimiters);

            var prefixes = listStmt
                .GetProperty("Condition")
                .GetProperty("StringLike")
                .GetProperty("s3:prefix")
                .EnumerateArray()
                .Select(e => e.GetString())
                .ToList();

            Assert.DoesNotContain("", prefixes);
            Assert.Contains("clients/acme/reports/*", prefixes);
            Assert.Equal("arn:aws:s3:::enterprise-data/clients/acme/reports/*", objStmt.GetProperty("Resource").GetString());

            var actions = objStmt.GetProperty("Action").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(expectedAction, actions);
        }
        else
        {
            Assert.Equal(2, statements.GetArrayLength());
            var listStmt = statements[0];
            var objStmt = statements[1];

            Assert.Equal("arn:aws:s3:::enterprise-data", listStmt.GetProperty("Resource").GetString());
            Assert.Equal("arn:aws:s3:::enterprise-data/*", objStmt.GetProperty("Resource").GetString());

            var actions = objStmt.GetProperty("Action").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(expectedAction, actions);
        }
    }

    [Fact]
    public void CloudFrontPathHelper_NormalizesEncodesAndDeduplicatesInvalidationPaths()
    {
        var raw = new[]
        {
            "index.html",
            "/index.html",
            @"\assets\hero image.png",
            "docs/2026/*",
            "   ",
            "/*"
        };

        var normalized = CloudFrontPathHelper.NormalizeInvalidationPaths(raw);

        Assert.Equal(4, normalized.Count);
        Assert.Equal("/index.html", normalized[0]);
        Assert.Equal("/assets/hero%20image.png", normalized[1]);
        Assert.Equal("/docs/2026/*", normalized[2]);
        Assert.Equal("/*", normalized[3]);
    }

    [Fact]
    public void CloudFrontPathHelper_BuildsStandardS3OriginDomain()
    {
        Assert.Equal("media-prod.s3.ap-southeast-1.amazonaws.com", CloudFrontPathHelper.BuildS3OriginDomain("media-prod", "ap-southeast-1"));
        Assert.Equal("site.s3.us-east-1.amazonaws.com", CloudFrontPathHelper.BuildS3OriginDomain("site", ""));
    }
}
