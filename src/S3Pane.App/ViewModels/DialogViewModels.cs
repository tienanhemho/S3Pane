using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class AccountDialogViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ICredentialVault _vault;
    private readonly Guid _accountId;
    private readonly DateTimeOffset _createdAtUtc;
    private readonly IReadOnlyList<ExternalBucketEntry> _existingExternalBuckets;
    private readonly IReadOnlyList<string> _existingHiddenBuckets;
    private bool _aliasManuallyEdited;
    private bool _suppressAliasManualFlag;
    private CancellationTokenSource? _testCts;

    public IReadOnlyList<ProviderPreset> Providers => ProviderPresets.All;
    public IReadOnlyList<AccountAuthMode> AuthModes { get; } =
    [
        AccountAuthMode.AccessKey,
        AccountAuthMode.AwsProfile,
        AccountAuthMode.AssumeRole,
        AccountAuthMode.AwsSso,
        AccountAuthMode.Ec2InstanceMetadata,
        AccountAuthMode.Anonymous
    ];

    public IReadOnlyList<string> AccentPalette { get; } =
    [
        "#FF9900", "#F38020", "#C72E49", "#00B65E",
        "#E21E26", "#0080FF", "#4285F4", "#EF5C55",
        "#6366F1", "#14B8A6", "#EC4899"
    ];

    [ObservableProperty] private string _windowTitle = "Add Storage Account";
    [ObservableProperty] private ProviderPreset _selectedProvider;
    [ObservableProperty] private AccountAuthMode _selectedAuthMode = AccountAuthMode.AccessKey;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _alias = string.Empty;
    [ObservableProperty] private string _accentColorHex = "#FF9900";
    [ObservableProperty] private string _serviceUrl = string.Empty;
    [ObservableProperty] private string _cloudflareAccountId = string.Empty;
    [ObservableProperty] private string _region = "us-east-1";
    [ObservableProperty] private bool _forcePathStyle;
    [ObservableProperty] private bool _useHttps = true;
    [ObservableProperty] private string _accessKeyId = string.Empty;
    [ObservableProperty] private string _secretAccessKey = string.Empty;
    [ObservableProperty] private string _sessionToken = string.Empty;
    [ObservableProperty] private string _awsProfileName = "default";
    [ObservableProperty] private string _roleArn = string.Empty;
    [ObservableProperty] private string _externalId = string.Empty;
    [ObservableProperty] private string _sessionName = "S3PaneSession";
    [ObservableProperty] private string _mfaSerialNumber = string.Empty;
    [ObservableProperty] private int _maxConcurrentTransfers = 4;
    [ObservableProperty] private bool _autoConnectOnStartup = true;
    [ObservableProperty] private bool _defaultRequesterPays;

    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _testStatusMessage = string.Empty;
    [ObservableProperty] private bool _testSucceeded;

    public bool IsAccessKeyMode => SelectedAuthMode is AccountAuthMode.AccessKey or AccountAuthMode.AssumeRole;
    public bool IsAwsProfileMode => SelectedAuthMode is AccountAuthMode.AwsProfile or AccountAuthMode.AwsSso or AccountAuthMode.AssumeRole;
    public bool IsAssumeRoleMode => SelectedAuthMode == AccountAuthMode.AssumeRole;
    public bool IsCloudflareR2 => SelectedProvider.ProviderType == StorageProviderType.CloudflareR2;
    public string EndpointPlaceholder => SelectedProvider.EndpointPlaceholder;

    public AccountDialogResult? Result { get; private set; }
    public event Action<bool>? CloseRequested;

    public AccountDialogViewModel(
        IMultiAccountConnectionPool pool,
        ICredentialVault vault,
        AccountProfile? existing = null,
        AccountSecrets? existingSecrets = null)
    {
        _pool = pool;
        _vault = vault;
        _selectedProvider = ProviderPresets.Get(existing?.ProviderType ?? StorageProviderType.AwsS3);

        if (existing is not null)
        {
            _accountId = existing.Id;
            _createdAtUtc = existing.CreatedAtUtc;
            _existingExternalBuckets = existing.ExternalBuckets;
            _existingHiddenBuckets = existing.HiddenBuckets;
            WindowTitle = $"Edit Account — {existing.DisplayName}";
            DisplayName = existing.DisplayName;
            _suppressAliasManualFlag = true;
            Alias = existing.Alias;
            _suppressAliasManualFlag = false;
            _aliasManuallyEdited = !string.IsNullOrWhiteSpace(existing.Alias);
            SelectedAuthMode = existing.AuthMode;
            AccentColorHex = existing.AccentColorHex;
            ServiceUrl = existing.ServiceUrl;
            Region = existing.Region;
            ForcePathStyle = existing.ForcePathStyle;
            UseHttps = existing.UseHttps;
            AccessKeyId = existing.AccessKeyId;
            SecretAccessKey = existingSecrets?.SecretAccessKey ?? string.Empty;
            SessionToken = existingSecrets?.SessionToken ?? string.Empty;
            AwsProfileName = existing.AwsProfileName;
            RoleArn = existing.RoleArn;
            ExternalId = existing.ExternalId;
            SessionName = existing.SessionName;
            MfaSerialNumber = existing.MfaSerialNumber;
            MaxConcurrentTransfers = existing.MaxConcurrentTransfers;
            AutoConnectOnStartup = existing.AutoConnectOnStartup;
            DefaultRequesterPays = existing.DefaultRequesterPays;
        }
        else
        {
            _accountId = Guid.NewGuid();
            _createdAtUtc = DateTimeOffset.UtcNow;
            _existingExternalBuckets = [];
            _existingHiddenBuckets = [];
            AccentColorHex = _selectedProvider.DefaultAccentHex;
            Region = _selectedProvider.DefaultRegion;
            ForcePathStyle = _selectedProvider.DefaultForcePathStyle;
        }
    }

    partial void OnSelectedProviderChanged(ProviderPreset value)
    {
        AccentColorHex = value.DefaultAccentHex;
        Region = value.DefaultRegion;
        ForcePathStyle = value.DefaultForcePathStyle;
        if (!value.RequiresCustomEndpoint)
        {
            ServiceUrl = string.Empty;
            UseHttps = true;
        }

        OnPropertyChanged(nameof(IsCloudflareR2));
        OnPropertyChanged(nameof(EndpointPlaceholder));
    }

    partial void OnServiceUrlChanged(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            UseHttps = false;
        }
        else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(trimmed))
        {
            UseHttps = true;
        }
    }

    partial void OnCloudflareAccountIdChanged(string value)
    {
        if (IsCloudflareR2 && !string.IsNullOrWhiteSpace(value))
        {
            ServiceUrl = $"https://{value.Trim()}.r2.cloudflarestorage.com";
        }
    }

    partial void OnAliasChanged(string value)
    {
        if (!_suppressAliasManualFlag)
        {
            _aliasManuallyEdited = !string.IsNullOrWhiteSpace(value);
        }
    }

    partial void OnDisplayNameChanged(string value)
    {
        if (!_aliasManuallyEdited)
        {
            _suppressAliasManualFlag = true;
            Alias = string.IsNullOrWhiteSpace(value)
                ? string.Empty
                : S3PathHelper.MakeSafeAlias(value);
            _suppressAliasManualFlag = false;
        }
    }

    partial void OnSelectedAuthModeChanged(AccountAuthMode value)
    {
        OnPropertyChanged(nameof(IsAccessKeyMode));
        OnPropertyChanged(nameof(IsAwsProfileMode));
        OnPropertyChanged(nameof(IsAssumeRoleMode));
    }

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        if (!TryBuildDraft(out var profile, out var secrets, out var validationError))
        {
            TestSucceeded = false;
            TestStatusMessage = validationError!;
            return;
        }

        _testCts?.Cancel();
        _testCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _testCts = currentCts;

        IsTesting = true;
        TestConnectionCommand.NotifyCanExecuteChanged();
        TestSucceeded = false;
        TestStatusMessage = "Testing connection...";

        try
        {
            await _pool.TestProfileAsync(profile!, secrets!, currentCts.Token);
            if (!ReferenceEquals(_testCts, currentCts)) return;
            TestSucceeded = true;
            TestStatusMessage = "Connection succeeded! Ready to save and browse.";
        }
        catch (OperationCanceledException)
        {
            // Cancelled when dialog closed
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_testCts, currentCts))
            {
                TestSucceeded = false;
                TestStatusMessage = $"Connection failed: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_testCts, currentCts))
            {
                IsTesting = false;
                TestConnectionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private bool CanTestConnection => !IsTesting;

    public void Dispose()
    {
        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = null;
    }

    [RelayCommand]
    private void Save()
    {
        if (!TryBuildDraft(out var profile, out var secrets, out var validationError))
        {
            TestSucceeded = false;
            TestStatusMessage = validationError!;
            return;
        }

        Result = new AccountDialogResult(profile!, secrets!);
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);

    private bool TryBuildDraft(out AccountProfile? profile, out AccountSecrets? secrets, out string? error)
    {
        profile = null;
        secrets = null;
        error = null;

        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            error = "Display Name is required.";
            return false;
        }

        var trimmedServiceUrl = ServiceUrl.Trim();
        if (SelectedProvider.RequiresCustomEndpoint && string.IsNullOrWhiteSpace(trimmedServiceUrl))
        {
            error = $"Service Endpoint URL is required for {SelectedProvider.DisplayName}.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(trimmedServiceUrl))
        {
            if (!Uri.TryCreate(trimmedServiceUrl, UriKind.Absolute, out var parsedEndpoint) ||
                (parsedEndpoint.Scheme != Uri.UriSchemeHttp && parsedEndpoint.Scheme != Uri.UriSchemeHttps))
            {
                error = "Service Endpoint URL must be a valid http:// or https:// URL (e.g. https://s3.us-west-000.backblazeb2.com).";
                return false;
            }
        }

        if (SelectedAuthMode == AccountAuthMode.AccessKey &&
            (string.IsNullOrWhiteSpace(AccessKeyId) || string.IsNullOrWhiteSpace(SecretAccessKey)))
        {
            error = "Access Key ID and Secret Access Key are required.";
            return false;
        }

        if (SelectedAuthMode == AccountAuthMode.AssumeRole)
        {
            if (string.IsNullOrWhiteSpace(RoleArn))
            {
                error = "Role ARN is required for STS AssumeRole authentication.";
                return false;
            }

            var hasKeys = !string.IsNullOrWhiteSpace(AccessKeyId) && !string.IsNullOrWhiteSpace(SecretAccessKey);
            var hasAwsProfile = !string.IsNullOrWhiteSpace(AwsProfileName);
            if (!hasKeys && !hasAwsProfile)
            {
                error = "STS AssumeRole requires either source Access Key + Secret Key OR an AWS CLI Profile Name.";
                return false;
            }
        }

        var safeAlias = string.IsNullOrWhiteSpace(Alias)
            ? S3PathHelper.MakeSafeAlias(DisplayName)
            : S3PathHelper.MakeSafeAlias(Alias);

        secrets = new AccountSecrets(
            AccessKeyId.Trim(),
            SecretAccessKey.Trim(),
            string.IsNullOrWhiteSpace(SessionToken) ? null : SessionToken.Trim());

        profile = new AccountProfile
        {
            Id = _accountId,
            DisplayName = DisplayName.Trim(),
            Alias = safeAlias,
            ProviderType = SelectedProvider.ProviderType,
            AuthMode = SelectedAuthMode,
            AccentColorHex = string.IsNullOrWhiteSpace(AccentColorHex) ? SelectedProvider.DefaultAccentHex : AccentColorHex.Trim(),
            ServiceUrl = ServiceUrl.Trim(),
            Region = string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region.Trim(),
            ForcePathStyle = ForcePathStyle,
            UseHttps = !ServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && UseHttps,
            AccessKeyId = AccessKeyId.Trim(),
            EncryptedSecretKey = string.IsNullOrWhiteSpace(SecretAccessKey) ? string.Empty : _vault.Protect(SecretAccessKey.Trim()),
            EncryptedSessionToken = string.IsNullOrWhiteSpace(SessionToken) ? string.Empty : _vault.Protect(SessionToken.Trim()),
            AwsProfileName = AwsProfileName.Trim(),
            RoleArn = RoleArn.Trim(),
            ExternalId = ExternalId.Trim(),
            SessionName = string.IsNullOrWhiteSpace(SessionName) ? "S3PaneSession" : SessionName.Trim(),
            MfaSerialNumber = MfaSerialNumber.Trim(),
            MaxConcurrentTransfers = Math.Clamp(MaxConcurrentTransfers, 1, 32),
            AutoConnectOnStartup = AutoConnectOnStartup,
            DefaultRequesterPays = DefaultRequesterPays,
            CreatedAtUtc = _createdAtUtc,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ExternalBuckets = _existingExternalBuckets,
            HiddenBuckets = _existingHiddenBuckets
        };

        return true;
    }
}

public sealed partial class ExternalBucketDialogViewModel : ObservableObject
{
    public ObservableCollection<AccountProfile> Accounts { get; }

    [ObservableProperty] private AccountProfile? _selectedAccount;
    [ObservableProperty] private string _bucketName = string.Empty;
    [ObservableProperty] private string _prefix = string.Empty;
    [ObservableProperty] private bool _isRequesterPays;
    [ObservableProperty] private string _errorMessage = string.Empty;

    public ExternalBucketEntry? Result { get; private set; }
    public event Action<bool>? CloseRequested;

    public ExternalBucketDialogViewModel(IReadOnlyList<AccountProfile> accounts, Guid? defaultAccountId = null)
    {
        Accounts = new ObservableCollection<AccountProfile>(accounts);
        SelectedAccount = accounts.FirstOrDefault(a => a.Id == defaultAccountId) ?? accounts.FirstOrDefault();
    }

    [RelayCommand]
    private void Confirm()
    {
        if (SelectedAccount is null)
        {
            ErrorMessage = "Select an account first.";
            return;
        }

        if (string.IsNullOrWhiteSpace(BucketName))
        {
            ErrorMessage = "Bucket name or Access Point ARN is required.";
            return;
        }

        // Preserve AWS S3 Access Point / Object Lambda ARNs (contain ':' and '/accesspoint/...') intact!
        var (bucket, resolvedPrefix) = S3PathHelper.ParseExternalBucketTarget(BucketName, Prefix);
        if (string.IsNullOrWhiteSpace(bucket))
        {
            ErrorMessage = "Bucket name or Access Point ARN is required.";
            return;
        }

        Result = new ExternalBucketEntry
        {
            Id = Guid.NewGuid(),
            AccountId = SelectedAccount.Id,
            BucketName = bucket,
            Prefix = S3PathHelper.NormalizePrefix(resolvedPrefix),
            DisplayLabel = bucket,
            IsRequesterPays = IsRequesterPays
        };
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);
}

public sealed partial class SimplePromptDialogViewModel : ObservableObject
{
    public string WindowTitle { get; }
    public string Message { get; }
    public string FieldLabel { get; }

    [ObservableProperty] private string _inputValue;

    public string? Result { get; private set; }
    public event Action<bool>? CloseRequested;

    public SimplePromptDialogViewModel(string title, string message, string fieldLabel, string defaultValue = "")
    {
        WindowTitle = title;
        Message = message;
        FieldLabel = fieldLabel;
        _inputValue = defaultValue;
    }

    [RelayCommand]
    private void Confirm()
    {
        Result = InputValue;
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);
}
