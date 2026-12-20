using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class EditableAclGrantRow : ObservableObject
{
    public IReadOnlyList<string> AvailablePermissions => S3AclPermissions.All;
    public ICommand? RemoveCommand { get; set; }

    [ObservableProperty] private string _granteeType = "Group";
    [ObservableProperty] private string _granteeDisplay = "Everyone (Public)";

    private string _granteeIdOrUri = "http://acs.amazonaws.com/groups/global/AllUsers";
    public string GranteeIdOrUri
    {
        get => _granteeIdOrUri;
        set => SetProperty(ref _granteeIdOrUri, value ?? string.Empty);
    }

    private string _permission = "READ";
    public string Permission
    {
        get => _permission;
        set
        {
            // Ignore transient null/empty values pushed by Avalonia ComboBox during template attach/detach
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            SetProperty(ref _permission, value.Trim().ToUpperInvariant());
        }
    }

    public static EditableAclGrantRow FromModel(AclGrantItem item) => new()
    {
        GranteeType = item.GranteeType ?? string.Empty,
        GranteeDisplay = item.GranteeDisplay ?? string.Empty,
        GranteeIdOrUri = item.GranteeIdOrUri ?? string.Empty,
        Permission = string.IsNullOrWhiteSpace(item.Permission) ? "READ" : item.Permission.Trim().ToUpperInvariant()
    };

    public AclGrantItem ToModel() => new(
        (GranteeType ?? string.Empty).Trim(),
        (GranteeDisplay ?? string.Empty).Trim(),
        (GranteeIdOrUri ?? string.Empty).Trim(),
        (Permission ?? string.Empty).Trim());
}

