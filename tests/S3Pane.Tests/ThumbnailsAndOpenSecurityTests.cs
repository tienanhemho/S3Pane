using System.Buffers.Binary;
using System.Security;
using System.Text;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.Persistence;
using S3Pane.Infrastructure.Security;
using S3Pane.Infrastructure.Storage;
using Xunit;

namespace S3Pane.Tests;

public sealed class ThumbnailsAndOpenSecurityTests
{
    [Theory]
    [InlineData("photos/banner.png", FileRiskTier.SafeInApp, true, false)]
    [InlineData("config/appsettings.json", FileRiskTier.SafeInApp, true, false)]
    [InlineData("src/Program.cs", FileRiskTier.SafeInApp, true, false)]
    [InlineData("docs/contract.pdf", FileRiskTier.DocumentExternalWithGuard, true, true)]
    [InlineData("reports/q4.xlsx", FileRiskTier.DocumentExternalWithGuard, true, true)]
    [InlineData("media/demo.mp4", FileRiskTier.DocumentExternalWithGuard, true, true)]
    [InlineData("web/icon.svg", FileRiskTier.ActiveContentRestricted, true, false)]
    [InlineData("web/landing.html", FileRiskTier.ActiveContentRestricted, true, false)]
    [InlineData("finance/macro.xlsm", FileRiskTier.ActiveContentRestricted, true, false)]
    [InlineData("disk/ubuntu.iso", FileRiskTier.ActiveContentRestricted, true, false)]
    [InlineData("tools/installer.exe", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("scripts/deploy.ps1", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("scripts/run.bat", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("scripts/hook.sh", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("shortcuts/evil.lnk", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("bundles/app.jar", FileRiskTier.ExecutableBlocked, true, false)]
    [InlineData("scripts/script.js", FileRiskTier.ExecutableBlocked, true, false)]
    public void FileSecurityGuard_ClassifiesAllFourRiskTiersAccurately(
        string objectKey,
        FileRiskTier expectedTier,
        bool expectedCanOpenInApp,
        bool expectedCanOpenExternally)
    {
        var assessment = FileSecurityGuard.AssessObject(objectKey, 4096);
        Assert.Equal(expectedTier, assessment.Tier);
        Assert.Equal(expectedCanOpenInApp, assessment.CanOpenInApp);
        Assert.Equal(expectedCanOpenExternally, assessment.CanOpenExternally);
    }

    [Fact]
    public void FileSecurityGuard_DetectsBidiRloTrailingDotAndDoubleExtensionSpoofing()
    {
        // Unicode RLO spoofing: appears as "invoice_exe.jpg" visually, actually ends in ".exe"
        var rloKey = "docs/invoice_\u202Egpj.exe";
        var rloAssessment = FileSecurityGuard.AssessObject(rloKey, 1024);
        Assert.True(rloAssessment.HasBidiSpoofing);
        Assert.Equal(FileRiskTier.ExecutableBlocked, rloAssessment.Tier);
        Assert.False(rloAssessment.CanOpenExternally);

        // Bidi spoofing on a PDF name must also disable external open
        var rloPdf = "docs/report_\u202Efdp.pdf";
        var rloPdfAssessment = FileSecurityGuard.AssessObject(rloPdf, 1024);
        Assert.True(rloPdfAssessment.HasBidiSpoofing);
        Assert.False(rloPdfAssessment.CanOpenExternally);

        // Double extension masquerading
        var doubleExt = FileSecurityGuard.AssessObject("uploads/vacation.jpg.exe", 2048);
        Assert.True(doubleExt.HasDoubleExtensionSpoofing);
        Assert.Equal(FileRiskTier.ExecutableBlocked, doubleExt.Tier);
        Assert.False(doubleExt.CanOpenExternally);

        // Trailing spaces & dots bypass attempt on Windows
        var trailingBypass = FileSecurityGuard.AssessObject("uploads/payload.bat . . ", 512);
        Assert.Equal(FileRiskTier.ExecutableBlocked, trailingBypass.Tier);
        Assert.Equal(".bat", trailingBypass.EffectiveExtension, ignoreCase: true);
        Assert.False(trailingBypass.CanOpenExternally);
    }

    [Theory]
    [InlineData("../../Windows/System32/evil.pdf")]
    [InlineData("..\\..\\AppData\\Roaming\\Startup\\dropper.pdf")]
    [InlineData("C:\\Temp\\escape.docx")]
    [InlineData("folder/CON.pdf")]
    [InlineData("folder/NUL")]
    [InlineData("folder/AUX.txt")]
    public void FileSecurityGuard_BuildSafeTempFilePath_PreventsPathTraversalAndDeviceNames(string maliciousKey)
    {
        var sessionRoot = Path.Combine(Path.GetTempPath(), $"s3pane-path-test-{Guid.NewGuid():N}");
        var fullRoot = Path.GetFullPath(sessionRoot) + Path.DirectorySeparatorChar;

        var safePath = FileSecurityGuard.BuildSafeTempFilePath(sessionRoot, maliciousKey);
        Assert.StartsWith(fullRoot, safePath, StringComparison.OrdinalIgnoreCase);

        var fileName = Path.GetFileName(safePath);
        Assert.DoesNotContain("..", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("/", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain(":", fileName, StringComparison.Ordinal);
        Assert.True(fileName.Length <= 90);
    }

    [Fact]
    public void FileSecurityGuard_ValidatePayloadForExternalOpen_BlocksMasqueradedExecutablesAndScripts()
    {
        // PE Executable ("MZ") disguised as .pdf
        var peHeader = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 };
        var peCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("invoices/april.pdf", peHeader);
        Assert.False(peCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.PeExecutable, peCheck.DetectedKind);

        // ELF executable disguised as .docx
        var elfHeader = new byte[] { 0x7F, 0x45, 0x4C, 0x46, 0x02, 0x01, 0x01, 0x00 };
        var elfCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("docs/spec.docx", elfHeader);
        Assert.False(elfCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.ElfExecutable, elfCheck.DetectedKind);

        // Windows .lnk shortcut disguised as .pdf
        var lnkHeader = new byte[] { 0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00 };
        var lnkCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("docs/readme.pdf", lnkHeader);
        Assert.False(lnkCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.WindowsShortcutLnk, lnkCheck.DetectedKind);

        // Shell shebang disguised as .zip
        var shebang = Encoding.ASCII.GetBytes("#!/bin/bash\nrm -rf /\n");
        var shebangCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("backup/data.zip", shebang);
        Assert.False(shebangCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.ScriptShebang, shebangCheck.DetectedKind);

        // Active HTML/SVG disguised as .pdf
        var htmlPayload = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><script>alert(1)</script></html>");
        var htmlCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("docs/fake.pdf", htmlPayload);
        Assert.False(htmlCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.HtmlOrSvg, htmlCheck.DetectedKind);

        // Legitimate PDF header passes
        var validPdf = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n");
        var pdfCheck = FileSecurityGuard.ValidatePayloadForExternalOpen("docs/real.pdf", validPdf);
        Assert.True(pdfCheck.IsAllowed);
        Assert.Equal(DetectedPayloadKind.Pdf, pdfCheck.DetectedKind);
    }

    [Fact]
    public void ImageHeaderInspector_BlocksDecompressionBombsAndSvg_AllowsValidImages()
    {
        // Valid 800x600 PNG header
        var validPng = BuildFakePngHeader(800, 600);
        var ok = ImageHeaderInspector.Inspect(validPng);
        Assert.True(ok.IsSafeDimensions);
        Assert.Equal("PNG", ok.Format);
        Assert.Equal(800, ok.Width);
        Assert.Equal(600, ok.Height);

        // PNG Decompression Bomb: 30,000 x 30,000 = 900 Megapixels!
        var bombPng = BuildFakePngHeader(30_000, 30_000);
        var bombResult = ImageHeaderInspector.Inspect(bombPng);
        Assert.False(bombResult.IsSafeDimensions);
        Assert.Contains("decompression bomb", bombResult.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Valid GIF89a 640x480
        var gif = new byte[10];
        Encoding.ASCII.GetBytes("GIF89a").CopyTo(gif, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6, 2), 640);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(8, 2), 480);
        var gifInfo = ImageHeaderInspector.Inspect(gif);
        Assert.True(gifInfo.IsSafeDimensions);
        Assert.Equal("GIF", gifInfo.Format);
        Assert.Equal(640, gifInfo.Width);
        Assert.Equal(480, gifInfo.Height);

        // SVG with embedded script disguised as .png -> MUST BE REJECTED
        var svgBytes = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>");
        var svgInfo = ImageHeaderInspector.Inspect(svgBytes);
        Assert.False(svgInfo.IsSafeDimensions);
    }

    [Fact]
    public async Task SecureTempFileManager_StagesWithMotwAndReadOnly_BlocksMasqueradeAndCleansUpOnDispose()
    {
        var tempAppData = Path.Combine(Path.GetTempPath(), $"s3pane-sec-vault-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempAppData);

        try
        {
            var logger = new ActivityLogger();
            var profile = new AccountProfile
            {
                DisplayName = "Security Test S3",
                Alias = "sec-s3",
                ProviderType = StorageProviderType.AwsS3,
                AuthMode = AccountAuthMode.AccessKey,
                Region = "us-east-1"
            };

            var payloads = new Dictionary<string, byte[]>
            {
                ["docs/report.pdf"] = Encoding.ASCII.GetBytes("%PDF-1.7\n%Safe sample document\n"),
                ["docs/trojan.pdf"] = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00] // Disguised PE EXE!
            };

            await using var mockSession = new InMemoryPayloadMockSession(profile, payloads);
            var settings = new ViewerAndSecuritySettings
            {
                WriteMarkOfTheWeb = true,
                RequireMagicByteVerification = true,
                MaxExternalOpenFileMb = 10
            };

            string sessionDir;
            await using (var manager = new SecureTempFileManager(logger, tempAppData))
            {
                sessionDir = manager.SessionDirectory;

                // 1) Valid PDF stages cleanly as Read-Only with Windows Mark-of-the-Web (ZoneId=3)
                var stagedPdf = await manager.StageObjectForExternalOpenAsync(
                    mockSession,
                    new ObjectAddress(profile.Id, "company-docs", "docs/report.pdf"),
                    settings);

                Assert.True(File.Exists(stagedPdf));
                Assert.StartsWith(sessionDir, stagedPdf, StringComparison.OrdinalIgnoreCase);

                if (OperatingSystem.IsWindows())
                {
                    Assert.True(File.GetAttributes(stagedPdf).HasFlag(FileAttributes.ReadOnly));

                    var zoneAdsPath = $"{stagedPdf}:Zone.Identifier";
                    if (File.Exists(zoneAdsPath))
                    {
                        var adsText = await File.ReadAllTextAsync(zoneAdsPath);
                        Assert.Contains("ZoneId=3", adsText, StringComparison.Ordinal);
                        Assert.Contains("HostUrl=s3://sec-s3/company-docs/docs/report.pdf", adsText, StringComparison.Ordinal);
                    }
                }

                // 2) Masqueraded PE executable under ".pdf" MUST throw SecurityException & delete temp file immediately
                await Assert.ThrowsAsync<SecurityException>(() =>
                    manager.StageObjectForExternalOpenAsync(
                        mockSession,
                        new ObjectAddress(profile.Id, "company-docs", "docs/trojan.pdf"),
                        settings));

                // Ensure only the valid staged PDF remains (trojan temp copy was purged immediately)
                Assert.Single(Directory.GetFiles(sessionDir));
            }

            // 3) After DisposeAsync, the entire session temp vault directory is purged cleanly
            Assert.False(Directory.Exists(sessionDir));
        }
        finally
        {
            if (Directory.Exists(tempAppData))
            {
                try { Directory.Delete(tempAppData, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task ThumbnailDiskStore_IsolatesAccountsInvalidatesOnETagAndEnforcesBudget()
    {
        var tempAppData = Path.Combine(Path.GetTempPath(), $"s3pane-thumb-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempAppData);

        try
        {
            var store = new ThumbnailDiskStore(tempAppData);
            var acc1 = Guid.NewGuid();
            var acc2 = Guid.NewGuid();

            var k1 = store.ComputeCacheKey(acc1, "shared-bucket", "images/hero.png", "etag-v1", 256);
            var k2 = store.ComputeCacheKey(acc2, "shared-bucket", "images/hero.png", "etag-v1", 256);
            var k1v2 = store.ComputeCacheKey(acc1, "shared-bucket", "images/hero.png", "etag-v2", 256);

            Assert.Equal(64, k1.Length);
            Assert.NotEqual(k1, k2);     // Multi-account isolation
            Assert.NotEqual(k1, k1v2);   // Auto-invalidate on ETag change

            var data1 = new byte[4096];
            Array.Fill(data1, (byte)0xAB);
            var data2 = new byte[4096];
            Array.Fill(data2, (byte)0xCD);

            store.WriteAtomic(k1, data1);
            await Task.Delay(30);
            store.WriteAtomic(k2, data2);

            Assert.Equal(data1, store.TryRead(k1, TimeSpan.FromDays(7)));
            Assert.Equal(data2, store.TryRead(k2, TimeSpan.FromDays(7)));

            // Enforce tight budget -> evicts oldest entries cleanly
            await store.EnforceBudgetAsync(maxBytes: 5000, ttl: TimeSpan.FromDays(7));
            var (filesAfterEvict, bytesAfterEvict) = store.GetDiskStats();
            Assert.True(filesAfterEvict <= 1);
            Assert.True(bytesAfterEvict <= 5000);

            await store.ClearAllAsync();
            var (filesAfterClear, bytesAfterClear) = store.GetDiskStats();
            Assert.Equal(0, filesAfterClear);
            Assert.Equal(0, bytesAfterClear);
        }
        finally
        {
            if (Directory.Exists(tempAppData))
            {
                try { Directory.Delete(tempAppData, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task SqliteSettingsRepository_RoundTripsViewerAndSecuritySettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-viewer-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "s3pane.db");

        try
        {
            var repo = new SqliteTransferAndSettingsRepository(dbPath);
            var expected = new ViewerAndSecuritySettings
            {
                DefaultViewMode = BrowserViewMode.LargeGrid,
                EnableThumbnails = true,
                ThumbnailsRamOnly = true,
                MaxThumbnailSourceMb = 25,
                ThumbnailDiskCacheMaxMb = 500,
                ThumbnailDiskCacheTtlDays = 14,
                SkipThumbnailsOnRequesterPays = true,
                SkipThumbnailsOnGlacierIr = false,
                FileOpenPolicy = ExternalOpenPolicy.InAppOnly,
                MaxExternalOpenFileMb = 50,
                WriteMarkOfTheWeb = true,
                RequireMagicByteVerification = true
            };

            await repo.SaveViewerSecuritySettingsAsync(expected);

            var repo2 = new SqliteTransferAndSettingsRepository(dbPath);
            var loaded = await repo2.LoadViewerSecuritySettingsAsync();
            Assert.Equal(expected, loaded);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    private static byte[] BuildFakePngHeader(int width, int height)
    {
        var bytes = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8, 4), 13); // IHDR length
        Encoding.ASCII.GetBytes("IHDR").CopyTo(bytes, 12);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        return bytes;
    }

    private sealed class InMemoryPayloadMockSession(AccountProfile profile, Dictionary<string, byte[]> payloads)
        : MockS3SessionBase(profile)
    {
        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectDetailedMetadata(
                address,
                "application/pdf",
                payloads[address.Key].Length,
                "etag",
                DateTimeOffset.UtcNow,
                "STANDARD",
                "None",
                null,
                null,
                null,
                null,
                null,
                new Dictionary<string, string>(),
                new Dictionary<string, string>()));

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default)
        {
            var data = payloads[address.Key];
            return Task.FromResult(new ObjectPreviewSlice(address, "application/pdf", data.Length, data, false));
        }

        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(payloads[address.Key], writable: false));

        public override Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default) =>
            Task.CompletedTask;

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
