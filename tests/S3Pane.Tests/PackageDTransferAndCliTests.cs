using System.Security.Cryptography;
using System.Text;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Infrastructure.Platform;
using S3Pane.TransferEngine;
using Xunit;

namespace S3Pane.Tests;

public sealed class PackageDTransferAndCliTests
{
    [Fact]
    public async Task ChecksumCalculator_MultipartETag_FailsClosedOnCorruptedFile_AndHandlesZeroByteStreaming()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s3pane-pkgd-etag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            const int partSize = 5 * 1024 * 1024;
            var goodFile = Path.Combine(tempDir, "good.bin");
            var payload = RandomNumberGenerator.GetBytes(partSize + 1024);
            await File.WriteAllBytesAsync(goodFile, payload);

            var validETag = await ChecksumCalculator.ComputeFileMultipartETagAsync(goodFile, partSize);
            Assert.EndsWith("-2", validETag, StringComparison.Ordinal);

            var (okValid, summaryValid) = await ChecksumCalculator.VerifyLocalFileAgainstETagAsync(goodFile, validETag, partSize);
            Assert.True(okValid, summaryValid);

            // Corrupt 1 byte in part 2 — MUST fail closed (IsVerified == false)!
            payload[^1] ^= 0xFF;
            var corruptFile = Path.Combine(tempDir, "corrupt.bin");
            await File.WriteAllBytesAsync(corruptFile, payload);

            var (okCorrupt, summaryCorrupt) = await ChecksumCalculator.VerifyLocalFileAgainstETagAsync(corruptFile, validETag, partSize);
            Assert.False(okCorrupt);
            Assert.Contains("mismatch", summaryCorrupt, StringComparison.OrdinalIgnoreCase);

            // 0-byte 1-part multipart ETag
            var emptyFile = Path.Combine(tempDir, "empty.bin");
            await File.WriteAllBytesAsync(emptyFile, []);
            var emptyMpETag = await ChecksumCalculator.ComputeFileMultipartETagAsync(emptyFile, partSize);
            var expectedEmpty = ChecksumCalculator.ComputeAwsMultipartETag([Convert.ToHexStringLower(MD5.HashData([]))]);
            Assert.Equal(expectedEmpty, emptyMpETag);

            var (okEmpty, _) = await ChecksumCalculator.VerifyLocalFileAgainstETagAsync(emptyFile, emptyMpETag, partSize);
            Assert.True(okEmpty);

            // Reject non-16-byte MD5 hex inputs in ComputeAwsMultipartETag
            Assert.Throws<FormatException>(() => ChecksumCalculator.ComputeAwsMultipartETag(["abcd"]));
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
    public async Task ThrottledStream_ResetsTotalBytesOnSeek_AndChargesActualBytesReadOnly()
    {
        var data = RandomNumberGenerator.GetBytes(4096);
        using var ms = new MemoryStream(data);
        var recordingThrottler = new RecordingThrottler();
        long lastReported = 0;
        var progress = new SyncProgress<long>(v => lastReported = v);

        await using var throttled = new ThrottledStream(ms, recordingThrottler, progress, initialProgressBytes: 0, leaveOpen: true);

        // Pass 1 (simulating AWS SigV4 SHA-256 pre-hash read)
        var buf = new byte[1024];
        while (await throttled.ReadAsync(buf) > 0) { }
        Assert.Equal(4096, lastReported);

        // SDK rewinds stream before actual HTTP upload pass
        throttled.Seek(0, SeekOrigin.Begin);
        while (await throttled.ReadAsync(buf) > 0) { }

        // Final progress MUST be exact 1x file size (4096), never 2x (8192)!
        Assert.Equal(4096, lastReported);

        // Also verify small-chunk/EOF actual-byte charging (never charges requested buffer length!)
        var smallReadStream = new ChunkedReadStream(new byte[300], maxBytesPerRead: 100);
        var smallThrottler = new RecordingThrottler();
        await using var smallThrottled = new ThrottledStream(smallReadStream, smallThrottler, leaveOpen: true);
        var bigBuf = new byte[65536];
        int n;
        var total = 0;
        while ((n = await smallThrottled.ReadAsync(bigBuf)) > 0)
        {
            total += n;
        }

        Assert.Equal(300, total);
        Assert.Equal(300, smallThrottler.TotalBytesCharged);
        Assert.Equal(3, smallThrottler.CallCount);
    }