public sealed partial class PermissionsToolViewModel : Tool
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _loadCts;

    private AccountProfile? _currentAccount;
    private S3ObjectItem? _currentItem;
    private ObjectAclInfo? _lastAcl;
    private string? _loadedTargetKey;
    private bool _suppressRowNotifications;

    public IReadOnlyList<string> CannedAcls => S3CannedAclNames.All;
    public IReadOnlyList<string> AclPermissions => S3AclPermissions.All;
    public ObservableCollection<EditableAclGrantRow> Grants { get; } = [];

    [ObservableProperty] private string _statusBanner = "Select an object to inspect or modify Access Control List (ACL) permissions.";
    [ObservableProperty] private string _ownerDisplay = string.Empty;
    [ObservableProperty] private string _selectedCannedAcl = "private";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasTarget;
    [ObservableProperty] private bool _canSaveGrants;
    [ObservableProperty] private bool _isAclSupported = true;

    public bool CanApplyCannedAcl => HasTarget && IsAclSupported && !IsLoading;

    public PermissionsToolViewModel(IMultiAccountConnectionPool pool, IDialogService dialogs)
    {
        _pool = pool;
        _dialogs = dialogs;
        Id = "PermissionsTool";
        Title = "Permissions";
        CanClose = false;
    }

    partial void OnHasTargetChanged(bool value) => NotifyCommandStates();
    partial void OnIsLoadingChanged(bool value) => NotifyCommandStates();
    partial void OnCanSaveGrantsChanged(bool value) => NotifyCommandStates();
    partial void OnIsAclSupportedChanged(bool value) => NotifyCommandStates();

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanApplyCannedAcl));
        RefreshCommand.NotifyCanExecuteChanged();
        ApplyCannedAclCommand.NotifyCanExecuteChanged();
        AddPublicReadGrantCommand.NotifyCanExecuteChanged();
        RemoveGrantCommand.NotifyCanExecuteChanged();
        SaveCustomGrantsCommand.NotifyCanExecuteChanged();
    }

    public async Task LoadPermissionsAsync(AccountProfile account, S3ObjectItem? item, bool forceRefresh = false)
    {
        if (item is null || item.IsPrefix)
        {
            _loadedTargetKey = null;
            _currentAccount = account;
            _currentItem = item;
            HasTarget = false;
            await RefreshAsync();
            return;
        }

        var targetKey = $"{account.Id:D}|{item.BucketName}|{item.Key}|{item.ETag}";
        if (!forceRefresh && _loadedTargetKey == targetKey)
        {
            return;
        }

        _currentAccount = account;
        _currentItem = item;
        HasTarget = true;
        await RefreshAsync();
    }

    private bool CanOperate => HasTarget && !IsLoading;
    private bool CanSave => CanSaveGrants && HasTarget && IsAclSupported && !IsLoading;

    [RelayCommand(CanExecute = nameof(CanOperate))]
    public async Task RefreshAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        ClearGrantRows();
        OwnerDisplay = string.Empty;
        _lastAcl = null;
        CanSaveGrants = false;
        IsAclSupported = true;

        var account = _currentAccount;
        var item = _currentItem;
        if (account is null || item is null || item.IsPrefix)
        {
            HasTarget = false;
            StatusBanner = "Select a file object to inspect or modify Access Control List (ACL) permissions.";
            return;
        }

        HasTarget = true;
        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            _loadedTargetKey = null;
            StatusBanner = $"Account '{account.DisplayName}' is disconnected.";
            return;
        }

        var currentCts = new CancellationTokenSource();
        _loadCts = currentCts;
        var ct = currentCts.Token;

        IsLoading = true;
        StatusBanner = $"Loading ACL for [{account.Alias}] {item.BucketName}/{item.Key}...";

        try
        {
            var acl = await session.GetObjectAclAsync(item.BucketName, item.Key, ct: ct);
            if (!ReferenceEquals(_loadCts, currentCts) || ct.IsCancellationRequested) return;

            _lastAcl = acl;
            CanSaveGrants = true;
            _loadedTargetKey = $"{account.Id:D}|{item.BucketName}|{item.Key}|{item.ETag}";
            OwnerDisplay = string.IsNullOrWhiteSpace(acl.OwnerDisplayName)
                ? $"Owner ID: {acl.OwnerId}"
                : $"Owner: {acl.OwnerDisplayName} ({acl.OwnerId})";

            foreach (var g in acl.Grants)
            {
                AddGrantRow(EditableAclGrantRow.FromModel(g));
            }

            var detectedCanned = S3PathHelper.DetectEquivalentCannedAcl(acl);
            SyncCannedAclSelection(detectedCanned ?? "private");

            var aclLabel = detectedCanned is not null
                ? $"{detectedCanned} ({Grants.Count} grant(s))"
                : $"custom ({Grants.Count} grant(s))";
            StatusBanner = $"[{account.Alias}] {item.BucketName}/{item.Key}  •  {aclLabel}";
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (NotSupportedException ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                IsAclSupported = false;
                CanSaveGrants = false;
                _loadedTargetKey = $"{account.Id:D}|{item.BucketName}|{item.Key}|{item.ETag}";
                StatusBanner = ex.Message;
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                _loadedTargetKey = null;
                StatusBanner = $"ACL unavailable (Bucket may use BucketOwnerEnforced / Object Ownership): {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyCannedAcl))]
    private async Task ApplyCannedAclAsync()
    {
        var account = _currentAccount;
        var item = _currentItem;
        if (account is null || item is null) return;
        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        var cannedAcl = SelectedCannedAcl;
        if (cannedAcl.StartsWith("public-", StringComparison.OrdinalIgnoreCase))
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Confirm Public ACL Exposure",
                $"Applying canned ACL '{cannedAcl}' to '{item.BucketName}/{item.Key}' will expose this object publicly on the internet. Proceed?");
            if (!confirmed) return;
        }

        IsLoading = true;
        try
        {
            await session.PutObjectCannedAclAsync(item.BucketName, item.Key, cannedAcl);
            _loadedTargetKey = null;
            if (_currentAccount?.Id == account.Id && _currentItem?.Key == item.Key && _currentItem?.BucketName == item.BucketName)
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Apply Canned ACL failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void AddPublicReadGrant()
    {
        var alreadyHasPublicRead = Grants.Any(g =>
            (g.GranteeIdOrUri ?? string.Empty).Trim().EndsWith("/AllUsers", StringComparison.OrdinalIgnoreCase) &&
            (g.Permission ?? string.Empty).Trim().Equals("READ", StringComparison.OrdinalIgnoreCase));
        if (alreadyHasPublicRead)
        {
            StatusBanner = "Everyone (Public) READ grant is already in the list — click 'Save Grants' to apply.";
            return;
        }

        _suppressRowNotifications = true;
        try
        {
            AddGrantRow(new EditableAclGrantRow
            {
                GranteeType = "Group",
                GranteeDisplay = "Everyone (Public)",
                GranteeIdOrUri = "http://acs.amazonaws.com/groups/global/AllUsers",
                Permission = "READ"
            });
        }
        finally
        {
            _suppressRowNotifications = false;
        }

        MarkGrantsDirtyAndSyncPreset();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void RemoveGrant(EditableAclGrantRow? row)
    {
        if (row is null)
        {
            return;
        }

        bool removed;
        _suppressRowNotifications = true;
        try
        {
            row.PropertyChanged -= OnGrantRowPropertyChanged;
            removed = Grants.Remove(row);
        }
        finally
        {
            _suppressRowNotifications = false;
        }

        if (removed)
        {
            MarkGrantsDirtyAndSyncPreset();
        }
    }

    private void ClearGrantRows()
    {
        _suppressRowNotifications = true;
        try
        {
            foreach (var row in Grants)
            {
                row.PropertyChanged -= OnGrantRowPropertyChanged;
            }

            Grants.Clear();
        }
        finally
        {
            _suppressRowNotifications = false;
        }
    }

    private void AddGrantRow(EditableAclGrantRow row)
    {
        row.RemoveCommand = RemoveGrantCommand;
        row.PropertyChanged += OnGrantRowPropertyChanged;
        Grants.Add(row);
    }

    private void OnGrantRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressRowNotifications || IsLoading)
        {
            return;
        }

        MarkGrantsDirtyAndSyncPreset();
    }

    private void SyncCannedAclSelection(string? detectedPreset)
    {
        if (string.IsNullOrWhiteSpace(detectedPreset))
        {
            return;
        }

        var match = CannedAcls.FirstOrDefault(c => c.Equals(detectedPreset, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            SelectedCannedAcl = match;
        }
    }

    private void MarkGrantsDirtyAndSyncPreset()
    {
        if (IsLoading || _currentAccount is null || _currentItem is null || _lastAcl is null)
        {
            return;
        }

        var draftAcl = new ObjectAclInfo(
            _lastAcl.OwnerDisplayName,
            _lastAcl.OwnerId,
            Grants.Select(g => g.ToModel()).ToList());

        var detected = S3PathHelper.DetectEquivalentCannedAcl(draftAcl);
        SyncCannedAclSelection(detected);

        var presetLabel = detected ?? "custom";
        StatusBanner = $"Unsaved changes  •  {Grants.Count} grant(s) ({presetLabel}) — click 'Save Grants' to apply";
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveCustomGrantsAsync()
    {
        var account = _currentAccount;
        var item = _currentItem;
        var lastAcl = _lastAcl;
        if (account is null || item is null || lastAcl is null) return;
        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        var models = Grants.Select(g => g.ToModel()).ToList();
        if (models.Any(g => string.IsNullOrWhiteSpace(g.GranteeIdOrUri) || string.IsNullOrWhiteSpace(g.Permission)))
        {
            StatusBanner = "Every ACL grant must specify a non-empty Grantee ID/URI and Permission.";
            return;
        }

        var grantsPublic = models.Any(g =>
            g.GranteeIdOrUri.EndsWith("/AllUsers", StringComparison.OrdinalIgnoreCase) ||
            g.GranteeIdOrUri.EndsWith("/AuthenticatedUsers", StringComparison.OrdinalIgnoreCase));

        var ownerRetainsFullControl = string.IsNullOrWhiteSpace(lastAcl.OwnerId) ||
            models.Any(g =>
                g.GranteeIdOrUri.Equals(lastAcl.OwnerId, StringComparison.OrdinalIgnoreCase) &&
                g.Permission.Equals("FULL_CONTROL", StringComparison.OrdinalIgnoreCase));

        if (!ownerRetainsFullControl)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Owner Lockout Warning",
                $"You are removing FULL_CONTROL from the object owner ({lastAcl.OwnerId}) on '{item.Key}'. You may lose administrative control over this object's ACL! Continue?");
            if (!confirmed) return;
        }

        if (grantsPublic)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Confirm Public Access Grant",
                $"This ACL grants access to AllUsers / AuthenticatedUsers on '{item.BucketName}/{item.Key}'. Proceed?");
            if (!confirmed) return;
        }

        IsLoading = true;
        try
        {
            var updated = new ObjectAclInfo(
                lastAcl.OwnerDisplayName,
                lastAcl.OwnerId,
                models);
            await session.PutObjectAclGrantsAsync(item.BucketName, item.Key, updated);
            _loadedTargetKey = null;
            if (_currentAccount?.Id == account.Id && _currentItem?.Key == item.Key && _currentItem?.BucketName == item.BucketName)
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"Save ACL grants failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
