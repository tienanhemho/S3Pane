using System.Security;
using System.Text;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;

namespace S3Desk.Infrastructure.Security;

/// <summary>
/// Stages untrusted S3 objects into an isolated per-session temporary directory with:
/// - Path traversal elimination and randomized filenames
/// - Hard download size ceiling
/// - Magic-byte anti-masquerading verification (blocks disguised EXE/ELF/Mach-O/LNK/Shebang/HTML/SVG)
/// - Windows NTFS Mark-of-the-Web (Zone.Identifier, ZoneId=3) so SmartScreen &amp; Office Protected View activate
/// - Read-only / non-executable permissions and automatic cleanup on startup &amp; app shutdown
/// </summary>
public sealed class SecureTempFileManager : ISecureTempFileManager
{
    private const string SessionLockExtension = ".lock";
    private const int PreDiskMagicProbeBytes = 4096;

    private readonly string _tempOpenRoot;
    private readonly string _sessionLockPath;
    private readonly IActivityLogger _logger;
    private FileStream? _sessionLockStream;
    private bool _disposed;

    public string SessionDirectory { get; }

    public SecureTempFileManager(IActivityLogger logger, string? appDataDirectory = null)
    {
        _logger = logger;
        var baseDir = appDataDirectory ?? AppDataPathProvider.GetAppDataDirectory();
        _tempOpenRoot = Path.Combine(baseDir, "temp-open");
        Directory.CreateDirectory(_tempOpenRoot);
        RestrictDirectoryPermissions(_tempOpenRoot);

        var sessionId = $"s-{Guid.NewGuid():N}";
        SessionDirectory = Path.Combine(_tempOpenRoot, sessionId);
        _sessionLockPath = Path.Combine(_tempOpenRoot, sessionId + SessionLockExtension);
        Directory.CreateDirectory(SessionDirectory);
        RestrictDirectoryPermissions(SessionDirectory);
        AcquireSessionLock();
    }

