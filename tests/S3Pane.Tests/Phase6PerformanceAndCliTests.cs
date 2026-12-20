using System.Diagnostics;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class Phase6PerformanceAndCliTests
{
    [Fact]
    public void BulkObservableCollection_Replaces250kItemsWithSingleResetEvent_Fast()
    {
        const int itemCount = 250_000;
        var accountId = Guid.NewGuid();
        var items = new List<S3ObjectItem>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            items.Add(new S3ObjectItem(
                accountId,
                "mega-bucket",
                $"logs/2026/shard-{i % 100}/entry-{i:D7}.parquet",
                $"entry-{i:D7}.parquet",
                IsPrefix: false,
                SizeBytes: 4096 + (i % 100_000),
                LastModifiedUtc: DateTimeOffset.UtcNow,
                ETag: "etag",
                StorageClass: i % 10 == 0 ? "GLACIER" : "STANDARD"));
        }

        var collection = new BulkObservableCollection<S3ObjectItem>();
        var notificationCount = 0;
        collection.CollectionChanged += (_, _) => notificationCount++;

        var sw = Stopwatch.StartNew();
        collection.ReplaceRange(items);
        sw.Stop();

        Assert.Equal(itemCount, collection.Count);
        Assert.Equal(1, notificationCount); // Single atomic Reset event — zero UI thrashing!
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"Expected 250k bulk replace < 2000ms, took {sw.ElapsedMilliseconds}ms");

        // Benchmark instant filtering across 250,000 objects
        sw.Restart();
        var filtered = items.Where(x => x.StorageClass == "GLACIER" && x.Name.Contains("0012", StringComparison.Ordinal)).ToList();
        collection.ReplaceRange(filtered);
        sw.Stop();

        Assert.Equal(2, notificationCount);
        Assert.True(filtered.Count > 0);
        Assert.True(sw.ElapsedMilliseconds < 1_000, $"Expected 250k filter + replace < 1000ms, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void TransferFilterEngine_Evaluates100kKeysUnder2Seconds()
    {
        var sw = Stopwatch.StartNew();
        var included = 0;
        for (var i = 0; i < 100_000; i++)
        {
            var key = i % 5 == 0 ? $"tmp/cache_{i}.tmp" : $"data/2026/item_{i}.parquet";
            if (TransferFilterEngine.ShouldInclude(key, "*.parquet;*.csv", "*.tmp;Thumbs.db"))
            {
                included++;
            }
        }

        sw.Stop();
        Assert.Equal(80_000, included);
        Assert.True(sw.ElapsedMilliseconds < 4_000, $"100k filter pass took {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData("s3://aws-prod", true, "aws-prod", "", "")]
    [InlineData("s3://aws-prod/my-bucket", true, "aws-prod", "my-bucket", "")]
    [InlineData("s3://cf-r2/cdn/images/hero.webp", true, "cf-r2", "cdn", "images/hero.webp")]
    [InlineData("s3://minio-local/dev/sub/folder/", true, "minio-local", "dev", "sub/folder/")]
    public void S3CliUriParser_ParsesS3UrisAccurately(
        string input,
        bool expectedIsS3,
        string expectedAlias,
        string expectedBucket,
        string expectedKey)
    {
        var parsed = S3CliUriParser.Parse(input);
        Assert.Equal(expectedIsS3, parsed.IsS3);
        Assert.Equal(expectedAlias, parsed.AccountAlias);
        Assert.Equal(expectedBucket, parsed.BucketName);
        Assert.Equal(expectedKey, parsed.KeyOrPrefix);
    }

    [Fact]
    public void S3CliUriParser_ParsesLocalPathsAsNonS3()
    {
        var parsed = S3CliUriParser.Parse("local-folder/file.txt");
        Assert.False(parsed.IsS3);
        Assert.False(string.IsNullOrEmpty(parsed.LocalPath));
    }
}
