using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed class ObjectVersionRowViewModel(ObjectVersionItem item)
{
    private static readonly IBrush DeleteMarkerBrush = new SolidColorBrush(Color.Parse("#E06C75"));
    private static readonly IBrush LatestBrush = new SolidColorBrush(Color.Parse("#52C98A"));
    private static readonly IBrush HistoricalBrush = new SolidColorBrush(Color.Parse("#74ABF7"));

    public ObjectVersionItem Item { get; } = item;

    public string StatusBadge => Item.IsDeleteMarker
        ? "✕ Delete Marker"
        : Item.IsLatest
            ? "★ Latest"
            : "Historical";

    public IBrush StatusBrush => Item.IsDeleteMarker
        ? DeleteMarkerBrush
        : Item.IsLatest
            ? LatestBrush
            : HistoricalBrush;

    public string VersionIdDisplay => Item.VersionId;
    public string Key => Item.Key;
    public string SizeDisplay => Item.IsDeleteMarker ? "—" : S3PathHelper.FormatByteSize(Item.SizeBytes);
    public string LastModifiedDisplay => Item.LastModifiedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
    public string StorageClass => Item.IsDeleteMarker ? "—" : Item.StorageClass;
    public string ETag => Item.ETag;
}

public sealed partial class VersionsToolViewModel : Tool
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private readonly SharedObjectCache _sharedCache;
    private CancellationTokenSource? _loadCts;

    private AccountProfile? _currentAccount;
    private string? _currentBucket;
    private string _currentPrefix = string.Empty;
    private string? _loadedTargetKey;

    public Action<Guid, string, string>? OnVersionMutated { get; set; }

    public ObservableCollection<ObjectVersionRowViewModel> Versions { get; } = [];

    [ObservableProperty] private ObjectVersionRowViewModel? _selectedVersion;
    [ObservableProperty] private string _statusBanner = "Select an object to inspect version history & Delete Markers.";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasTarget;

    public bool CanDownloadSelected => SelectedVersion is not null && !SelectedVersion.Item.IsDeleteMarker && !IsLoading;
    // Allow restoring historical versions OR undeleting an active Delete Marker (IsDeleteMarker && IsLatest)!
    public bool CanRestoreSelected => SelectedVersion is not null && (!SelectedVersion.Item.IsLatest || SelectedVersion.Item.IsDeleteMarker) && !IsLoading;
    public bool CanDeleteSelected => SelectedVersion is not null && !IsLoading;
    public bool CanRefresh => HasTarget && !IsLoading;
    public bool CanCopyVersionId => SelectedVersion is not null && !string.IsNullOrEmpty(SelectedVersion.VersionIdDisplay);

    public VersionsToolViewModel(IMultiAccountConnectionPool pool, IDialogService dialogs, SharedObjectCache sharedCache)
    {
        _pool = pool;
        _dialogs = dialogs;
        _sharedCache = sharedCache;
        Id = "VersionsTool";
        Title = "Versions";
        CanClose = false;
    }

    partial void OnSelectedVersionChanged(ObjectVersionRowViewModel? value) => NotifyCommandStates();
    partial void OnIsLoadingChanged(bool value) => NotifyCommandStates();
    partial void OnHasTargetChanged(bool value) => NotifyCommandStates();

    private void NotifyCommandStates()
    {
        DownloadSelectedVersionCommand.NotifyCanExecuteChanged();
        RestoreSelectedVersionCommand.NotifyCanExecuteChanged();
        DeleteSelectedVersionCommand.NotifyCanExecuteChanged();
        CopySelectedVersionIdCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
    }

    public async Task LoadVersionsAsync(AccountProfile account, string bucketName, string keyOrPrefix, bool forceRefresh = false)
    {
        var targetKey = $"{account.Id:D}|{bucketName}|{keyOrPrefix}";
        if (!forceRefresh && _loadedTargetKey == targetKey)
        {
            return;
        }

        _currentAccount = account;
        _currentBucket = bucketName;
        _currentPrefix = keyOrPrefix;
        HasTarget = !string.IsNullOrEmpty(bucketName);
        await RefreshAsync();
    }

    public void ClearTarget()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _loadedTargetKey = null;
        _currentAccount = null;
        _currentBucket = null;
        _currentPrefix = string.Empty;
        Versions.Clear();
        SelectedVersion = null;
        HasTarget = false;
        StatusBanner = "Select an object to inspect version history & Delete Markers.";
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public async Task RefreshAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        Versions.Clear();
        SelectedVersion = null;

        var account = _currentAccount;
        var bucket = _currentBucket;
        var prefix = _currentPrefix;
        if (account is null || string.IsNullOrEmpty(bucket))
        {
            HasTarget = false;
            StatusBanner = "Select an object to inspect version history & Delete Markers.";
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
        StatusBanner = $"Loading versions for [{account.Alias}] {bucket}/{prefix}...";

        try
        {
            var rawItems = await session.ListObjectVersionsAsync(bucket, prefix, ct: ct);
            if (!ReferenceEquals(_loadCts, currentCts) || ct.IsCancellationRequested)
            {
                return;
            }

            // When inspecting an object key (not a folder prefix ending with '/'), filter to exact key so sibling keys never mix!
            var isExactKey = !string.IsNullOrEmpty(prefix) && !prefix.EndsWith('/');
            var items = isExactKey
                ? rawItems.Where(v => v.Key.Equals(prefix, StringComparison.Ordinal)).ToList()
                : rawItems;

            foreach (var v in items)
            {
                Versions.Add(new ObjectVersionRowViewModel(v));
            }

            _loadedTargetKey = $"{account.Id:D}|{bucket}|{prefix}";

            StatusBanner = items.Count == 0
                ? $"No versions found for [{account.Alias}] {bucket}/{prefix}."
                : $"[{account.Alias}] {bucket}/{prefix}  •  {items.Count} version(s)";
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (NotSupportedException ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                _loadedTargetKey = $"{account.Id:D}|{bucket}|{prefix}";
                StatusBanner = ex.Message;
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                _loadedTargetKey = null;
                StatusBanner = $"Failed to list versions: {ex.Message}";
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

    [RelayCommand(CanExecute = nameof(CanCopyVersionId))]
    private async Task CopySelectedVersionIdAsync()
    {
        if (SelectedVersion is not null)
        {
            await _dialogs.CopyTextToClipboardAsync(SelectedVersion.VersionIdDisplay);
            StatusBanner = $"Copied VersionId '{SelectedVersion.VersionIdDisplay}' to clipboard.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestoreSelected))]
    private async Task RestoreSelectedVersionAsync()
    {
        var account = _currentAccount;
        var bucket = _currentBucket;
        var selected = SelectedVersion;
        if (selected is null || account is null || string.IsNullOrEmpty(bucket))
        {
            return;
        }

        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        var item = selected.Item;
        if (item.IsDeleteMarker)
        {
            var confirmUndel = await _dialogs.ShowConfirmAsync(
                "Remove Delete Marker",
                $"Delete the Delete Marker (VersionId: {item.VersionId}) to restore '{item.Key}'?");
            if (!confirmUndel) return;

            IsLoading = true;
            try
            {
                await session.DeleteObjectVersionAsync(bucket, item.Key, item.VersionId);
                _sharedCache.InvalidateObject(account.Id, bucket, item.Key);
                _loadedTargetKey = null;
                OnVersionMutated?.Invoke(account.Id, bucket, item.Key);
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync("Restore Failed", ex.Message);
            }
            finally
            {
                IsLoading = false;
            }

            return;
        }

        IsLoading = true;
        try
        {
            await session.RestoreObjectVersionAsync(bucket, item.Key, item.VersionId);
            _sharedCache.InvalidateObject(account.Id, bucket, item.Key);
            _loadedTargetKey = null;
            OnVersionMutated?.Invoke(account.Id, bucket, item.Key);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Restore Version Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDownloadSelected))]
    private async Task DownloadSelectedVersionAsync()
    {
        if (SelectedVersion is null || SelectedVersion.Item.IsDeleteMarker || _currentAccount is null || string.IsNullOrEmpty(_currentBucket))
        {
            return;
        }

        var session = _pool.GetSession(_currentAccount.Id);
        if (session is null) return;

        var item = SelectedVersion.Item;
        var suggested = Path.GetFileName(item.Key);
        var savePath = await _dialogs.PickDownloadFilePathAsync(suggested);
        if (string.IsNullOrWhiteSpace(savePath)) return;

        IsLoading = true;
        try
        {
            var address = new ObjectAddress(_currentAccount.Id, _currentBucket, item.Key, item.VersionId);
            await using var stream = await session.OpenReadStreamAsync(address);
            await using var fs = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 131_072, useAsync: true);
            await stream.CopyToAsync(fs);
            StatusBanner = $"Downloaded version '{item.VersionId}' to {savePath}.";
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Download Version Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    private async Task DeleteSelectedVersionAsync()
    {
        var account = _currentAccount;
        var bucket = _currentBucket;
        var selected = SelectedVersion;
        if (selected is null || account is null || string.IsNullOrEmpty(bucket))
        {
            return;
        }

        var item = selected.Item;
        var confirm = await _dialogs.ShowConfirmAsync(
            "Permanently Delete Version",
            $"Permanently delete version '{item.VersionId}' of '{item.Key}'? This cannot be undone.");
        if (!confirm) return;

        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        IsLoading = true;
        try
        {
            await session.DeleteObjectVersionAsync(bucket, item.Key, item.VersionId);
            _sharedCache.InvalidateObject(account.Id, bucket, item.Key);
            _loadedTargetKey = null;
            OnVersionMutated?.Invoke(account.Id, bucket, item.Key);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Delete Version Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }
}
