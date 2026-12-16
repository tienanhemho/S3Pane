using System.Buffers.Binary;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using S3Desk.Infrastructure.Logging;
using S3Desk.Infrastructure.Security;
using S3Desk.TransferEngine;
using Xunit;

namespace S3Desk.Tests;

public sealed class PackageCCriticalSecurityAndDataSafetyTests
{
    [Theory]
    [InlineData("docs/invoice.bat!")]
    [InlineData("docs/script.ps1~")]
    [InlineData("docs/report.vbs\u200B")]
    [InlineData("docs/app.jar$")]
    [InlineData("docs/sheet.docm!")]
    [InlineData("docs/invoice.pdf.bat!")]
    [InlineData("docs/update.cmd#")]
    [InlineData("docs/note.hta@")]
    [InlineData("apps/installer.msix")]
    [InlineData("remote/server.rdp")]
    [InlineData("win/query.searchConnector-ms")]
    [InlineData("legacy/macro-risk.doc")]
    [InlineData("unknown/blob.weirdext")]
    public void FileSecurityGuard_BlocksSanitizedExtensionBypassAndUnlistedExtensions(string key)
    {
        var assessment = FileSecurityGuard.AssessObject(key, 4096);
        Assert.False(assessment.CanOpenExternally, $"Expected CanOpenExternally=false for '{key}', got true (Tier={assessment.Tier}, Ext={assessment.EffectiveExtension}).");
    }

    [Theory]
    [InlineData("docs/invoice.bat!")]
    [InlineData("docs/script.ps1~")]
    [InlineData("docs/app.jar$")]
    [InlineData("docs/page.html!")]
    public void FileSecurityGuard_BuildSafeTempFilePath_RefusesDangerousSanitizedExtensions(string key)
    {
        var root = Path.Combine(Path.GetTempPath(), $"s3desk-c1-{Guid.NewGuid():N}");
        Assert.Throws<UnauthorizedAccessException>(() => FileSecurityGuard.BuildSafeTempFilePath(root, key));
    }

