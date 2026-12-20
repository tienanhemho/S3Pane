using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed record HeaderKeyValueRow(string Category, string Name, string Value)
{
    public string FormattedPair => $"{Name}: {Value}";
}

public sealed partial class EditableMetadataPair : ObservableObject
{
    [ObservableProperty] private string _key = string.Empty;
    [ObservableProperty] private string _value = string.Empty;
}

public sealed partial class ObjectHeadersToolViewModel : Tool
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private readonly SharedObjectCache _sharedCache;
    private CancellationTokenSource? _loadCts;
    private string? _loadedTargetKey;

    private AccountProfile? _currentAccount;
    private S3ObjectItem? _currentItem;
    private bool _currentRequesterPays;
    private string? _loadedExpires;
    private readonly List<HeaderKeyValueRow> _selectedEntries = [];

    [ObservableProperty] private string _summaryBanner = "Select an object to inspect, copy, or edit HTTP Headers & Properties.";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasObject;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private HeaderKeyValueRow? _selectedEntry;

    [ObservableProperty] private string _editContentType = string.Empty;
    [ObservableProperty] private string _editCacheControl = string.Empty;
    [ObservableProperty] private string _editContentDisposition = string.Empty;
    [ObservableProperty] private string _editContentEncoding = string.Empty;
    [ObservableProperty] private string _editStorageClass = "STANDARD";

    public IReadOnlyList<string> StorageClasses => S3StorageClasses.All;
    public ObservableCollection<HeaderKeyValueRow> Entries { get; } = [];
    public ObservableCollection<EditableMetadataPair> EditableUserMetadata { get; } = [];

    public int SelectedCount => _selectedEntries.Count;
    public string CopySelectedButtonLabel => SelectedCount > 1 ? $"Copy ({SelectedCount})" : "Copy Value";
    public bool CanCopyAll => Entries.Count > 0;
    public bool CanCopySelected => _selectedEntries.Count > 0 || SelectedEntry is not null;
    public bool CanEditObject => HasObject && !IsLoading && _currentAccount is { IsLocalFileSystem: false };

    public Action<AccountProfile, S3ObjectItem>? OnRequestWebUrls { get; set; }
    public Action<AccountProfile, S3ObjectItem>? OnRequestStorageClassOrGlacier { get; set; }

    public ObjectHeadersToolViewModel(IMultiAccountConnectionPool pool, IDialogService dialogs, SharedObjectCache sharedCache)
    {
        _pool = pool;
        _dialogs = dialogs;
        _sharedCache = sharedCache;
        Id = "HeadersTool";
        Title = "Headers & Properties";
        CanClose = false;
    }

    partial void OnHasObjectChanged(bool value) => NotifyCommandStates();
    partial void OnIsLoadingChanged(bool value) => NotifyCommandStates();
    partial void OnSelectedEntryChanged(HeaderKeyValueRow? value) => NotifyCommandStates();

    public void UpdateSelectedEntries(IEnumerable<HeaderKeyValueRow> selected)
    {
        var set = selected.ToHashSet();
        _selectedEntries.Clear();
        foreach (var row in Entries)
        {
            if (set.Contains(row))
            {
                _selectedEntries.Add(row);
            }
        }

        SelectedEntry = _selectedEntries.LastOrDefault();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CopySelectedButtonLabel));
        OnPropertyChanged(nameof(CanCopySelected));
        NotifyCommandStates();
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanEditObject));
        CopyAllHeadersCommand.NotifyCanExecuteChanged();
        CopySelectedValueCommand.NotifyCanExecuteChanged();
        CopySelectedPairCommand.NotifyCanExecuteChanged();
        ToggleEditModeCommand.NotifyCanExecuteChanged();
        SaveHeadersCommand.NotifyCanExecuteChanged();
        OpenWebUrlsCommand.NotifyCanExecuteChanged();
        OpenStorageClassOrGlacierCommand.NotifyCanExecuteChanged();
    }

    public async Task LoadMetadataAsync(AccountProfile account, S3ObjectItem? item, bool requesterPays, bool forceRefresh = false)
    {
        if (item is null || item.IsPrefix)
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            _loadedTargetKey = null;
            _currentAccount = account;
            _currentItem = item;
            _currentRequesterPays = requesterPays;
            Entries.Clear();
            _selectedEntries.Clear();
            EditableUserMetadata.Clear();
            SelectedEntry = null;
            OnPropertyChanged(nameof(SelectedCount));
            OnPropertyChanged(nameof(CopySelectedButtonLabel));
            OnPropertyChanged(nameof(CanCopySelected));
            IsEditMode = false;
            HasObject = false;
            SummaryBanner = "Select a file object to inspect, copy, or edit HTTP Headers & Properties.";
            NotifyCommandStates();
            return;
        }

        var targetKey = $"{account.Id:D}|{item.BucketName}|{item.Key}|{item.ETag}";
        if (!forceRefresh && _loadedTargetKey == targetKey && Entries.Count > 0)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        Entries.Clear();
        _selectedEntries.Clear();
        EditableUserMetadata.Clear();
        SelectedEntry = null;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CopySelectedButtonLabel));
        OnPropertyChanged(nameof(CanCopySelected));
        IsEditMode = false;

        _currentAccount = account;
        _currentItem = item;
        _currentRequesterPays = requesterPays;
        _loadedExpires = null;
        // Keep HasObject = false until metadata is loaded so user can never save stale headers onto the newly selected object!
        HasObject = false;

        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            _loadedTargetKey = null;
            SummaryBanner = $"Account '{account.DisplayName}' is disconnected.";
            NotifyCommandStates();
            return;
        }

        if (!forceRefresh && _sharedCache.TryGetMetadata(item.Address, out var cachedMeta) && cachedMeta is not null)
        {
            PopulateFromMetadata(account, item, cachedMeta);
            HasObject = true;
            _loadedTargetKey = targetKey;
            NotifyCommandStates();
            return;
        }

        var currentCts = new CancellationTokenSource();
        _loadCts = currentCts;
        var ct = currentCts.Token;

        IsLoading = true;
        SummaryBanner = $"Loading HEAD metadata for [{account.Alias}] {item.BucketName}/{item.Key}...";

        try
        {
            var meta = await session.GetObjectMetadataAsync(item.Address, requesterPays, ct);
            if (!ReferenceEquals(_loadCts, currentCts) || ct.IsCancellationRequested)
            {
                return;
            }

            _sharedCache.SetMetadata(meta);
            PopulateFromMetadata(account, item, meta);
            HasObject = true;
            _loadedTargetKey = targetKey;
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                _loadedTargetKey = null;
                HasObject = false;
                SummaryBanner = $"Failed to load headers: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                IsLoading = false;
                NotifyCommandStates();
            }
        }
    }

    private void PopulateFromMetadata(AccountProfile account, S3ObjectItem item, ObjectDetailedMetadata meta)
    {
        EditContentType = meta.ContentType;
        EditCacheControl = meta.CacheControl ?? string.Empty;
        EditContentDisposition = meta.ContentDisposition ?? string.Empty;
        EditContentEncoding = meta.ContentEncoding ?? string.Empty;
        EditStorageClass = string.IsNullOrWhiteSpace(meta.StorageClass) ? "STANDARD" : meta.StorageClass;
        _loadedExpires = meta.Expires;

        if (account.IsLocalFileSystem)
        {
            var localPath = LocalFileSystemPathHelper.ToLocalPath(item.BucketName, item.Key);
            Entries.Add(new("Property", "Local Path", localPath));
            Entries.Add(new("Property", "Location", account.DisplayName));
            Entries.Add(new("Property", "Size", $"{S3PathHelper.FormatByteSize(meta.ContentLength)} ({meta.ContentLength:N0} bytes)"));
            Entries.Add(new("Property", "Detected MIME", meta.ContentType));
            if (meta.LastModifiedUtc is DateTimeOffset localDt)
            {
                Entries.Add(new("Property", "Last Modified", localDt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")));
            }

            foreach (var (k, v) in meta.Headers.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                Entries.Add(new("File Info", k, v));
            }

            SummaryBanner = $"{localPath}  •  {S3PathHelper.FormatByteSize(meta.ContentLength)}";
            return;
        }

        Entries.Add(new("Property", "S3 URI", item.Address.ToDisplayUri(account.Alias)));
        Entries.Add(new("Property", "Account", $"{account.DisplayName} ({ProviderPresets.Get(account.ProviderType).DisplayName})"));
        Entries.Add(new("Property", "Content-Length", $"{S3PathHelper.FormatByteSize(meta.ContentLength)} ({meta.ContentLength:N0} bytes)"));
        Entries.Add(new("Property", "Content-Type", meta.ContentType));
        Entries.Add(new("Property", "ETag", meta.ETag));
        Entries.Add(new("Property", "Storage Class", meta.StorageClass));
        Entries.Add(new("Property", "Server-Side Encryption", meta.ServerSideEncryption));
        if (!string.IsNullOrEmpty(meta.VersionId))
        {
            Entries.Add(new("Property", "Version ID", meta.VersionId));
        }

        if (meta.LastModifiedUtc is DateTimeOffset dt)
        {
            Entries.Add(new("Property", "Last-Modified", dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")));
        }

        if (meta.IsGlacierArchived)
        {
            var restoreText = meta.RestoreInProgress
                ? "Restore in progress"
                : meta.RestoreExpiryUtc is DateTimeOffset exp
                    ? $"Restored until {exp.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : "Archived (Glacier/Deep Archive)";
            Entries.Add(new("Glacier", "Restore Status", restoreText));
        }

        foreach (var (k, v) in meta.Headers.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            Entries.Add(new("HTTP Header", k, v));
        }

        foreach (var (k, v) in meta.UserMetadata.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            Entries.Add(new("User Metadata", k, v));
            EditableUserMetadata.Add(new EditableMetadataPair { Key = k, Value = v });
        }

        SummaryBanner = $"[{account.Alias}] {item.BucketName}/{item.Key}  •  {Entries.Count} fields";
    }

    [RelayCommand(CanExecute = nameof(CanCopyAll))]
    private async Task CopyAllHeadersAsync()
    {
        var text = string.Join(Environment.NewLine, Entries.Select(e => e.FormattedPair));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryBanner = $"Copied {Entries.Count} header/property line(s) to clipboard.";
    }

    [RelayCommand(CanExecute = nameof(CanCopySelected))]
    private async Task CopySelectedValueAsync()
    {
        var rows = GetEffectiveSelectedEntries();
        if (rows.Count == 0)
        {
            return;
        }

        var text = rows.Count == 1
            ? rows[0].Value
            : string.Join(Environment.NewLine, rows.Select(r => r.FormattedPair));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryBanner = rows.Count == 1
            ? $"Copied '{rows[0].Name}' value to clipboard."
            : $"Copied {rows.Count} selected header/property line(s) to clipboard.";
    }

    [RelayCommand(CanExecute = nameof(CanCopySelected))]
    private async Task CopySelectedPairAsync()
    {
        var rows = GetEffectiveSelectedEntries();
        if (rows.Count == 0)
        {
            return;
        }

        var text = string.Join(Environment.NewLine, rows.Select(r => r.FormattedPair));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryBanner = rows.Count == 1
            ? $"Copied '{rows[0].Name}: ...' to clipboard."
            : $"Copied {rows.Count} selected header/property pair(s) to clipboard.";
    }

    private IReadOnlyList<HeaderKeyValueRow> GetEffectiveSelectedEntries()
    {
        if (_selectedEntries.Count > 0)
        {
            return _selectedEntries;
        }

        return SelectedEntry is not null ? [SelectedEntry] : [];
    }

    [RelayCommand]
    private async Task CopyRowValueAsync(HeaderKeyValueRow? row)
    {
        if (row is not null)
        {
            await _dialogs.CopyTextToClipboardAsync(row.Value);
            SummaryBanner = $"Copied '{row.Name}' value to clipboard.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditObject))]
    private void ToggleEditMode()
    {
        if (HasObject)
        {
            IsEditMode = !IsEditMode;
        }
    }

    [RelayCommand]
    private void AddMetadataRow()
    {
        EditableUserMetadata.Add(new EditableMetadataPair { Key = "x-amz-meta-custom", Value = "" });
    }

    [RelayCommand]
    private void RemoveMetadataRow(EditableMetadataPair? pair)
    {
        if (pair is not null)
        {
            EditableUserMetadata.Remove(pair);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditObject))]
    private async Task SaveHeadersAsync()
    {
        // Capture local target snapshot before await so switching objects mid-save never corrupts cache/reload
        var account = _currentAccount;
        var item = _currentItem;
        var requesterPays = _currentRequesterPays;
        var preservedExpires = _loadedExpires;
        if (account is null || item is null)
        {
            return;
        }

        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        IsLoading = true;
        try
        {
            var metaDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in EditableUserMetadata)
            {
                var k = pair.Key.Trim();
                if (k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                {
                    k = k["x-amz-meta-".Length..];
                }

                if (!string.IsNullOrWhiteSpace(k))
                {
                    metaDict[k] = pair.Value.Trim();
                }
            }

            await session.UpdateObjectHeadersAndStorageClassAsync(new ObjectHeadersUpdateRequest
            {
                BucketName = item.BucketName,
                Key = item.Key,
                ContentType = EditContentType,
                CacheControl = EditCacheControl,
                ContentDisposition = EditContentDisposition,
                ContentEncoding = EditContentEncoding,
                Expires = preservedExpires,
                StorageClass = EditStorageClass,
                UserMetadata = metaDict
            });

            _sharedCache.InvalidateObject(account.Id, item.BucketName, item.Key);
            _loadedTargetKey = null;
            IsEditMode = false;
            if (_currentAccount?.Id == account.Id && _currentItem?.Key == item.Key && _currentItem?.BucketName == item.BucketName)
            {
                await LoadMetadataAsync(account, item, requesterPays, forceRefresh: true);
            }
        }
        catch (Exception ex)
        {
            SummaryBanner = $"Save headers failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasObject))]
    private void OpenWebUrls()
    {
        if (_currentAccount is not null && _currentItem is not null)
        {
            OnRequestWebUrls?.Invoke(_currentAccount, _currentItem);
        }
    }

    [RelayCommand(CanExecute = nameof(HasObject))]
    private void OpenStorageClassOrGlacier()
    {
        if (_currentAccount is not null && _currentItem is not null)
        {
            OnRequestStorageClassOrGlacier?.Invoke(_currentAccount, _currentItem);
        }
    }
}