    public void CleanupStaleSessions()
    {
        if (!Directory.Exists(_tempOpenRoot))
        {
            return;
        }

        var currentFull = Path.GetFullPath(SessionDirectory);
        foreach (var dir in Directory.EnumerateDirectories(_tempOpenRoot))
        {
            var fullDir = Path.GetFullPath(dir);
            if (fullDir.Equals(currentFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Never delete a session directory actively held by another running S3Desk instance
            if (IsSessionDirectoryActive(fullDir))
            {
                continue;
            }

            TryDeleteDirectoryForce(fullDir);
            TryDeleteFileForce(fullDir + SessionLockExtension);
        }

        // Also sweep orphaned stale .lock files whose directories are gone
        foreach (var lockFile in Directory.EnumerateFiles(_tempOpenRoot, "*" + SessionLockExtension))
        {
            if (Path.GetFullPath(lockFile).Equals(Path.GetFullPath(_sessionLockPath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDeleteFileForce(lockFile);
        }
    }

    public async Task<string> StageObjectForExternalOpenAsync(
        IS3AccountSession session,
        ObjectAddress address,
        ViewerAndSecuritySettings settings,
        bool requesterPays = false,
        IProgress<long>? progress = null,
        CancellationToken ct = default,
        bool allowSafeInAppExternal = false)
    {
        var assessment = FileSecurityGuard.AssessObject(address.Key);
        var permitted = assessment.CanOpenExternally ||
                        (allowSafeInAppExternal && assessment.Tier == FileRiskTier.SafeInApp && !assessment.HasBidiSpoofing && !assessment.HasDoubleExtensionSpoofing);
        if (!permitted)
        {
            var reason = assessment.Warnings.Count > 0
                ? string.Join(" ", assessment.Warnings)
                : $"File extension '{assessment.EffectiveExtension}' is not permitted for external launch (Tier: {assessment.Tier}).";
            _logger.LogWarning(session.Profile.Id, session.Profile.DisplayName, "Security:OpenBlocked",
                reason, bucket: address.BucketName, key: address.Key);
            throw new SecurityException(reason);
        }

        Directory.CreateDirectory(SessionDirectory);
        RestrictDirectoryPermissions(SessionDirectory);

        string stagedPath;
        try
        {
            stagedPath = FileSecurityGuard.BuildSafeTempFilePath(SessionDirectory, address.Key);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(session.Profile.Id, session.Profile.DisplayName, "Security:OpenBlocked",
                ex.Message, bucket: address.BucketName, key: address.Key);
            throw new SecurityException(ex.Message, ex);
        }

        // Defense-in-depth: re-assess the exact post-sanitization filename before writing anything to disk
        var stagedAssessment = FileSecurityGuard.AssessObject(Path.GetFileName(stagedPath));
        var stagedPermitted = stagedAssessment.CanOpenExternally ||
                              (allowSafeInAppExternal && stagedAssessment.Tier == FileRiskTier.SafeInApp && !stagedAssessment.HasBidiSpoofing && !stagedAssessment.HasDoubleExtensionSpoofing);
        if (!stagedPermitted)
        {
            var msg = $"SECURITY BLOCK: Post-sanitization filename '{Path.GetFileName(stagedPath)}' is not permitted for external launch (Tier: {stagedAssessment.Tier}).";
            _logger.LogWarning(session.Profile.Id, session.Profile.DisplayName, "Security:OpenBlocked",
                msg, bucket: address.BucketName, key: address.Key);
            throw new SecurityException(msg);
        }

        var maxBytes = settings.MaxExternalOpenFileBytes;
        var headerProbe = new byte[PreDiskMagicProbeBytes];
        var headerCapturedCount = 0;
        long totalRead = 0;
        var fileCreated = false;

        try
        {
            await using var remote = await session.OpenReadStreamAsync(address, requesterPays, ct);

            // Read initial magic-byte probe in RAM FIRST so disguised executables/scripts/HTML NEVER even touch disk!
            while (headerCapturedCount < headerProbe.Length)
            {
                var read = await remote.ReadAsync(headerProbe.AsMemory(headerCapturedCount, headerProbe.Length - headerCapturedCount), ct);
                if (read == 0)
                {
                    break;
                }

                headerCapturedCount += read;
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new SecurityException(
                        $"Blocked staging '{address.Key}': size exceeded maximum external open limit ({settings.MaxExternalOpenFileMb} MB). Use Download instead.");
                }
            }

            if (settings.RequireMagicByteVerification)
            {
                var validation = FileSecurityGuard.ValidatePayloadForExternalOpen(
                    address.Key,
                    headerProbe.AsSpan(0, headerCapturedCount),
                    allowSafeInAppExternal);

                if (!validation.IsAllowed)
                {
                    var msg = validation.RejectionReason ?? "Magic-byte signature verification failed.";
                    _logger.LogWarning(session.Profile.Id, session.Profile.DisplayName, "Security:BlockedMasquerade",
                        msg, bucket: address.BucketName, key: address.Key);
                    throw new SecurityException(msg);
                }
            }

            await using (var fs = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
            {
                fileCreated = true;
                if (headerCapturedCount > 0)
                {
                    await fs.WriteAsync(headerProbe.AsMemory(0, headerCapturedCount), ct);
                    progress?.Report(totalRead);
                }

                var buffer = new byte[65_536];
                while (true)
                {
                    var read = await remote.ReadAsync(buffer.AsMemory(), ct);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        throw new SecurityException(
                            $"Blocked staging '{address.Key}': size exceeded maximum external open limit ({settings.MaxExternalOpenFileMb} MB). Use Download instead.");
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report(totalRead);
                }

                await fs.FlushAsync(ct);
            }

            // Gate 3: Windows Mark-of-the-Web (NTFS Zone.Identifier = Internet Zone 3)
            var motwApplied = false;
            if (settings.WriteMarkOfTheWeb && OperatingSystem.IsWindows())
            {
                motwApplied = TryWriteWindowsMarkOfTheWeb(stagedPath, session.Profile.Alias, address.BucketName, address.Key);
            }

            // Gate 4: Read-only & zero-execute file permissions
            ApplyReadOnlyNonExecutablePermissions(stagedPath);

            var motwLabel = !OperatingSystem.IsWindows() || !settings.WriteMarkOfTheWeb
                ? "N/A"
                : motwApplied ? "Zone3" : "Unavailable";

            _logger.LogSuccess(session.Profile.Id, session.Profile.DisplayName, "Security:StagedExternalOpen",
                $"Staged read-only temp copy ({S3PathHelper.FormatByteSize(totalRead)}, MoTW={motwLabel}).",
                bucket: address.BucketName, key: address.Key);

            return stagedPath;
        }
        catch
        {
            if (fileCreated)
            {
                TryDeleteFileForce(stagedPath);
            }

            throw;
        }
    }

    private bool TryWriteWindowsMarkOfTheWeb(string filePath, string accountAlias, string bucketName, string key)
    {
        try
        {
            var safeAlias = SanitizeIniLine(accountAlias);
            var safeBucket = SanitizeIniLine(bucketName);
            var safeKey = SanitizeIniLine(key);
            var zoneContent = $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=s3://{safeAlias}/{safeBucket}/{safeKey}\r\n";
            var adsPath = $"{filePath}:Zone.Identifier";
            File.WriteAllText(adsPath, zoneContent, Encoding.ASCII);
            return true;
        }
        catch (Exception ex)
        {
            // Non-NTFS volumes (e.g., exFAT/FAT32) do not support NTFS Alternate Data Streams
            _logger.LogWarning(null, "Security", "Security:MoTW", $"Could not attach Zone.Identifier ADS (filesystem may not be NTFS): {ex.Message}");
            return false;
        }
    }

    private static string SanitizeIniLine(string value) =>
        (value ?? string.Empty).Replace('\r', '_').Replace('\n', '_').Replace('\0', '_');

    private void AcquireSessionLock()
    {
        try
        {
            _sessionLockStream = new FileStream(_sessionLockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var pidBytes = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            _sessionLockStream.Write(pidBytes);
            _sessionLockStream.Flush();
        }
        catch
        {
            // Best-effort multi-instance guard
        }
    }

    private static bool IsSessionDirectoryActive(string directoryPath)
    {
        var lockPath = directoryPath + SessionLockExtension;
        if (!File.Exists(lockPath))
        {
            return false;
        }

        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false; // Lock acquired -> previous instance already exited
        }
        catch (IOException)
        {
            return true; // Locked by another live S3Desk process
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyReadOnlyNonExecutablePermissions(string filePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(filePath, File.GetAttributes(filePath) | FileAttributes.ReadOnly);
            }
            else
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead);
            }
        }
        catch
        {
            // Best-effort hardening
        }
    }

    private static void RestrictDirectoryPermissions(string directoryPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(directoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best-effort Unix 0700 restriction
            }
        }
    }

    private static void TryDeleteFileForce(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
                else
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                File.Delete(path);
            }
        }
        catch
        {
            // File may still be locked by an external viewer; CleanupStaleSessions will sweep it on next launch
        }
    }

    private static void TryDeleteDirectoryForce(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                TryDeleteFileForce(file);
            }

            Directory.Delete(directoryPath, recursive: true);
        }
        catch
        {
            // Ignore locked files; next startup sweep will remove them
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            try
            {
                _sessionLockStream?.Dispose();
                _sessionLockStream = null;
            }
            catch
            {
                // Best-effort lock release
            }

            TryDeleteDirectoryForce(SessionDirectory);
            TryDeleteFileForce(_sessionLockPath);
        }

        return ValueTask.CompletedTask;
    }
}
