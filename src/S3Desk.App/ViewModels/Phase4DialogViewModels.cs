using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Desk.App.Services;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.TransferEngine;

namespace S3Desk.App.ViewModels;

public sealed partial class EditableObjectLockRuleRow : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    [ObservableProperty] private string _pattern = "*.pdf;*.parquet";
    [ObservableProperty] private string _bucketFilter = string.Empty;
    [ObservableProperty] private ObjectLockRetentionMode _mode = ObjectLockRetentionMode.Governance;
    [ObservableProperty] private int _retentionDays = 30;
    [ObservableProperty] private bool _applyLegalHold;
    [ObservableProperty] private bool _isEnabled = true;

    public static EditableObjectLockRuleRow FromModel(ObjectLockAutoRule m) => new()
    {
        Id = m.Id,
        Pattern = m.Pattern,
        BucketFilter = m.BucketFilter,
        Mode = m.Mode,
        RetentionDays = m.RetentionDays,
        ApplyLegalHold = m.ApplyLegalHold,
        IsEnabled = m.IsEnabled
    };

    public ObjectLockAutoRule ToModel() => new()
    {
        Id = Id,
        Pattern = Pattern.Trim(),
        BucketFilter = BucketFilter.Trim(),
        Mode = Mode,
        RetentionDays = Math.Max(1, RetentionDays),
        ApplyLegalHold = ApplyLegalHold,
        IsEnabled = IsEnabled
    };
}

