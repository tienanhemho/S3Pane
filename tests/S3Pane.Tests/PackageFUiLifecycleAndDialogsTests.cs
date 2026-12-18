using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using Xunit;

namespace S3Pane.Tests;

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
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "S3Pane.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var appDir = Path.Combine(dir!.FullName, "src", "S3Pane.App");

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

        // 8. Account Explorer displays open-tab indicators on both Accounts & Buckets and opens/switches on single-click
        var treeNodesCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "AccountTreeNodes.cs"));
        Assert.Contains("OpenTabsBadgeText", treeNodesCs, StringComparison.Ordinal);
        Assert.Contains("HasOpenTab", treeNodesCs, StringComparison.Ordinal);
        Assert.Contains("ActivePaneBadgeBackground", treeNodesCs, StringComparison.Ordinal);

        var explorerAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "AccountExplorerView.axaml"));
        Assert.Contains("OpenTabsBadgeText", explorerAxaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"bucket-row\"", explorerAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("OnBucketDoubleTapped", explorerAxaml, StringComparison.Ordinal);

        var explorerCs = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "AccountExplorerView.axaml.cs"));
        Assert.Contains("ActivateBucketCommand.Execute(bucket)", explorerCs, StringComparison.Ordinal);
        Assert.Contains("e.ClickCount == 1", explorerCs, StringComparison.Ordinal);
        Assert.Contains("IsMiddleButtonPressed", explorerCs, StringComparison.Ordinal);

        var mainVmCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "MainWindowViewModel.cs"));
        Assert.Contains("INotifyCollectionChanged", mainVmCs, StringComparison.Ordinal);
        Assert.Contains("FindOpenTabAnyPane", mainVmCs, StringComparison.Ordinal);

        // 9. ObjectBrowserTabView uses responsive 2-row toolbar (More + View dropdowns) & Name column MinWidth
        Assert.Contains("IsCompactToolbar", browserAxaml, StringComparison.Ordinal);
        Assert.Contains("<MenuFlyout Placement=\"BottomEdgeAlignedLeft\">", browserAxaml, StringComparison.Ordinal);
        Assert.Contains("<MenuFlyout Placement=\"BottomEdgeAlignedRight\">", browserAxaml, StringComparison.Ordinal);
        var browserVmCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "ObjectBrowserTabViewModel.cs"));
        Assert.Contains("UpdateToolbarViewportWidth", browserVmCs, StringComparison.Ordinal);
        Assert.Contains("MinWidth = new GridLength(180, GridUnitType.Pixel)", browserVmCs, StringComparison.Ordinal);

        // 10. MainWindow exposes one-click CLI Terminal launcher (toolbar + Tools menu + Ctrl+Alt+T)
        Assert.Contains("OpenCliTerminalCommand", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("Gesture=\"Ctrl+Alt+T\"", mainAxaml, StringComparison.Ordinal);

        // 11. ObjectBrowserTabView supports cross-pane & subfolder S3 Drag & Drop (Copy / Shift+Move) with non-hit-testable drop overlay
        var browserCs = File.ReadAllText(Path.Combine(appDir, "Views", "Documents", "ObjectBrowserTabView.axaml.cs"));
        Assert.Contains("DragDrop.DoDragDropAsync", browserCs, StringComparison.Ordinal);
        Assert.Contains("DataFormat.CreateStringApplicationFormat", browserCs, StringComparison.Ordinal);
        Assert.Contains("TransferRowsToTargetAsync", browserCs, StringComparison.Ordinal);
        Assert.Contains("IsDragDropTargetActive", browserAxaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"False\"", browserAxaml, StringComparison.Ordinal);

        // 12. Thumbnails Grid supports full multi-selection (Ctrl+Click, Shift+Click, Ctrl+A, Esc, card checkmark pill)
        Assert.Contains("card-select-check", browserAxaml, StringComparison.Ordinal);
        Assert.Contains("OnGridCardCheckPointerPressed", browserCs, StringComparison.Ordinal);
        Assert.Contains("SelectAllDisplayed", browserVmCs, StringComparison.Ordinal);
        Assert.Contains("SelectGridCard", browserVmCs, StringComparison.Ordinal);

        // 13. Event Log & Headers inspectors support multi-row selection (SelectionMode="Multiple" + Ctrl+C / Ctrl+A)
        var eventLogAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "EventLogView.axaml"));
        Assert.Contains("SelectionMode=\"Multiple\"", eventLogAxaml, StringComparison.Ordinal);
        var headersAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "ObjectHeadersView.axaml"));
        Assert.Contains("SelectionMode=\"Multiple\"", headersAxaml, StringComparison.Ordinal);

        // 14. ObjectPreviewView uses Binary Summary Card by default with on-demand 8 KB Hex Dump
        var previewAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "ObjectPreviewView.axaml"));
        Assert.Contains("ShowBinarySummary", previewAxaml, StringComparison.Ordinal);
        Assert.Contains("Inspect Hex Dump (First 8 KB)", previewAxaml, StringComparison.Ordinal);

        // 15. Global styles override Avalonia Fluent ProgressBar MinWidth=200 so progress bars never spill across columns
        var stylesAxaml = File.ReadAllText(Path.Combine(appDir, "Styles", "S3PaneStyles.axaml"));
        Assert.Contains("Selector=\"ProgressBar\"", stylesAxaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"MinWidth\" Value=\"0\"", stylesAxaml, StringComparison.Ordinal);

        // 16. PermissionsView avoids clipping FULL_CONTROL, exposes status tooltip, binds row ComboBox/Command directly without $parent[UserControl], and syncs Canned ACL / dirty state
        var permAxaml = File.ReadAllText(Path.Combine(appDir, "Views", "Tools", "PermissionsView.axaml"));
        Assert.Contains("ToolTip.Tip=\"{Binding StatusBanner}\"", permAxaml, StringComparison.Ordinal);
        Assert.Contains("ColumnDefinitions=\"110,170,*,168,Auto\"", permAxaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding AvailablePermissions}\"", permAxaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding RemoveCommand}\"", permAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("$parent[UserControl]", permAxaml, StringComparison.Ordinal);
        var permVmCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "PermissionsToolViewModel.cs"));
        Assert.Contains("DetectEquivalentCannedAcl", permVmCs, StringComparison.Ordinal);
        Assert.Contains("MarkGrantsDirtyAndSyncPreset", permVmCs, StringComparison.Ordinal);
    }

    [Fact]
    public void S3PathHelper_DetectEquivalentCannedAcl_MatchesStandardPresets_AndRejectsCustomGrants()
    {
        const string OwnerId = "b100444e-1877-4726-b4dc-18e1e00d8f12";
        const string AllUsers = "http://acs.amazonaws.com/groups/global/AllUsers";
        const string AuthUsers = "http://acs.amazonaws.com/groups/global/AuthenticatedUsers";

        var ownerGrant = new AclGrantItem("CanonicalUser", OwnerId, OwnerId, "FULL_CONTROL");
        var publicReadGrant = new AclGrantItem("Group", "Everyone (Public)", AllUsers, "READ");
        var publicWriteGrant = new AclGrantItem("Group", "Everyone (Public)", AllUsers, "WRITE");
        var authReadGrant = new AclGrantItem("Group", "Authenticated AWS Users", AuthUsers, "READ");
        var thirdPartyGrant = new AclGrantItem("CanonicalUser", "Other", "99999999-aaaa-bbbb-cccc-dddddddddddd", "READ");

        Assert.Equal("private", S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [ownerGrant])));
        Assert.Equal("public-read", S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [publicReadGrant, ownerGrant])));
        Assert.Equal("public-read-write", S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [ownerGrant, publicReadGrant, publicWriteGrant])));
        Assert.Equal("authenticated-read", S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [ownerGrant, authReadGrant])));

        // Non-canned / custom / lockout cases must return null
        Assert.Null(S3PathHelper.DetectEquivalentCannedAcl(null));
        Assert.Null(S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [])));
        Assert.Null(S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [ownerGrant, thirdPartyGrant])));
        Assert.Null(S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [ownerGrant, publicWriteGrant])));
        Assert.Null(S3PathHelper.DetectEquivalentCannedAcl(new ObjectAclInfo(OwnerId, OwnerId, [publicReadGrant])));
    }

    [Fact]
    public void S3PathHelper_DetectMagicSignature_AndKnownBinaryExtension_IdentifyCommonFormats()
    {
        Assert.Contains("PNG", S3PathHelper.DetectMagicSignature([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), StringComparison.Ordinal);
        Assert.Contains("PDF", S3PathHelper.DetectMagicSignature("%PDF-1.7"u8), StringComparison.Ordinal);
        Assert.Contains("ZIP", S3PathHelper.DetectMagicSignature([0x50, 0x4B, 0x03, 0x04]), StringComparison.Ordinal);
        Assert.Contains("GZip", S3PathHelper.DetectMagicSignature([0x1F, 0x8B, 0x08, 0x00]), StringComparison.Ordinal);
        Assert.Contains("Parquet", S3PathHelper.DetectMagicSignature("PAR1\x00\x00"u8), StringComparison.Ordinal);
        Assert.Contains("SQLite", S3PathHelper.DetectMagicSignature("SQLite format 3\0"u8), StringComparison.Ordinal);
        Assert.Contains("Windows PE", S3PathHelper.DetectMagicSignature([0x4D, 0x5A, 0x90, 0x00]), StringComparison.Ordinal);
        Assert.Contains("Linux ELF", S3PathHelper.DetectMagicSignature([0x7F, (byte)'E', (byte)'L', (byte)'F']), StringComparison.Ordinal);
        Assert.Contains("All-Zero", S3PathHelper.DetectMagicSignature(new byte[32]), StringComparison.Ordinal);
        Assert.Contains("Empty", S3PathHelper.DetectMagicSignature([]), StringComparison.Ordinal);

        Assert.True(S3PathHelper.IsKnownBinaryExtension("videos/movie.mp4"));
        Assert.True(S3PathHelper.IsKnownBinaryExtension("data/events.parquet"));
        Assert.False(S3PathHelper.IsKnownBinaryExtension("config/app.json"));
        Assert.False(S3PathHelper.IsKnownBinaryExtension("no-extension-file"));
    }

    [Fact]
    public void S3PathHelper_MakeSafeAlias_StripsVietnameseAndInternationalDiacriticsCleanly()
    {
        // Vietnamese (all vowels + tone marks + Đ/đ)
        Assert.Equal("kho-anh-da-nang", S3PathHelper.MakeSafeAlias("Kho Ảnh Đà Nẵng"));
        Assert.Equal("du-an-tieng-viet-dac-biet", S3PathHelper.MakeSafeAlias("Dự án Tiếng Việt Đặc Biệt"));
        Assert.Equal("luu-tru-ho-so-2026", S3PathHelper.MakeSafeAlias("Lưu Trữ Hồ Sơ 2026"));

        // Western / Central / Northern / Eastern European Latin & special ligatures
        Assert.Equal("cafe-coeur-de-lyon", S3PathHelper.MakeSafeAlias("Café Cœur de Lyon"));
        Assert.Equal("sao-paulo-producao", S3PathHelper.MakeSafeAlias("São Paulo Produção"));
        Assert.Equal("munchen-strasse-gross", S3PathHelper.MakeSafeAlias("München Straße GROẞ"));
        Assert.Equal("lodz-zolty-zrodlo", S3PathHelper.MakeSafeAlias("Łódź Żółty Źródło"));
        Assert.Equal("arhus-oresund-aegir-thor", S3PathHelper.MakeSafeAlias("Århus Øresund Ægir Þór"));
        Assert.Equal("istanbul-diyarbakir-s3", S3PathHelper.MakeSafeAlias("İstanbul Diyarbakır S3"));
        Assert.Equal("prilis-zlutoucky-kun", S3PathHelper.MakeSafeAlias("Příliš žluťoučký kůň"));

        // Full-width IME characters, Cyrillic, and Greek
        Assert.Equal("s3-prod-01", S3PathHelper.MakeSafeAlias("Ｓ３　Ｐｒｏｄ　０１"));
        Assert.Equal("prodakshn-obekt", S3PathHelper.MakeSafeAlias("Продакшн Объект"));
        Assert.Equal("athina-cloud", S3PathHelper.MakeSafeAlias("Αθήνα Cloud"));

        // Fallback when empty or symbols-only
        Assert.Equal("account", S3PathHelper.MakeSafeAlias(""));
        Assert.Equal("account", S3PathHelper.MakeSafeAlias("   ---   "));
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