    [Fact]
    public async Task BandwidthThrottler_ReleasesWaiterPromptlyWhenLimitDisabled()
    {
        using var throttler = new BandwidthThrottler();
        throttler.UpdateSettings(new TransferSettings { EnableBandwidthLimit = true, MaxBandwidthKbps = 1 }); // 1 KB/s

        // First burst drains bucket, second forces multi-second wait
        await throttler.WaitForBudgetAsync(1024);
        var waitTask = throttler.WaitForBudgetAsync(10 * 1024).AsTask();

        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted);

        // Disabling limit should release the waiter within <= 1s (250ms slice)
        throttler.UpdateSettings(new TransferSettings { EnableBandwidthLimit = false, MaxBandwidthKbps = 0 });
        var completed = await Task.WhenAny(waitTask, Task.Delay(1500));
        Assert.Same(waitTask, completed);
        await waitTask;
    }

    [Fact]
    public async Task CrossAccountStreamCopier_DetectsPrematureEof_PreservesHeaders_AndCancelsPeerOnError()
    {
        var srcProfile = new AccountProfile { DisplayName = "Source", Alias = "src" };
        var dstProfile = new AccountProfile { DisplayName = "Dest", Alias = "dst" };

        // 1. Premature EOF MUST throw EndOfStreamException (so CrossAccountStreamMove NEVER deletes source)
        var truncatedSource = new CrossCopyMockSession(srcProfile)
        {
            ReportedContentLength = 10_000,
            StreamBytes = RandomNumberGenerator.GetBytes(2048),
            MaxBytesPerRead = 512
        };
        var destSession = new CrossCopyMockSession(dstProfile);
        var throttler = new RecordingThrottler();
        var copier = new CrossAccountStreamCopier(throttler);

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            copier.CopyDirectAsync(
                truncatedSource,
                new ObjectAddress(srcProfile.Id, "b1", "file.bin"),
                destSession,
                new ObjectAddress(dstProfile.Id, "b2", "file.bin")));

        // 2. Complete copy preserves CacheControl / ContentDisposition / ContentEncoding & charges exact bytesRead
        var payload = RandomNumberGenerator.GetBytes(3500);
        var headerSource = new CrossCopyMockSession(srcProfile)
        {
            ReportedContentLength = payload.Length,
            StreamBytes = payload,
            MaxBytesPerRead = 500, // simulates small TLS records
            CacheControl = "public, max-age=3600",
            ContentDisposition = "inline",
            ContentEncoding = "gzip"
        };
        var headerDest = new CrossCopyMockSession(dstProfile);
        var exactThrottler = new RecordingThrottler();
        var exactCopier = new CrossAccountStreamCopier(exactThrottler);

        await exactCopier.CopyDirectAsync(
            headerSource,
            new ObjectAddress(srcProfile.Id, "b1", "asset.js.gz"),
            headerDest,
            new ObjectAddress(dstProfile.Id, "b2", "asset.js.gz"));

        Assert.Equal(payload, headerDest.CapturedUploadedBytes);
        Assert.Equal("public, max-age=3600", headerDest.CapturedSecurityOptions?.CacheControl);
        Assert.Equal("inline", headerDest.CapturedSecurityOptions?.ContentDisposition);
        Assert.Equal("gzip", headerDest.CapturedSecurityOptions?.ContentEncoding);
        // Must have charged exact 3500 bytes, NOT 128 KB * 7!
        Assert.Equal(payload.Length, exactThrottler.TotalBytesCharged);

        // 3. Destination upload failure cancels source reader immediately (no deadlock!)
        var blockingSource = new CrossCopyMockSession(srcProfile)
        {
            ReportedContentLength = 100_000,
            BlockUntilCancelled = true
        };
        var failingDest = new CrossCopyMockSession(dstProfile)
        {
            FailUploadWith = new InvalidOperationException("Destination access denied")
        };

        var copyTask = exactCopier.CopyDirectAsync(
            blockingSource,
            new ObjectAddress(srcProfile.Id, "b1", "big.bin"),
            failingDest,
            new ObjectAddress(dstProfile.Id, "b2", "big.bin"));

        var finished = await Task.WhenAny(copyTask, Task.Delay(2000));
        Assert.Same(copyTask, finished);
        await Assert.ThrowsAsync<InvalidOperationException>(() => copyTask);
    }

    [Fact]
    public void TransferFilterEngine_HandlesLeadingSlash_ZeroDirDoubleStar_QuestionMark_AndFailClosedInvalidExclude()
    {
        // Leading '/' patterns match normalized relative paths
        Assert.False(TransferFilterEngine.ShouldInclude(".env", null, "/.env"));
        Assert.False(TransferFilterEngine.ShouldInclude(".git/config", null, "/.git/**"));
        Assert.True(TransferFilterEngine.ShouldInclude("src/app.cs", null, "/.git/**"));

        // "**/" matches zero or more directories
        Assert.False(TransferFilterEngine.ShouldInclude("secret.key", null, "**/*.key"));
        Assert.False(TransferFilterEngine.ShouldInclude("a/b/secret.key", null, "**/*.key"));
        Assert.True(TransferFilterEngine.ShouldInclude("src/test.cs", "src/**/test.cs", null));
        Assert.True(TransferFilterEngine.ShouldInclude("src/sub/deep/test.cs", "src/**/test.cs", null));

        // '?' matches single non-slash character only
        Assert.True(TransferFilterEngine.ShouldInclude("a1b.txt", "a?b.txt", null));
        Assert.False(TransferFilterEngine.ShouldInclude("a/b.txt", "a?b.txt", null));

        // Invalid regex in excludePatterns fails CLOSED (returns false, never leaks secret!)
        Assert.False(TransferFilterEngine.ShouldInclude("secrets.env", null, "re:[unclosed-group"));
        // Invalid regex in includePatterns does not include unmatched files
        Assert.False(TransferFilterEngine.ShouldInclude("secrets.env", "re:[unclosed-group", null));
    }

    [Fact]
    public void CliTerminalLauncher_ResolvesPortableAndDevLayouts_AndGeneratesInjectionSafeScripts()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"s3pane-cli-launcher-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Portable layout: s3pane-cli sits directly in appBaseDirectory
            var portableDir = Path.Combine(tempRoot, "portable");
            Directory.CreateDirectory(portableDir);
            File.WriteAllText(Path.Combine(portableDir, "s3pane-cli.exe"), string.Empty);
            File.WriteAllText(Path.Combine(portableDir, "s3pane-cli"), string.Empty);

            Assert.Equal(portableDir, CliTerminalLauncher.ResolveCliDirectory(portableDir, isWindows: true));
            Assert.Equal(portableDir, CliTerminalLauncher.ResolveCliDirectory(portableDir, isWindows: false));

            // 2. Developer dotnet-run layout: src/S3Pane.App/bin/Debug/net10.0 -> finds sibling src/S3Pane.Cli/bin/Debug/net10.0
            var devAppBin = Path.Combine(tempRoot, "repo", "src", "S3Pane.App", "bin", "Debug", "net10.0");
            var devCliBin = Path.Combine(tempRoot, "repo", "src", "S3Pane.Cli", "bin", "Debug", "net10.0");
            Directory.CreateDirectory(devAppBin);
            Directory.CreateDirectory(devCliBin);
            File.WriteAllText(Path.Combine(devCliBin, "s3pane-cli.exe"), string.Empty);
            File.WriteAllText(Path.Combine(devCliBin, "s3pane-cli"), string.Empty);

            Assert.Equal(devCliBin, CliTerminalLauncher.ResolveCliDirectory(devAppBin, isWindows: true));
            Assert.Equal(devCliBin, CliTerminalLauncher.ResolveCliDirectory(devAppBin, isWindows: false));

            // 3. PowerShell bootstrap escapes single quotes safely and encodes as UTF-16LE Base64
            var trickyDir = @"C:\Users\O'Brien\Apps\S3Pane (Portable)";
            var psScript = CliTerminalLauncher.BuildPowerShellBootstrapScript(trickyDir, "s3://prod/my'bucket/\r\ninjected");
            Assert.Contains(@"C:\Users\O''Brien\Apps\S3Pane (Portable)", psScript, StringComparison.Ordinal);
            Assert.Contains("s3://prod/my''bucket/injected", psScript, StringComparison.Ordinal);
            Assert.DoesNotContain("\r\ninjected", psScript, StringComparison.Ordinal);

            var encoded = CliTerminalLauncher.EncodePowerShellCommand(psScript);
            var decoded = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
            Assert.Equal(psScript, decoded);

            // 4. POSIX bootstrap (macOS / Linux) escapes single quotes safely and uses interactive shell exec
            var unixDir = "/home/o'brien/S3Pane Portable";
            var macScript = CliTerminalLauncher.BuildUnixBootstrapScript(unixDir, "/home/o'brien", isMacOs: true, "s3://prod/bkt/");
            Assert.Contains("export PATH='/home/o'\\''brien/S3Pane Portable':\"$PATH\"", macScript, StringComparison.Ordinal);
            Assert.Contains("exec \"${SHELL:-/bin/zsh}\" -i", macScript, StringComparison.Ordinal);

            var linuxScript = CliTerminalLauncher.BuildUnixBootstrapScript(unixDir, "/home/o'brien", isMacOs: false);
            Assert.Contains("exec \"${SHELL:-/bin/bash}\" -i", linuxScript, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore cleanup lock */ }
            }
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class RecordingThrottler : IBandwidthThrottler
    {
        private long _totalBytes;
        private int _calls;

        public long TotalBytesCharged => Volatile.Read(ref _totalBytes);
        public int CallCount => Volatile.Read(ref _calls);
        public TransferSettings CurrentSettings => new();
        public void UpdateSettings(TransferSettings settings) { }

        public ValueTask WaitForBudgetAsync(int bytesRequested, CancellationToken ct = default)
        {
            Interlocked.Add(ref _totalBytes, bytesRequested);
            Interlocked.Increment(ref _calls);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length) return 0;
            var n = Math.Min(Math.Min(count, maxBytesPerRead), data.Length - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= data.Length) return ValueTask.FromResult(0);
            var n = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), data.Length - _pos);
            data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 100_000;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class CrossCopyMockSession(AccountProfile profile) : MockS3SessionBase(profile)
    {
        public long ReportedContentLength { get; set; }
        public byte[] StreamBytes { get; set; } = [];
        public int MaxBytesPerRead { get; set; } = 65536;
        public bool BlockUntilCancelled { get; set; }
        public string? CacheControl { get; set; }
        public string? ContentDisposition { get; set; }
        public string? ContentEncoding { get; set; }
        public Exception? FailUploadWith { get; set; }

        public byte[]? CapturedUploadedBytes { get; private set; }
        public UploadSecurityOptions? CapturedSecurityOptions { get; private set; }

        public override Task<ObjectDetailedMetadata> GetObjectMetadataAsync(
            ObjectAddress address, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectDetailedMetadata(
                Address: address,
                ContentType: "application/octet-stream",
                ContentLength: ReportedContentLength,
                ETag: "etag",
                LastModifiedUtc: DateTimeOffset.UtcNow,
                StorageClass: "STANDARD",
                ServerSideEncryption: "None",
                VersionId: null,
                CacheControl: CacheControl,
                ContentDisposition: ContentDisposition,
                ContentEncoding: ContentEncoding,
                Expires: null,
                Headers: new Dictionary<string, string>(),
                UserMetadata: new Dictionary<string, string>()));

        public override Task<Stream> OpenReadStreamAsync(
            ObjectAddress address, bool requesterPays = false, CancellationToken ct = default)
        {
            Stream stream = BlockUntilCancelled
                ? new BlockingReadStream()
                : new ChunkedReadStream(StreamBytes, MaxBytesPerRead);
            return Task.FromResult(stream);
        }

        public override async Task UploadStreamAsync(
            string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            if (FailUploadWith is not null) throw FailUploadWith;
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            CapturedUploadedBytes = ms.ToArray();
        }

        public override async Task UploadStreamWithSecurityAsync(
            string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null,
            IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null,
            IProgress<long>? progress = null, CancellationToken ct = default)
        {
            if (FailUploadWith is not null) throw FailUploadWith;
            CapturedSecurityOptions = securityOptions;
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            CapturedUploadedBytes = ms.ToArray();
        }

        public override Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult(0);

        public override Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default) =>
            Task.FromResult(new ObjectPreviewSlice(address, "application/octet-stream", 0, [], false));

        public override Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
