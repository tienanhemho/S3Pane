using System.Collections.ObjectModel;
using System.Text.Json;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Desk.App.Services;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;

namespace S3Desk.App.ViewModels;

public sealed partial class IamManagerViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IIamService _iam;
    private readonly IDialogService _dialogs;

    private bool _isInitialized;
    private string? _lastCreatedKeyClipboardText;
    private CancellationTokenSource? _overviewCts;
    private CancellationTokenSource? _userDetailsCts;
    private CancellationTokenSource? _policyDocCts;

    public ObservableCollection<AccountProfile> AwsAccounts { get; } = [];
    public ObservableCollection<IamUserSummary> Users { get; } = [];
    public ObservableCollection<IamAccessKeySummary> SelectedUserKeys { get; } = [];
    public ObservableCollection<string> SelectedUserPolicies { get; } = [];
    public ObservableCollection<IamGroupSummary> Groups { get; } = [];
    public ObservableCollection<string> ShareBuckets { get; } = [];

    public IReadOnlyList<BucketShareAccessLevel> ShareAccessLevels { get; } =
    [
        BucketShareAccessLevel.ReadOnly,
        BucketShareAccessLevel.ReadWrite,
        BucketShareAccessLevel.ReadWriteDelete,
        BucketShareAccessLevel.FullBucketAdmin
    ];

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private AccountProfile? _selectedAccount;
    [ObservableProperty] private IamUserSummary? _selectedUser;
    [ObservableProperty] private IamAccessKeySummary? _selectedAccessKey;
    [ObservableProperty] private string? _selectedPolicyName;
    [ObservableProperty] private IamGroupSummary? _selectedGroup;

    [ObservableProperty] private TextDocument _policyEditorDocument = new();
    [ObservableProperty] private string _newPolicyName = "S3DeskCustomPolicy";
    [ObservableProperty] private string _newUserName = string.Empty;
    [ObservableProperty] private string _newGroupName = string.Empty;
    [ObservableProperty] private string _createdSecretBanner = string.Empty;

    // Tab 2: 2-Click Bucket Sharing Wizard
    [ObservableProperty] private string? _shareBucketName;
    [ObservableProperty] private string _sharePrefix = string.Empty;
    [ObservableProperty] private string _shareUserName = string.Empty;
    [ObservableProperty] private BucketShareAccessLevel _shareAccessLevel = BucketShareAccessLevel.ReadOnly;
    [ObservableProperty] private TextDocument _sharePolicyPreviewDocument = new();
    [ObservableProperty] private string _shareResultText = string.Empty;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Select an AWS account to manage IAM users, keys, groups, policies, or share buckets.";

    public bool HasCreatedSecret => !string.IsNullOrEmpty(CreatedSecretBanner);

    public event Action? CloseRequested;

    public IamManagerViewModel(
        IMultiAccountConnectionPool pool,
        IIamService iam,
        IDialogService dialogs,
        AccountProfile? preferredAccount = null,
        string? preferredBucket = null,
        string? preferredPrefix = null,
        int initialTabIndex = 0)
    {
        _pool = pool;
        _iam = iam;
        _dialogs = dialogs;
        _selectedTabIndex = Math.Clamp(initialTabIndex, 0, 2);

        // Strictly restrict IAM Manager to authenticated native Amazon AWS S3 accounts
        foreach (var acc in _pool.GetActiveSessions()
            .Select(s => s.Profile)
            .Where(a => a.ProviderType == StorageProviderType.AwsS3 && a.AuthMode != AccountAuthMode.Anonymous)
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            AwsAccounts.Add(acc);
        }

        SelectedAccount = preferredAccount is not null
            ? AwsAccounts.FirstOrDefault(a => a.Id == preferredAccount.Id) ?? AwsAccounts.FirstOrDefault()
            : AwsAccounts.FirstOrDefault();

        if (SelectedAccount is null)
        {
            StatusText = "No authenticated Amazon AWS S3 accounts are connected. AWS IAM Manager only supports native AWS accounts.";
        }

        ShareBucketName = preferredBucket;
        SharePrefix = preferredPrefix ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(preferredBucket))
        {
            ShareUserName = $"s3share-{S3PathHelper.MakeSafeAlias(preferredBucket)}";
        }

        RefreshSharePolicyPreview();
        _isInitialized = true;
    }

    partial void OnCreatedSecretBannerChanged(string value) => OnPropertyChanged(nameof(HasCreatedSecret));

    partial void OnSelectedAccountChanged(AccountProfile? value)
    {
        ClearCreatedSecretBanner();
        if (_isInitialized)
        {
            _ = LoadIamOverviewAsync();
        }
    }

    partial void OnSelectedUserChanged(IamUserSummary? value)
    {
        ClearCreatedSecretBanner();
        if (_isInitialized)
        {
            _ = LoadSelectedUserDetailsAsync();
        }
    }

    partial void OnSelectedPolicyNameChanged(string? value)
    {
        if (_isInitialized)
        {
            _ = LoadSelectedPolicyDocumentAsync();
        }
    }

    partial void OnShareBucketNameChanged(string? value) => RefreshSharePolicyPreview();
    partial void OnSharePrefixChanged(string value) => RefreshSharePolicyPreview();
    partial void OnShareAccessLevelChanged(BucketShareAccessLevel value) => RefreshSharePolicyPreview();

    [RelayCommand]
    public async Task LoadIamOverviewAsync()
    {
        _overviewCts?.Cancel();
        _overviewCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _overviewCts = currentCts;

        _userDetailsCts?.Cancel();
        _policyDocCts?.Cancel();

        // Preserve preferred / currently selected bucket across ComboBox.ItemsSource reload!
        var desiredShareBucket = ShareBucketName;
        var previousSelectedUserName = SelectedUser?.UserName;

        Users.Clear();
        Groups.Clear();
        ShareBuckets.Clear();
        SelectedUserKeys.Clear();
        SelectedUserPolicies.Clear();
        PolicyEditorDocument = new TextDocument(string.Empty);

        var account = SelectedAccount;
        if (account is null)
        {
            StatusText = "Connect an authenticated Amazon AWS S3 account first to use IAM Manager.";
            return;
        }

        IsBusy = true;
        StatusText = $"Loading IAM users, groups & buckets for [{account.Alias}]...";
        try
        {
            var token = currentCts.Token;
            var usersTask = SafeLoadSectionAsync(() => _iam.ListUsersAsync(account, token), "Users");
            var groupsTask = SafeLoadSectionAsync(() => _iam.ListGroupsAsync(account, token), "Groups");
            var session = _pool.GetSession(account.Id);
            var bucketsTask = session is not null
                ? SafeLoadSectionAsync(() => session.ListBucketsAsync(token), "Buckets")
                : Task.FromResult<(IReadOnlyList<BucketItem> Items, string? Error)>(([], null));

            await Task.WhenAll(usersTask, groupsTask, bucketsTask);

            if (!ReferenceEquals(_overviewCts, currentCts) || SelectedAccount?.Id != account.Id)
            {
                return;
            }

            var (users, usersErr) = await usersTask;
            var (groups, groupsErr) = await groupsTask;
            var (buckets, bucketsErr) = await bucketsTask;

            foreach (var u in users) Users.Add(u);
            foreach (var g in groups) Groups.Add(g);
            foreach (var b in buckets) ShareBuckets.Add(b.Name);

            // Restore desiredShareBucket if user launched wizard from a specific bucket or already selected one
            if (!string.IsNullOrWhiteSpace(desiredShareBucket))
            {
                if (!ShareBuckets.Contains(desiredShareBucket, StringComparer.Ordinal))
                {
                    ShareBuckets.Insert(0, desiredShareBucket);
                }

                ShareBucketName = desiredShareBucket;
            }
            else if (ShareBuckets.Count > 0)
            {
                ShareBucketName = ShareBuckets[0];
            }

            SelectedUser = !string.IsNullOrEmpty(previousSelectedUserName)
                ? Users.FirstOrDefault(u => u.UserName.Equals(previousSelectedUserName, StringComparison.Ordinal)) ?? Users.FirstOrDefault()
                : Users.FirstOrDefault();

            var errors = new[] { usersErr, groupsErr, bucketsErr }.Where(e => !string.IsNullOrEmpty(e)).ToList();
            StatusText = errors.Count == 0
                ? $"Loaded {Users.Count} IAM user(s) and {Groups.Count} group(s)."
                : $"Loaded {Users.Count} user(s), {Groups.Count} group(s) — partial warnings: {string.Join(" | ", errors)}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by account switch or window close
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_overviewCts, currentCts))
            {
                StatusText = $"IAM load error: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_overviewCts, currentCts))
            {
                IsBusy = false;
            }
        }
    }

    private async Task LoadSelectedUserDetailsAsync()
    {
        _userDetailsCts?.Cancel();
        _userDetailsCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _userDetailsCts = currentCts;

        _policyDocCts?.Cancel();
        SelectedUserKeys.Clear();
        SelectedUserPolicies.Clear();
        SelectedPolicyName = null;
        PolicyEditorDocument = new TextDocument(string.Empty);

        var account = SelectedAccount;
        var user = SelectedUser;
        if (account is null || user is null) return;

        try
        {
            var token = currentCts.Token;
            var keysTask = _iam.ListAccessKeysAsync(account, user.UserName, token);
            var policiesTask = _iam.ListUserInlinePolicyNamesAsync(account, user.UserName, token);
            await Task.WhenAll(keysTask, policiesTask);

            if (!ReferenceEquals(_userDetailsCts, currentCts) ||
                SelectedAccount?.Id != account.Id ||
                SelectedUser?.UserName != user.UserName)
            {
                return;
            }

            foreach (var k in await keysTask) SelectedUserKeys.Add(k);
            foreach (var p in await policiesTask) SelectedUserPolicies.Add(p);
            SelectedPolicyName = SelectedUserPolicies.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            // Superseded by user switch or close
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_userDetailsCts, currentCts))
            {
                StatusText = $"Failed loading details for '{user.UserName}': {ex.Message}";
            }
        }
    }

    private async Task LoadSelectedPolicyDocumentAsync()
    {
        _policyDocCts?.Cancel();
        _policyDocCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _policyDocCts = currentCts;

        var account = SelectedAccount;
        var user = SelectedUser;
        var policyName = SelectedPolicyName;
        if (account is null || user is null || string.IsNullOrWhiteSpace(policyName))
        {
            return;
        }

        try
        {
            var raw = await _iam.GetUserInlinePolicyAsync(account, user.UserName, policyName, currentCts.Token);
            if (!ReferenceEquals(_policyDocCts, currentCts) ||
                SelectedAccount?.Id != account.Id ||
                SelectedUser?.UserName != user.UserName ||
                !string.Equals(SelectedPolicyName, policyName, StringComparison.Ordinal))
            {
                return;
            }

            NewPolicyName = policyName;
            PolicyEditorDocument = new TextDocument(PrettyJson(raw));
        }
        catch (OperationCanceledException)
        {
            // Superseded by selection change or close
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_policyDocCts, currentCts))
            {
                StatusText = $"Failed reading policy '{policyName}': {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private async Task CreateUserAsync()
    {
        var account = SelectedAccount;
        if (account is null || string.IsNullOrWhiteSpace(NewUserName)) return;

        IsBusy = true;
        try
        {
            var created = await _iam.CreateUserAsync(account, NewUserName.Trim());
            Users.Add(created);
            SelectedUser = created;
            NewUserName = string.Empty;
            StatusText = $"Created IAM user '{created.UserName}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Create user failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedUserAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        if (account is null || user is null) return;

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete IAM User",
            $"Delete IAM user '{user.UserName}' (including detaching managed/inline policies, groups, MFA devices, login profile & deleting access keys)?");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var name = user.UserName;
            await _iam.DeleteUserAsync(account, name);
            Users.Remove(user);
            SelectedUser = Users.FirstOrDefault();
            StatusText = $"Deleted IAM user '{name}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Delete user failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateAccessKeyForSelectedUserAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        if (account is null || user is null) return;

        IsBusy = true;
        try
        {
            var key = await _iam.CreateAccessKeyAsync(account, user.UserName);
            _lastCreatedKeyClipboardText = $"AccessKeyId={key.AccessKeyId}\nSecretAccessKey={key.SecretAccessKey}";
            CreatedSecretBanner = $"NEW KEY for {key.UserName}  |  AccessKeyId: {key.AccessKeyId}  |  SecretAccessKey: {key.SecretAccessKey}";
            StatusText = "Created new Access Key. Click 'Copy Secret' to copy credentials (never auto-copied to clipboard).";
            await LoadSelectedUserDetailsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Create access key failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyCreatedSecretAsync()
    {
        if (string.IsNullOrEmpty(_lastCreatedKeyClipboardText)) return;
        await _dialogs.CopyTextToClipboardAsync(_lastCreatedKeyClipboardText);
        StatusText = "Copied newly created Access Key credentials to clipboard.";
    }

    [RelayCommand]
    private async Task ToggleAccessKeyStatusAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        var key = SelectedAccessKey;
        if (account is null || user is null || key is null) return;

        IsBusy = true;
        try
        {
            var nextActive = !key.Status.Equals("Active", StringComparison.OrdinalIgnoreCase);
            await _iam.SetAccessKeyStatusAsync(account, user.UserName, key.AccessKeyId, nextActive);
            await LoadSelectedUserDetailsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Update access key status failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAccessKeyAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        var key = SelectedAccessKey;
        if (account is null || user is null || key is null) return;

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete IAM Access Key",
            $"Permanently delete access key '{key.AccessKeyId}' for user '{user.UserName}'? Any application using this key will lose access immediately.");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await _iam.DeleteAccessKeyAsync(account, user.UserName, key.AccessKeyId);
            StatusText = $"Deleted access key '{key.AccessKeyId}'.";
            await LoadSelectedUserDetailsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Delete access key failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveInlinePolicyAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        if (account is null || user is null || string.IsNullOrWhiteSpace(NewPolicyName)) return;

        var json = PolicyEditorDocument.Text.Trim();
        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (Exception ex)
        {
            StatusText = $"Invalid IAM Policy JSON: {ex.Message}";
            return;
        }

        IsBusy = true;
        try
        {
            var policyName = NewPolicyName.Trim();
            await _iam.PutUserInlinePolicyAsync(account, user.UserName, policyName, json);
            StatusText = $"Saved inline policy '{policyName}' on '{user.UserName}'.";
            await LoadSelectedUserDetailsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Save inline policy failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteInlinePolicyAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        var policyName = !string.IsNullOrWhiteSpace(SelectedPolicyName) ? SelectedPolicyName : NewPolicyName.Trim();
        if (account is null || user is null || string.IsNullOrWhiteSpace(policyName)) return;

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete Inline Policy",
            $"Delete inline policy '{policyName}' from IAM user '{user.UserName}'?");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await _iam.DeleteUserInlinePolicyAsync(account, user.UserName, policyName);
            StatusText = $"Deleted inline policy '{policyName}' from '{user.UserName}'.";
            await LoadSelectedUserDetailsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Delete inline policy failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateGroupAsync()
    {
        var account = SelectedAccount;
        if (account is null || string.IsNullOrWhiteSpace(NewGroupName)) return;
        IsBusy = true;
        try
        {
            var g = await _iam.CreateGroupAsync(account, NewGroupName.Trim());
            Groups.Add(g);
            NewGroupName = string.Empty;
            StatusText = $"Created IAM group '{g.GroupName}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Create group failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedGroupAsync()
    {
        var account = SelectedAccount;
        var group = SelectedGroup;
        if (account is null || group is null) return;

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete IAM Group",
            $"Delete IAM group '{group.GroupName}'? (Group must have no attached policies or users.)");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await _iam.DeleteGroupAsync(account, group.GroupName);
            Groups.Remove(group);
            StatusText = $"Deleted IAM group '{group.GroupName}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Delete group failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddSelectedUserToSelectedGroupAsync()
    {
        var account = SelectedAccount;
        var user = SelectedUser;
        var group = SelectedGroup;
        if (account is null || user is null || group is null) return;
        IsBusy = true;
        try
        {
            await _iam.AddUserToGroupAsync(account, user.UserName, group.GroupName);
            StatusText = $"Added '{user.UserName}' to group '{group.GroupName}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Add user to group failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- 2-Click Bucket Sharing Wizard ---
    [RelayCommand]
    private async Task ExecuteBucketShareWizardAsync()
    {
        var account = SelectedAccount;
        if (account is null || string.IsNullOrWhiteSpace(ShareBucketName) || string.IsNullOrWhiteSpace(ShareUserName))
        {
            StatusText = "Select a bucket and enter a new IAM Sub-User name.";
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _iam.ShareBucketWithNewSubUserAsync(account, new BucketShareRequest
            {
                UserName = ShareUserName.Trim(),
                BucketName = ShareBucketName.Trim(),
                Prefix = SharePrefix.Trim(),
                AccessLevel = ShareAccessLevel
            });

            ShareResultText =
                $"Bucket Shared Successfully!\n" +
                $"IAM Sub-User:     {res.UserName}\n" +
                $"Target Location:  {res.BucketName}/{res.Prefix}\n" +
                $"Access Level:     {res.AccessLevel}\n" +
                $"Access Key ID:    {res.AccessKeyId}\n" +
                $"Secret Key:       {res.SecretAccessKey}\n" +
                $"(Recipient can connect in S3Desk using Access Key + Add External Bucket '{res.BucketName}/{res.Prefix}')";

            StatusText = $"Created restricted IAM sub-user '{res.UserName}'. Use 'Copy Share Credentials' to copy the secret.";
            await LoadIamOverviewAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Bucket Sharing Wizard failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyShareResultAsync()
    {
        if (string.IsNullOrEmpty(ShareResultText)) return;
        await _dialogs.CopyTextToClipboardAsync(ShareResultText);
        StatusText = "Copied shared bucket sub-user credentials to clipboard.";
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    private void ClearCreatedSecretBanner()
    {
        CreatedSecretBanner = string.Empty;
        _lastCreatedKeyClipboardText = null;
    }

    private void RefreshSharePolicyPreview()
    {
        var bucket = string.IsNullOrWhiteSpace(ShareBucketName) ? "my-bucket" : ShareBucketName.Trim();
        try
        {
            var json = IamPolicyBuilder.BuildScopedS3BucketPolicy(bucket, SharePrefix, ShareAccessLevel);
            SharePolicyPreviewDocument = new TextDocument(json);
        }
        catch (ArgumentException ex)
        {
            SharePolicyPreviewDocument = new TextDocument($"// Invalid bucket/prefix for scoped IAM policy:\n// {ex.Message}");
        }
    }

    private static async Task<(IReadOnlyList<T> Items, string? Error)> SafeLoadSectionAsync<T>(
        Func<Task<IReadOnlyList<T>>> loader,
        string sectionName)
    {
        try
        {
            return (await loader(), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ([], $"{sectionName}: {ex.Message}");
        }
    }

    private static string PrettyJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return raw;
        }
    }

    public void Dispose()
    {
        _overviewCts?.Cancel();
        _overviewCts?.Dispose();
        _overviewCts = null;
        _userDetailsCts?.Cancel();
        _userDetailsCts?.Dispose();
        _userDetailsCts = null;
        _policyDocCts?.Cancel();
        _policyDocCts?.Dispose();
        _policyDocCts = null;
    }
}