public sealed partial class ObjectLockDialogViewModel : ObservableObject
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ISettingsRepository _settingsRepo;
    private readonly IDialogService? _dialogs;

    public AccountProfile Account { get; }
    public string BucketName { get; }
    public IReadOnlyList<string> Keys { get; }

    public IReadOnlyList<ObjectLockRetentionMode> RetentionModes { get; } =
    [
        ObjectLockRetentionMode.Governance,
        ObjectLockRetentionMode.Compliance
    ];

    public ObservableCollection<EditableObjectLockRuleRow> AutoRules { get; } = [];

    [ObservableProperty] private bool _bucketLockEnabled;
    [ObservableProperty] private ObjectLockRetentionMode _bucketDefaultMode = ObjectLockRetentionMode.Governance;
    [ObservableProperty] private int _bucketDefaultDays = 30;

    [ObservableProperty] private ObjectLockRetentionMode _objectMode = ObjectLockRetentionMode.Governance;
    [ObservableProperty] private int _objectRetainDays = 30;
    [ObservableProperty] private bool _bypassGovernance;
    [ObservableProperty] private bool _legalHoldEnabled;
    [ObservableProperty] private string _currentObjectLockSummary = "Loading Object Lock status...";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = string.Empty;

    public string HeaderTitle => Keys.Count > 0
        ? $"S3 Object Lock (WORM) — [{Account.Alias}] {BucketName} ({Keys.Count} object(s))"
        : $"S3 Object Lock (WORM) — [{Account.Alias}] {BucketName}";

    public bool HasSelectedObjects => Keys.Count > 0;
    public event Action? CloseRequested;

    public ObjectLockDialogViewModel(
        IMultiAccountConnectionPool pool,
        ISettingsRepository settingsRepo,
        AccountProfile account,
        string bucketName,
        IReadOnlyList<string> keys,
        IDialogService? dialogs = null)
    {
        _pool = pool;
        _settingsRepo = settingsRepo;
        _dialogs = dialogs;
        Account = account;
        BucketName = bucketName;
        Keys = keys;
    }

    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            var sec = await _settingsRepo.LoadSecurityConfigAsync();
            AutoRules.Clear();
            foreach (var r in sec.ObjectLockAutoRules)
            {
                AutoRules.Add(EditableObjectLockRuleRow.FromModel(r));
            }

            var session = _pool.GetSession(Account.Id);
            if (session is null)
            {
                StatusText = "Account is disconnected.";
                return;
            }

            var bucketCfg = await session.GetBucketObjectLockConfigAsync(BucketName);
            BucketLockEnabled = bucketCfg.ObjectLockEnabled;
            if (bucketCfg.DefaultMode != ObjectLockRetentionMode.None)
            {
                BucketDefaultMode = bucketCfg.DefaultMode;
            }

            BucketDefaultDays = bucketCfg.DefaultDays ?? (bucketCfg.DefaultYears is > 0 ? bucketCfg.DefaultYears.Value * 365 : 30);

            if (Keys.Count == 1)
            {
                var status = await session.GetObjectLockStatusAsync(BucketName, Keys[0]);
                LegalHoldEnabled = status.LegalHoldEnabled;
                if (status.Mode != ObjectLockRetentionMode.None)
                {
                    ObjectMode = status.Mode;
                }

                CurrentObjectLockSummary = status.Mode == ObjectLockRetentionMode.None
                    ? $"No active retention  •  Legal Hold: {(status.LegalHoldEnabled ? "ON" : "OFF")}"
                    : $"Mode: {status.Mode} until {status.RetainUntilDateUtc:yyyy-MM-dd HH:mm} UTC  •  Legal Hold: {(status.LegalHoldEnabled ? "ON" : "OFF")}";
            }
            else if (Keys.Count > 1)
            {
                CurrentObjectLockSummary = $"Batch mode: {Keys.Count} objects selected.";
            }
            else
            {
                CurrentObjectLockSummary = BucketLockEnabled
                    ? "Bucket has S3 Object Lock (WORM) enabled."
                    : "Bucket Object Lock is not enabled (can only be enabled when creating a versioned bucket or via S3 API).";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to load Object Lock status: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveBucketDefaultLockAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        var days = Math.Max(1, BucketDefaultDays);
        if (BucketDefaultMode == ObjectLockRetentionMode.Compliance && _dialogs is not null)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Irreversible COMPLIANCE Default Retention Warning",
                $"Setting bucket '{BucketName}' default WORM retention to COMPLIANCE for {days} day(s) means NO user — not even the AWS root account — can delete or shorten retention on newly uploaded objects until expiration. Proceed?");
            if (!confirmed) return;
        }

        IsBusy = true;
        try
        {
            await session.PutBucketObjectLockConfigAsync(
                BucketName,
                new BucketObjectLockDefaultConfig(true, BucketDefaultMode, days));
            BucketLockEnabled = true;
            StatusText = $"Saved Bucket Default WORM Retention ({BucketDefaultMode}, {days} day(s)).";
        }
        catch (Exception ex)
        {
            StatusText = $"Save Bucket Object Lock failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyObjectRetentionAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null || Keys.Count == 0) return;

        var days = Math.Max(1, ObjectRetainDays);
        var until = DateTimeOffset.UtcNow.AddDays(days);
        if (ObjectMode == ObjectLockRetentionMode.Compliance && _dialogs is not null)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Irreversible COMPLIANCE Retention Warning",
                $"Applying COMPLIANCE WORM lock until {until:yyyy-MM-dd} UTC on {Keys.Count} object(s) is PERMANENT and IRREVERSIBLE (not even the AWS root user can delete these objects before expiration). Proceed?");
            if (!confirmed) return;
        }

        IsBusy = true;
        var updated = 0;
        try
        {
            foreach (var key in Keys)
            {
                await session.PutObjectRetentionAsync(BucketName, key, ObjectMode, until, bypassGovernance: BypassGovernance);
                updated++;
            }

            StatusText = $"Applied {ObjectMode} retention until {until:yyyy-MM-dd} UTC on {updated} object(s).";
            await RefreshSingleObjectSummaryAsync(session);
        }
        catch (Exception ex)
        {
            StatusText = $"Retention update failed after {updated}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyLegalHoldAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null || Keys.Count == 0) return;

        IsBusy = true;
        var updated = 0;
        try
        {
            foreach (var key in Keys)
            {
                await session.PutObjectLegalHoldAsync(BucketName, key, LegalHoldEnabled);
                updated++;
            }

            StatusText = $"Set Legal Hold = {(LegalHoldEnabled ? "ON" : "OFF")} on {updated} object(s).";
            await RefreshSingleObjectSummaryAsync(session);
        }
        catch (Exception ex)
        {
            StatusText = $"Legal Hold update failed after {updated}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshSingleObjectSummaryAsync(IS3AccountSession session)
    {
        if (Keys.Count != 1) return;
        try
        {
            var status = await session.GetObjectLockStatusAsync(BucketName, Keys[0]);
            LegalHoldEnabled = status.LegalHoldEnabled;
            CurrentObjectLockSummary = status.Mode == ObjectLockRetentionMode.None
                ? $"No active retention  •  Legal Hold: {(status.LegalHoldEnabled ? "ON" : "OFF")}"
                : $"Mode: {status.Mode} until {status.RetainUntilDateUtc:yyyy-MM-dd HH:mm} UTC  •  Legal Hold: {(status.LegalHoldEnabled ? "ON" : "OFF")}";
        }
        catch
        {
            // Keep existing status text if refresh fails
        }
    }

    [RelayCommand]
    private void AddAutoRule() => AutoRules.Add(new EditableObjectLockRuleRow());

    [RelayCommand]
    private void RemoveAutoRule(EditableObjectLockRuleRow? row)
    {
        if (row is not null) AutoRules.Remove(row);
    }

    [RelayCommand]
    private async Task SaveAutoRulesAsync()
    {
        var current = await _settingsRepo.LoadSecurityConfigAsync();
        var updated = current with { ObjectLockAutoRules = AutoRules.Select(r => r.ToModel()).ToList() };
        await _settingsRepo.SaveSecurityConfigAsync(updated);
        StatusText = $"Saved {AutoRules.Count} automated Object Lock upload rule(s).";
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();
}

public sealed partial class SecurityAndEncryptionViewModel : ObservableObject
{
    private readonly ISettingsRepository _settingsRepo;
    private readonly IAccountRepository _accountRepo;
    private readonly ICredentialVault _vault;
    private readonly IDialogService _dialogs;

    private SecurityAndEncryptionConfig _original = new();

    public IReadOnlyList<ServerSideEncryptionMode> SseModes { get; } =
    [
        ServerSideEncryptionMode.None,
        ServerSideEncryptionMode.SseS3,
        ServerSideEncryptionMode.SseKms,
        ServerSideEncryptionMode.SseC
    ];

    public IReadOnlyList<ClientSideCompressionMode> CompressionModes { get; } =
    [
        ClientSideCompressionMode.None,
        ClientSideCompressionMode.GZip,
        ClientSideCompressionMode.Brotli
    ];

    public IReadOnlyList<ClientCompressionStrength> CompressionStrengths { get; } =
    [
        ClientCompressionStrength.Fastest,
        ClientCompressionStrength.Optimal,
        ClientCompressionStrength.SmallestSize
    ];

    // SSE
    [ObservableProperty] private ServerSideEncryptionMode _defaultSseMode = ServerSideEncryptionMode.None;
    [ObservableProperty] private string _defaultKmsKeyId = string.Empty;
    [ObservableProperty] private bool _useS3BucketKey = true;
    [ObservableProperty] private string _sseCustomerKeyBase64 = string.Empty;

    // CSE & Compression
    [ObservableProperty] private bool _enableClientSideEncryption;
    [ObservableProperty] private string _clientSideKeyBase64 = string.Empty;
    [ObservableProperty] private bool _revealEncryptionKeys;
    [ObservableProperty] private ClientSideCompressionMode _compressionMode = ClientSideCompressionMode.None;
    [ObservableProperty] private ClientCompressionStrength _compressionStrength = ClientCompressionStrength.Optimal;

    // Master Password
    [ObservableProperty] private bool _masterPasswordEnabled;
    [ObservableProperty] private string _currentMasterPassword = string.Empty;
    [ObservableProperty] private string _newMasterPassword = string.Empty;
    [ObservableProperty] private string _confirmMasterPassword = string.Empty;

    // Account Import/Export
    [ObservableProperty] private string _backupPassword = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;

    public bool IsKmsMode => DefaultSseMode == ServerSideEncryptionMode.SseKms;
    public bool IsSseCMode => DefaultSseMode == ServerSideEncryptionMode.SseC;
    public char KeyMaskChar => RevealEncryptionKeys ? '\0' : '•';
    public bool HasExistingMasterPassword => _original.MasterPasswordEnabled && !string.IsNullOrEmpty(_original.MasterPasswordHashBase64);
    public bool AccountsWereImported { get; private set; }

    public event Action? CloseRequested;

    public SecurityAndEncryptionViewModel(
        ISettingsRepository settingsRepo,
        IAccountRepository accountRepo,
        ICredentialVault vault,
        IDialogService dialogs)
    {
        _settingsRepo = settingsRepo;
        _accountRepo = accountRepo;
        _vault = vault;
        _dialogs = dialogs;
    }

    partial void OnDefaultSseModeChanged(ServerSideEncryptionMode value)
    {
        OnPropertyChanged(nameof(IsKmsMode));
        OnPropertyChanged(nameof(IsSseCMode));
    }

    partial void OnRevealEncryptionKeysChanged(bool value) => OnPropertyChanged(nameof(KeyMaskChar));

    public async Task InitializeAsync()
    {
        _original = await _settingsRepo.LoadSecurityConfigAsync();
        DefaultSseMode = _original.DefaultSseMode;
        DefaultKmsKeyId = _original.DefaultKmsKeyId;
        UseS3BucketKey = _original.UseS3BucketKey;
        SseCustomerKeyBase64 = SafeUnprotect(_original.EncryptedSseCustomerKeyBase64);

        EnableClientSideEncryption = _original.EnableClientSideEncryption;
        ClientSideKeyBase64 = SafeUnprotect(_original.EncryptedClientSideKeyBase64);
        CompressionMode = _original.CompressionMode;
        CompressionStrength = _original.CompressionStrength;

        MasterPasswordEnabled = _original.MasterPasswordEnabled;
        OnPropertyChanged(nameof(HasExistingMasterPassword));
    }

    [RelayCommand]
    private void GenerateSseCKey()
    {
        SseCustomerKeyBase64 = ClientSideCryptoEngine.GenerateRandomAes256KeyBase64();
        StatusText = "Generated new 256-bit SSE-C Customer Key (remember to back it up safely!).";
    }

    [RelayCommand]
    private void GenerateCseKey()
    {
        ClientSideKeyBase64 = ClientSideCryptoEngine.GenerateRandomAes256KeyBase64();
        StatusText = "Generated new 256-bit Client-Side AES-256-GCM Key (back it up safely — without it encrypted objects cannot be decrypted!).";
    }

    [RelayCommand]
    private async Task SaveEncryptionSettingsAsync()
    {
        try
        {
            if (DefaultSseMode == ServerSideEncryptionMode.SseC)
            {
                if (string.IsNullOrWhiteSpace(SseCustomerKeyBase64))
                {
                    StatusText = "Generate or enter a valid 256-bit Base64 SSE-C Customer Key first.";
                    return;
                }

                ClientSideCryptoEngine.ParseAes256Key(SseCustomerKeyBase64);
            }

            if (EnableClientSideEncryption)
            {
                if (string.IsNullOrWhiteSpace(ClientSideKeyBase64))
                {
                    StatusText = "Generate or enter a valid 256-bit Base64 CSE key first.";
                    return;
                }

                ClientSideCryptoEngine.ParseAes256Key(ClientSideKeyBase64);
            }

            _original = _original with
            {
                DefaultSseMode = DefaultSseMode,
                DefaultKmsKeyId = DefaultKmsKeyId.Trim(),
                UseS3BucketKey = UseS3BucketKey,
                EncryptedSseCustomerKeyBase64 = string.IsNullOrWhiteSpace(SseCustomerKeyBase64) ? string.Empty : _vault.Protect(SseCustomerKeyBase64.Trim()),
                EnableClientSideEncryption = EnableClientSideEncryption,
                EncryptedClientSideKeyBase64 = string.IsNullOrWhiteSpace(ClientSideKeyBase64) ? string.Empty : _vault.Protect(ClientSideKeyBase64.Trim()),
                CompressionMode = CompressionMode,
                CompressionStrength = CompressionStrength
            };

            await _settingsRepo.SaveSecurityConfigAsync(_original);
            StatusText = "Saved Server-Side & Client-Side Encryption settings.";
        }
        catch (Exception ex)
        {
            StatusText = $"Invalid key or save failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveMasterPasswordAsync()
    {
        // Always require verifying the existing Master Password before disabling OR rotating it!
        if (HasExistingMasterPassword)
        {
            if (string.IsNullOrEmpty(CurrentMasterPassword) ||
                !MasterPasswordManager.VerifyPassword(
                    CurrentMasterPassword,
                    _original.MasterPasswordSaltBase64,
                    _original.MasterPasswordHashBase64))
            {
                StatusText = "Current Master Password is required and must match before changing or disabling lock.";
                return;
            }
        }

        if (!MasterPasswordEnabled)
        {
            _original = _original with
            {
                MasterPasswordEnabled = false,
                MasterPasswordSaltBase64 = string.Empty,
                MasterPasswordHashBase64 = string.Empty
            };
            await _settingsRepo.SaveSecurityConfigAsync(_original);
            CurrentMasterPassword = string.Empty;
            NewMasterPassword = string.Empty;
            ConfirmMasterPassword = string.Empty;
            OnPropertyChanged(nameof(HasExistingMasterPassword));
            StatusText = "Disabled Master Password lock.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewMasterPassword) || NewMasterPassword.Length < 6)
        {
            StatusText = "Master Password must be at least 6 characters long.";
            return;
        }

        if (!string.Equals(NewMasterPassword, ConfirmMasterPassword, StringComparison.Ordinal))
        {
            StatusText = "Master Password confirmation does not match.";
            return;
        }

        var (salt, hash) = MasterPasswordManager.HashPassword(NewMasterPassword);
        _original = _original with
        {
            MasterPasswordEnabled = true,
            MasterPasswordSaltBase64 = salt,
            MasterPasswordHashBase64 = hash
        };
        await _settingsRepo.SaveSecurityConfigAsync(_original);
        CurrentMasterPassword = string.Empty;
        NewMasterPassword = string.Empty;
        ConfirmMasterPassword = string.Empty;
        OnPropertyChanged(nameof(HasExistingMasterPassword));
        StatusText = "Enabled Master Password lock (PBKDF2-SHA256 310,000 iterations).";
    }

    [RelayCommand]
    private async Task ExportAccountsAsync()
    {
        if (string.IsNullOrWhiteSpace(BackupPassword) || BackupPassword.Length < 6)
        {
            StatusText = "Enter a backup password (at least 6 characters) before exporting.";
            return;
        }

        var savePath = await _dialogs.PickDownloadFilePathAsync($"s3desk-accounts-{DateTime.Now:yyyyMMdd}.s3desk-accounts");
        if (string.IsNullOrWhiteSpace(savePath)) return;

        try
        {
            var accounts = await _accountRepo.GetAllAccountsAsync();
            var encrypted = AccountExportService.ExportEncrypted(accounts, _vault, BackupPassword);
            await File.WriteAllTextAsync(savePath, encrypted);
            StatusText = $"Exported {accounts.Count} encrypted account(s) to {savePath}.";
        }
        catch (Exception ex)
        {
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportAccountsAsync()
    {
        if (string.IsNullOrWhiteSpace(BackupPassword))
        {
            StatusText = "Enter the backup password used when exporting.";
            return;
        }

        var files = await _dialogs.PickFilesToUploadAsync();
        if (files.Count == 0) return;

        try
        {
            var json = await File.ReadAllTextAsync(files[0]);
            var imported = AccountExportService.ImportEncrypted(json, _vault, BackupPassword);
            var added = 0;
            foreach (var acc in imported)
            {
                var uniqueAlias = await _accountRepo.EnsureUniqueAliasAsync(acc.Alias);
                var toSave = acc with { Alias = uniqueAlias };
                await _accountRepo.SaveAccountAsync(toSave);
                foreach (var ext in toSave.ExternalBuckets)
                {
                    await _accountRepo.AddExternalBucketAsync(ext);
                }

                added++;
            }

            AccountsWereImported = added > 0;
            StatusText = $"Imported {added} account(s) securely into local Vault!";
        }
        catch (Exception ex)
        {
            StatusText = $"Import failed (wrong password or corrupted file): {ex.Message}";
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    private string SafeUnprotect(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return string.Empty;
        try
        {
            return _vault.Unprotect(encrypted);
        }
        catch
        {
            return string.Empty;
        }
    }
}
