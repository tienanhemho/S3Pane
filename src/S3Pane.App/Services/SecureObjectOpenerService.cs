using System.Diagnostics;
using System.Security;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.Services;

/// <summary>
/// Orchestrates S3Pane's 6-Gate Security-First Click-to-Open flow:
/// - Tier 0 (Raster Image / Safe Text / Code): Opens inside Zero-Disk In-App Lightbox Viewer
/// - Tier 2 (SVG / HTML / Macro / ISO): Opens as safe Read-Only Source inside In-App Viewer (no scripts/macros)
/// - Tier 3 (Executable / OS Script / LNK): Strictly blocks OS shell launch; offers safe In-App Hex/Source inspection
/// - Tier 1 (PDF / Office / Media / Archive): Enforces policy, size cap, explicit confirmation,
///   isolated temp vault, magic-byte verification, Windows Mark-of-the-Web (ZoneId=3), and Read-Only permissions.
/// </summary>
public sealed class SecureObjectOpenerService
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ISecureTempFileManager _tempManager;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IActivityLogger _logger;
    private readonly IDialogService _dialogs;

    public SecureObjectOpenerService(
        IMultiAccountConnectionPool pool,
        ISecureTempFileManager tempManager,
        ISettingsRepository settingsRepository,
        IActivityLogger logger,
        IDialogService dialogs)
    {
        _pool = pool;
        _tempManager = tempManager;
        _settingsRepository = settingsRepository;
        _logger = logger;
        _dialogs = dialogs;
    }

    public async Task<string> OpenObjectAsync(
        AccountProfile account,
        S3ObjectItem item,
        IReadOnlyList<S3ObjectItem> siblingItems,
        bool requesterPays,
        bool forceExternal = false,
        Action<S3ObjectItem>? onRequestDownload = null,
        CancellationToken ct = default)
    {
        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            await _dialogs.ShowMessageAsync("Account Disconnected", $"Connect '{account.DisplayName}' before opening objects.");
            return "Account disconnected.";
        }

        var settings = await _settingsRepository.LoadViewerSecuritySettingsAsync(ct);
        var assessment = FileSecurityGuard.AssessObject(item.Key, item.SizeBytes);

        // Local PC files already live on the user's disk:
        // - Double-clicking SafeInApp (raster images, text, code) still opens fast In-App Lightbox unless forceExternal
        // - Opening externally (or double-clicking PDFs, Office docs, media, etc.) launches the real local file directly with OS default app
        if (account.IsLocalFileSystem)
        {
            var localPath = LocalFileSystemPathHelper.ToLocalPath(item.BucketName, item.Key);
            if (!File.Exists(localPath))
            {
                await _dialogs.ShowMessageAsync("File Not Found", $"Local file no longer exists:\n{localPath}");
                return $"Local file not found: '{item.Name}'.";
            }

            if (!forceExternal && assessment.Tier == FileRiskTier.SafeInApp && settings.FileOpenPolicy != ExternalOpenPolicy.PromptAllExternal)
            {
                await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
                return $"Opened local file '{item.Name}' in In-App Viewer.";
            }

            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = localPath,
                    UseShellExecute = true
                });

                _logger.LogSuccess(account.Id, account.DisplayName, "Local:OpenExternal",
                    $"Opened local file '{localPath}' with OS default application.",
                    bucket: item.BucketName, key: item.Key);

                return $"Opened '{item.Name}' with OS default application.";
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync("Open Failed", $"Could not open '{localPath}': {ex.Message}");
                return $"Failed to open '{item.Name}': {ex.Message}";
            }
        }

        // Tier 3 (Executables & OS Scripts): NEVER launch via OS shell
        if (assessment.Tier == FileRiskTier.ExecutableBlocked)
        {
            var reason = string.Join(Environment.NewLine, assessment.Warnings);
            _logger.LogWarning(account.Id, account.DisplayName, "Security:OpenBlocked",
                $"Blocked OS launch for Tier 3 object '{item.Key}' ({assessment.EffectiveExtension}).",
                bucket: item.BucketName, key: item.Key);

            if (forceExternal)
            {
                await _dialogs.ShowMessageAsync(
                    "⛔ Blocked for Your Security",
                    $"S3Pane strictly blocks opening executable or script files directly from cloud storage:\n\n" +
                    $"Object: [{account.Alias}] {item.BucketName}/{item.Key}\n" +
                    $"Risk: Tier 3 — Executable / Script ({assessment.EffectiveExtension})\n\n" +
                    $"{reason}\n\n" +
                    "Use 'Quick Look (In-App Safe)' to inspect source/hex safely, or 'Download...' to save explicitly.");
                return $"Blocked external execution of '{item.Name}'.";
            }

            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened '{item.Name}' in safe read-only In-App Viewer (OS launch blocked).";
        }

        // Spoofing detected (Bidi/RLO or Double Extension) -> Never allow external open
        if (assessment.HasBidiSpoofing || assessment.HasDoubleExtensionSpoofing)
        {
            var warnText = string.Join(Environment.NewLine, assessment.Warnings);
            _logger.LogWarning(account.Id, account.DisplayName, "Security:SpoofingDetected",
                warnText, bucket: item.BucketName, key: item.Key);

            if (forceExternal)
            {
                await _dialogs.ShowMessageAsync(
                    "⚠ Filename Spoofing Detected — External Open Blocked",
                    $"Object: [{account.Alias}] {item.BucketName}/{item.Key}\n\n{warnText}\n\n" +
                    "External OS opening is disabled for spoofed filenames. Inspect safely inside S3Pane instead.");
                return $"Blocked external open for spoofed filename '{item.Name}'.";
            }

            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened spoofed filename '{item.Name}' inside safe In-App Viewer.";
        }

        // Tier 2 (Active Web / Macro / Disk Images): Default to In-App Safe Source; block OS launch
        if (assessment.Tier == FileRiskTier.ActiveContentRestricted)
        {
            if (forceExternal)
            {
                var warnText = string.Join(Environment.NewLine, assessment.Warnings);
                _logger.LogWarning(account.Id, account.DisplayName, "Security:ActiveContentBlocked",
                    warnText, bucket: item.BucketName, key: item.Key);

                await _dialogs.ShowMessageAsync(
                    "⚠ Active Content Restricted",
                    $"Object: [{account.Alias}] {item.BucketName}/{item.Key}\n" +
                    $"Type: Tier 2 — Active Web / Macro / Image Container ({assessment.EffectiveExtension})\n\n" +
                    $"{warnText}\n\n" +
                    "To protect against XSS, SSRF, macro execution, and NTLM credential leaks, S3Pane does not shell-launch active content directly. " +
                    "Inspect source safely in-app, or use 'Download...' if you trust this file.");
                return $"Restricted active content '{item.Name}' from direct external open.";
            }

            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened '{item.Name}' in safe Read-Only Source Viewer (scripts disabled).";
        }

        // Tier 0 (Safe Raster Images & Text/Code): Prefer Zero-Disk In-App Lightbox unless user chose PromptAllExternal or forced external
        var allowSafeExternal = forceExternal || settings.FileOpenPolicy == ExternalOpenPolicy.PromptAllExternal;
        if (assessment.Tier == FileRiskTier.SafeInApp && !allowSafeExternal)
        {
            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened '{item.Name}' in Zero-Disk In-App Viewer.";
        }

        // Respect InAppOnly strict policy on double-click
        if (settings.FileOpenPolicy == ExternalOpenPolicy.InAppOnly && !forceExternal)
        {
            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened '{item.Name}' in In-App Viewer (In-App Only security policy active).";
        }

        // External open path (Allowlisted Tier 1 Document/Media/Archive, or explicit external open of Tier 0)
        if (!assessment.CanOpenExternally && !(allowSafeExternal && assessment.Tier == FileRiskTier.SafeInApp))
        {
            if (forceExternal)
            {
                await _dialogs.ShowMessageAsync(
                    "⚠ Unlisted Extension — External Open Blocked",
                    $"Object: [{account.Alias}] {item.BucketName}/{item.Key}\n" +
                    $"Extension: {(string.IsNullOrEmpty(assessment.EffectiveExtension) ? "(none)" : assessment.EffectiveExtension)}\n\n" +
                    "Only explicitly allowlisted safe document/media/archive formats can be launched externally. Inspect safely in S3Pane's In-App Viewer or Download explicitly.");
                return $"Blocked external open for unlisted extension '{item.Name}'.";
            }

            await _dialogs.ShowInAppLightboxAsync(account, item, siblingItems, requesterPays, onRequestDownload);
            return $"Opened '{item.Name}' inside In-App Viewer.";
        }

        // Check Glacier / Deep Archive (inspect HeadObject restore expiration so restored Glacier objects CAN be opened!)
        if (FileSecurityGuard.IsGlacierArchivedStorageClass(item.StorageClass, skipGlacierIr: false))
        {
            var isRestored = false;
            try
            {
                var head = await session.GetObjectMetadataAsync(item.Address, requesterPays, ct);
                isRestored = !head.RestoreInProgress &&
                             head.RestoreExpiryUtc is DateTimeOffset exp &&
                             exp > DateTimeOffset.UtcNow;
            }
            catch
            {
                // Fall back to archived warning if HeadObject fails
            }

            if (!isRestored)
            {
                await _dialogs.ShowMessageAsync(
                    "Object Archived in Glacier",
                    $"'{item.Key}' is in storage class '{item.StorageClass}'. Initiate a Glacier Restore (and wait until restore completes) before opening.");
                return $"Cannot open archived Glacier object '{item.Name}'.";
            }
        }

        // Size limit check
        if (item.SizeBytes > settings.MaxExternalOpenFileBytes)
        {
            await _dialogs.ShowMessageAsync(
                "File Exceeds Quick-Open Limit",
                $"'{item.Name}' is {S3PathHelper.FormatByteSize(item.SizeBytes)}, which exceeds the external quick-open cap ({settings.MaxExternalOpenFileMb} MB).\n\n" +
                "Use 'Download...' (Resumable Transfer Queue) to save large files safely.");
            return $"'{item.Name}' exceeds {settings.MaxExternalOpenFileMb} MB external open cap.";
        }

        // Gate 5: Explicit Security Confirmation Prompt
        var motwLabel = OperatingSystem.IsWindows() && settings.WriteMarkOfTheWeb
            ? "Windows Mark-of-the-Web (ZoneId=3 / Internet Zone) + Read-Only"
            : "Read-Only (Non-Executable 0400)";
        var magicLine = settings.RequireMagicByteVerification
            ? "• Magic-byte anti-masquerading verification before writing to disk\n"
            : "• Magic-byte verification: Disabled in Options\n";

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Open Cloud Object Externally (Sandboxed Temp)?",
            $"Account: {account.DisplayName} [{account.Alias}]\n" +
            $"Object: {item.BucketName}/{item.Key}\n" +
            $"Size: {S3PathHelper.FormatByteSize(item.SizeBytes)}  |  Extension: {(string.IsNullOrEmpty(assessment.EffectiveExtension) ? "(none)" : assessment.EffectiveExtension)}\n\n" +
            $"Security protections applied automatically:\n" +
            $"• Isolated per-session temp vault (auto-purged when S3Pane closes)\n" +
            magicLine +
            $"• {motwLabel}\n\n" +
            "Only open cloud files from sources you trust. Proceed?");

        if (!confirmed)
        {
            return "External open cancelled.";
        }

        string? stagedPath = null;
        try
        {
            stagedPath = await _tempManager.StageObjectForExternalOpenAsync(
                session,
                item.Address,
                settings,
                requesterPays,
                ct: ct,
                allowSafeInAppExternal: allowSafeExternal);

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = stagedPath,
                UseShellExecute = true
            });

            _logger.LogSuccess(account.Id, account.DisplayName, "Security:OpenExternal",
                $"Opened staged read-only file with OS default application.",
                bucket: item.BucketName, key: item.Key);

            return $"Opened '{item.Name}' in external application (read-only temp copy; auto-cleaned on exit).";
        }
        catch (SecurityException secEx)
        {
            await _dialogs.ShowMessageAsync("⛔ Security Verification Blocked Launch", secEx.Message);
            return $"Security gate blocked '{item.Name}'.";
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(stagedPath))
            {
                try
                {
                    if (OperatingSystem.IsWindows()) File.SetAttributes(stagedPath, FileAttributes.Normal);
                    File.Delete(stagedPath);
                }
                catch
                {
                    // Best-effort cleanup on failed shell launch
                }
            }

            await _dialogs.ShowMessageAsync("Open Failed", $"Could not open '{item.Name}': {ex.Message}");
            return $"Failed to open '{item.Name}': {ex.Message}";
        }
    }
}