    [Fact]
    public void FileSecurityGuard_Gate2_BlocksPaddedHtmlAndBomShebang()
    {
        // Padded HTML beyond 256 bytes (previously bypassed 256-byte probe!)
        var paddedHtml = Encoding.UTF8.GetBytes(new string(' ', 400) + "<!-- comment --><html><script>alert(1)</script></html>");
        var htmlResult = FileSecurityGuard.ValidatePayloadForExternalOpen("reports/fake.docx", paddedHtml);
        Assert.False(htmlResult.IsAllowed);
        Assert.Equal(DetectedPayloadKind.HtmlOrSvg, htmlResult.DetectedKind);

        // UTF-8 BOM followed by shebang
        var bomShebang = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.ASCII.GetBytes("#!/bin/sh\nrm -rf /")).ToArray();
        var shResult = FileSecurityGuard.ValidatePayloadForExternalOpen("reports/notes.docx", bomShebang);
        Assert.False(shResult.IsAllowed);
        Assert.Equal(DetectedPayloadKind.ScriptShebang, shResult.DetectedKind);
    }

    [Fact]
    public async Task SecureTempFileManager_BlocksMasqueradeBeforeTouchingDisk_AndPreservesLiveSiblingSession()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"s3desk-c1-mgr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(baseDir);

        try
        {
            var logger = new ActivityLogger();
            await using var mgr1 = new SecureTempFileManager(logger, baseDir);
            await using var mgr2 = new SecureTempFileManager(logger, baseDir);

            // Second live instance calling CleanupStaleSessions must NOT delete mgr1's active SessionDirectory!
            mgr2.CleanupStaleSessions();
            Assert.True(Directory.Exists(mgr1.SessionDirectory));

            // Masqueraded PE executable under ".pdf" extension must be blocked in RAM before writing ANY file to disk
            var profile = new AccountProfile { DisplayName = "Mock", Alias = "mock" };
            var peBytes = new byte[1024];
            peBytes[0] = (byte)'M';
            peBytes[1] = (byte)'Z';
            var session = new SinglePayloadMockSession(profile, peBytes);

            await Assert.ThrowsAsync<SecurityException>(() =>
                mgr1.StageObjectForExternalOpenAsync(
                    session,
                    new ObjectAddress(profile.Id, "bkt", "invoice.pdf"),
                    new ViewerAndSecuritySettings { RequireMagicByteVerification = true }));

            var filesExcludingLock = Directory.GetFiles(mgr1.SessionDirectory)
                .Where(f => !Path.GetFileName(f).Equals(".session.lock", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Empty(filesExcludingLock);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void MasterPasswordManager_RejectsTruncatedOrInvalidLengthHashes()
    {
        var (salt, hash) = MasterPasswordManager.HashPassword("SuperSecret#2026");
        Assert.True(MasterPasswordManager.VerifyPassword("SuperSecret#2026", salt, hash));
        Assert.False(MasterPasswordManager.VerifyPassword("WrongPass", salt, hash));

        // 1-byte truncated expected hash must ALWAYS fail
        var shortHash = Convert.ToBase64String(new byte[] { 0x42 });
        Assert.False(MasterPasswordManager.VerifyPassword("SuperSecret#2026", salt, shortHash));

        // 4-byte truncated salt must ALWAYS fail
        var shortSalt = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        Assert.False(MasterPasswordManager.VerifyPassword("SuperSecret#2026", shortSalt, hash));
    }

    [Fact]
    public async Task ClientSideCryptoEngine_DetectsAndRestoresAwsPrefixedXAmzMetaHeaders()
    {
        var original = Encoding.UTF8.GetBytes("Confidential S3Desk payload tested with real AWSSDK x-amz-meta- headers!");
        var key = ClientSideCryptoEngine.ParseAes256Key(ClientSideCryptoEngine.GenerateRandomAes256KeyBase64());

        using var plainIn = new MemoryStream(original);
        using var cipherOut = new MemoryStream();
        var rawMeta = await ClientSideCryptoEngine.TransformForUploadAsync(
            plainIn, cipherOut, encrypt: true, key, ClientSideCompressionMode.GZip, ClientCompressionStrength.Fastest);

        // Simulate AWSSDK.S3 4.0.0 MetadataCollection returning "x-amz-meta-" prefixed keys
        var awsPrefixedMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in rawMeta)
        {
            awsPrefixedMeta["x-amz-meta-" + k] = v;
        }

        Assert.True(ClientSideCryptoEngine.RequiresClientRestore(awsPrefixedMeta));
        Assert.True(ClientSideCryptoEngine.IsClientSideEncrypted(awsPrefixedMeta));

        cipherOut.Position = 0;
        using var restoredOut = new MemoryStream();
        await ClientSideCryptoEngine.RestoreAfterDownloadAsync(cipherOut, restoredOut, awsPrefixedMeta, key);
        Assert.Equal(original, restoredOut.ToArray());
    }

    [Fact]
    public async Task SyncEngine_AbortsWithDirectoryNotFoundWhenLocalSourceDoesNotExist()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), $"s3desk-missing-{Guid.NewGuid():N}");
        var profile = new AccountProfile { DisplayName = "Prod", Alias = "prod" };
        var session = new SinglePayloadMockSession(profile, []);
        var logger = new ActivityLogger();
        var pool = new MinimalPool(session);
        var throttler = new BandwidthThrottler();
        await using var queue = new TransferQueueService(pool, new CrossAccountStreamCopier(throttler), throttler, logger);
        var sync = new SyncEngine(pool, queue, logger);

        var req = new SyncRequest
        {
            Source = new SyncEndpoint { Kind = SyncEndpointKind.LocalDirectory, LocalPath = missingDir },
            Destination = new SyncEndpoint
            {
                Kind = SyncEndpointKind.S3BucketPrefix,
                AccountId = profile.Id,
                AccountAlias = profile.Alias,
                BucketName = "prod-bucket",
                Prefix = string.Empty
            },
            Mode = SyncMode.OneWayMirror
        };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => sync.AnalyzeAsync(req));
    }

    [Fact]
    public void IamPolicyBuilder_RejectsWildcardAndVariableInjectionInPrefix()
    {
        Assert.Throws<ArgumentException>(() =>
            IamPolicyBuilder.BuildScopedS3BucketPolicy("my-bucket", "clients/*/secret", BucketShareAccessLevel.ReadOnly));
        Assert.Throws<ArgumentException>(() =>
            IamPolicyBuilder.BuildScopedS3BucketPolicy("my-bucket", "clients/${aws:username}", BucketShareAccessLevel.ReadOnly));
        Assert.Throws<ArgumentException>(() =>
            IamPolicyBuilder.BuildScopedS3BucketPolicy("bad*bucket", "", BucketShareAccessLevel.ReadOnly));
    }

    [Fact]
    public void WebUrlFormatter_And_BucketPolicyTemplates_PreventShellHtmlAndJsonInjection()
    {
        const string evilKey = "files/a$(whoami)`;id\".txt";
        const string evilUrl = "https://cdn.example.com/a\"$(id)?a=1&b=2";

        var curl = WebUrlFormatter.Format(evilKey, evilUrl, UrlOutputFormat.Curl, PresignedUrlMode.PresignedGet);
        Assert.DoesNotContain("$(", curl);
        Assert.DoesNotContain("`", curl);
        Assert.DoesNotContain(";", curl);

        var html = WebUrlFormatter.Format(evilKey, evilUrl, UrlOutputFormat.HtmlAnchor);
        Assert.Contains("&amp;", html);
        Assert.Contains("&quot;", html);

        // Malicious bucket/account strings must STILL produce strictly valid single-statement JSON
        var policyJson = BucketPolicyTemplates.CrossAccountReadAccess("bucket\"evil\\name", "123\"456");
        using var doc = JsonDocument.Parse(policyJson);
        Assert.Equal(1, doc.RootElement.GetProperty("Statement").GetArrayLength());
    }

    [Fact]
    public void ImageHeaderInspector_ValidatesAvifIspeAndIcoEmbeddedPngBombs()
    {
        // 1) AVIF without 'ispe' box must be rejected (no blind bypass!)
        var avifNoIspe = new byte[32];
        Encoding.ASCII.GetBytes("ftypavif").CopyTo(avifNoIspe, 4);
        Assert.False(ImageHeaderInspector.Inspect(avifNoIspe).IsSafeDimensions);

        // 2) AVIF with valid 'ispe' box 1920x1080 -> allowed
        var avifOk = BuildAvifWithIspe(1920, 1080);
        var okInfo = ImageHeaderInspector.Inspect(avifOk);
        Assert.True(okInfo.IsSafeDimensions);
        Assert.Equal(1920, okInfo.Width);
        Assert.Equal(1080, okInfo.Height);

        // 3) AVIF with decompression-bomb 'ispe' 20000x20000 -> rejected
        var avifBomb = BuildAvifWithIspe(20_000, 20_000);
        Assert.False(ImageHeaderInspector.Inspect(avifBomb).IsSafeDimensions);

        // 4) ICO wrapping a 20000x20000 PNG payload -> rejected
        var icoBomb = new byte[6 + 16 + 24];
        icoBomb[2] = 1; // ICO type
        icoBomb[4] = 1; // 1 entry
        icoBomb[6] = 32; // decoy 32x32 in ICO directory
        icoBomb[7] = 32;
        BinaryPrimitives.WriteInt32LittleEndian(icoBomb.AsSpan(6 + 8, 4), 24);  // payload size
        BinaryPrimitives.WriteInt32LittleEndian(icoBomb.AsSpan(6 + 12, 4), 22); // payload offset
        // Embedded PNG header at offset 22 with 20000x20000 IHDR
        var pngSig = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        pngSig.CopyTo(icoBomb, 22);
        BinaryPrimitives.WriteInt32BigEndian(icoBomb.AsSpan(22 + 16, 4), 20_000);
        BinaryPrimitives.WriteInt32BigEndian(icoBomb.AsSpan(22 + 20, 4), 20_000);
        Assert.False(ImageHeaderInspector.Inspect(icoBomb).IsSafeDimensions);
    }

    [Fact]
    public async Task CredentialVault_RefusesToOverwriteCorruptedKey_AndHandlesConcurrentFirstRunCreation()
    {
        var corruptedDir = Path.Combine(Path.GetTempPath(), $"s3desk-vault-corrupt-{Guid.NewGuid():N}");
        var concurrentDir = Path.Combine(Path.GetTempPath(), $"s3desk-vault-conc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(corruptedDir);
        Directory.CreateDirectory(concurrentDir);

        try
        {
            // 1) Corrupted 10-byte vault.key must throw CryptographicException and NOT overwrite the file
            var keyPath = Path.Combine(corruptedDir, "vault.key");
            var corruptedBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            await File.WriteAllBytesAsync(keyPath, corruptedBytes);

            var vaultCorrupt = new CredentialVault(corruptedDir, preferDpapi: false);
            Assert.Throws<CryptographicException>(() => vaultCorrupt.Protect("secret"));
            Assert.Equal(corruptedBytes, await File.ReadAllBytesAsync(keyPath));

            // 2) 12 concurrent vaults racing on first-run AES key creation converge on the SAME 32-byte key!
            var vaults = Enumerable.Range(0, 12).Select(_ => new CredentialVault(concurrentDir, preferDpapi: false)).ToList();
            var encrypted = await Task.WhenAll(vaults.Select((v, i) => Task.Run(() => v.Protect($"secret-{i}"))));

            // Every vault instance must decrypt EVERY ciphertext created by all sibling instances
            for (var i = 0; i < vaults.Count; i++)
            {
                Assert.Equal($"secret-{i}", vaults[0].Unprotect(encrypted[i]));
            }
        }
        finally
        {
            if (Directory.Exists(corruptedDir)) Directory.Delete(corruptedDir, recursive: true);
            if (Directory.Exists(concurrentDir)) Directory.Delete(concurrentDir, recursive: true);
        }
    }

    private static byte[] BuildAvifWithIspe(int width, int height)
    {
        var buf = new byte[48];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), 16);
        Encoding.ASCII.GetBytes("ftypavif").CopyTo(buf, 4);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(16, 4), 20);
        Encoding.ASCII.GetBytes("ispe").CopyTo(buf, 20);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(28, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(32, 4), height);
        return buf;
    }

    private sealed class MinimalPool(IS3AccountSession session) : IMultiAccountConnectionPool
    {
        public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged { add { } remove { } }
        public Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default) => Task.FromResult(session);
        public Task DisconnectAsync(Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default) => Task.CompletedTask;
        public IS3AccountSession? GetSession(Guid accountId) => accountId == session.Profile.Id ? session : null;
        public AccountConnectionState GetState(Guid accountId) => accountId == session.Profile.Id ? AccountConnectionState.Connected : AccountConnectionState.Disconnected;
        public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() => [session];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SinglePayloadMockSession(AccountProfile profile, byte[] payload) : MockS3SessionBase(profile)
    {
        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectDetailedMetadata(address, "application/octet-stream", payload.Length, "etag", DateTimeOffset.UtcNow, "STANDARD", "None", null, null, null, null, null, new Dictionary<string, string>(), new Dictionary<string, string>()));
        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectPreviewSlice(address, "application/octet-stream", payload.Length, payload[..Math.Min(maxBytes, payload.Length)], false));
        public override Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(payload, writable: false));
        public override Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default) =>
            Task.CompletedTask;
        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default) =>
            Task.CompletedTask;
        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult(keys.Count);
    }
}
