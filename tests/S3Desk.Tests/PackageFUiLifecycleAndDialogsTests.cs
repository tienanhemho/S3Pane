using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using Xunit;

namespace S3Desk.Tests;

public sealed class PackageFUiLifecycleAndDialogsTests
{
    [Fact]
    public void ParseExternalBucketTarget_PreservesAccessPointArns_AndParsesS3UrisAndSubfolders()
    {
        // Standard Access Point ARN must NOT be truncated at the slash in ':accesspoint/my-ap'!
        var (apArn, apPrefix) = S3PathHelper.ParseExternalBucketTarget(
            "arn:aws:s3:us-east-1:123456789012:accesspoint/shared-prod-ap");
        Assert.Equal("arn:aws:s3:us-east-1:123456789012:accesspoint/shared-prod-ap", apArn);
        Assert.Equal(string.Empty, apPrefix);

        // Access Point ARN with embedded subfolder prefix
        var (apArn2, apPrefix2) = S3PathHelper.ParseExternalBucketTarget(
            "arn:aws:s3:us-east-1:123456789012:accesspoint/shared-prod-ap/clients/acme/");
        Assert.Equal("arn:aws:s3:us-east-1:123456789012:accesspoint/shared-prod-ap", apArn2);
        Assert.Equal("clients/acme/", apPrefix2);

        // s3://bucket/prefix URI shortcut
        var (b1, p1) = S3PathHelper.ParseExternalBucketTarget("s3://partner-bucket/incoming/2026");
        Assert.Equal("partner-bucket", b1);
        Assert.Equal("incoming/2026", p1);

        // Explicit prefix wins over embedded prefix
        var (b2, p2) = S3PathHelper.ParseExternalBucketTarget("partner-bucket/ignored/", "explicit/dir/");
        Assert.Equal("partner-bucket", b2);
        Assert.Equal("explicit/dir/", p2);
    }

    [Fact]
    public void SharedObjectCache_InvalidatesAccountAndBucketCompletely()
    {
        var cache = new SharedObjectCache();
        var accId = Guid.NewGuid();
        var otherAccId = Guid.NewGuid();

        cache.SetDirectoryListing(accId, "bucket-a", "", [], null, false);
        cache.SetDirectoryListing(accId, "bucket-b", "", [], null, false);
        cache.SetDirectoryListing(otherAccId, "bucket-a", "", [], null, false);

        var addr = new ObjectAddress(accId, "bucket-a", "photo.png");
        cache.SetPayloadSlice(new ObjectPreviewSlice(addr, "image/png", 4, [1, 2, 3, 4], false), "etag1");

        // Deleting bucket-a removes bucket-a entries only
        cache.InvalidateBucket(accId, "bucket-a");
        Assert.False(cache.TryGetDirectoryListing(accId, "bucket-a", "", out _));
        Assert.False(cache.TryGetPayloadSlice(addr, "etag1", 4, out _));
        Assert.True(cache.TryGetDirectoryListing(accId, "bucket-b", "", out _));
        Assert.True(cache.TryGetDirectoryListing(otherAccId, "bucket-a", "", out _));

        // Deleting account removes remaining buckets of accId while preserving otherAccId
        cache.InvalidateAccount(accId);
        Assert.False(cache.TryGetDirectoryListing(accId, "bucket-b", "", out _));
        Assert.True(cache.TryGetDirectoryListing(otherAccId, "bucket-a", "", out _));
    }

    [Fact]
    public void AvaloniaViewsAndResources_PassPackageFThemeHotkeyAndLifecycleInvariants()
    {
        // Locate repository root from test output bin/Release/net10.0
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "S3Desk.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var appDir = Path.Combine(dir!.FullName, "src", "S3Desk.App");

        // 1. Light & Dark Theme both define S3CardSelectedBrush & S3CardSelectedBorderBrush
        var appAxaml = File.ReadAllText(Path.Combine(appDir, "App.axaml"));
        Assert.Equal(2, CountOccurrences(appAxaml, "x:Key=\"S3CardSelectedBrush\""));
        Assert.Equal(2, CountOccurrences(appAxaml, "x:Key=\"S3CardSelectedBorderBrush\""));

        // 2. MainWindow has NO global Delete KeyBinding (scoped to ObjectBrowserTabView instead)
        var mainAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "MainWindow.axaml"));
        Assert.DoesNotContain("<KeyBinding Gesture=\"Delete\"", mainAxaml, StringComparison.Ordinal);

        // 3. TransferQueueView fixed typo S3BorderBrush -> S3BorderSubtleBrush
        var transferAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "TransferQueueView.axaml"));
        Assert.DoesNotContain("{DynamicResource S3BorderBrush}", transferAxaml, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource S3BorderSubtleBrush}", transferAxaml, StringComparison.Ordinal);

        // 4. ObjectBrowserTabView cards use theme-aware styles instead of hardcoded dark CardBackground binding
        var browserAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Documents", "ObjectBrowserTabView.axaml"));
        Assert.Contains("Classes.selected=\"{Binding IsSelected}\"", browserAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Background=\"{Binding CardBackground}\"", browserAxaml, StringComparison.Ordinal);

        // 5. AccountDialogWindow exposes UseHttps toggle
        var accountAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Dialogs", "AccountDialogWindow.axaml"));
        Assert.Contains("IsChecked=\"{Binding UseHttps}\"", accountAxaml, StringComparison.Ordinal);

        // 6. AvaloniaMfaCodeProvider resolves IDialogService lazily (no circular DI deadlock with Pool/CloudFront/IAM)
        var mfaProviderCs = File.ReadAllText(Path.Combine(appDir, "Services", "AvaloniaMfaCodeProvider.cs"));
        Assert.Contains("IServiceProvider", mfaProviderCs, StringComparison.Ordinal);
        Assert.DoesNotContain("AvaloniaMfaCodeProvider(IDialogService", mfaProviderCs, StringComparison.Ordinal);

        // 7. App.axaml.cs validates DI graph on build and runs InitializeAsync after MainWindow.Opened
        var appCs = File.ReadAllText(Path.Combine(appDir, "App.axaml.cs"));
        Assert.Contains("ValidateOnBuild = true", appCs, StringComparison.Ordinal);
        Assert.Contains("mainWindow.Opened +=", appCs, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }

        return count;
    }
}
