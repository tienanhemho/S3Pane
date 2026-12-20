using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.Core.Models;

namespace S3Pane.App.ViewModels;

public sealed partial class AccountExplorerToolViewModel : Tool
{
    public ObservableCollection<AccountNodeViewModel> Accounts { get; } = [];
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];

    public bool HasNoCloudAccounts => !Accounts.Any(a => a.IsCloudAccount);

    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private AccountNodeViewModel? _selectedAccount;
    [ObservableProperty] private BucketNodeViewModel? _selectedBucket;

    public Func<Task>? OnAddAccountRequested { get; set; }
    public Func<Task>? OnConnectAllRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnConnectAccountRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnDisconnectAccountRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnEditAccountRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnDeleteAccountRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnRefreshAccountBucketsRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnAutoHideInaccessibleBucketsRequested { get; set; }
    public Func<AccountNodeViewModel, Task>? OnCreateBucketRequested { get; set; }
    public Func<AccountNodeViewModel?, Task>? OnAddExternalBucketRequested { get; set; }
    public Func<BucketNodeViewModel, Task>? OnActivateBucketRequested { get; set; }
    public Func<BucketNodeViewModel, bool, Task>? OnOpenBucketRequested { get; set; }
    public Func<BucketNodeViewModel, int, Task>? OnOpenBucketPropertiesRequested { get; set; }
    public Func<BucketNodeViewModel, Task>? OnShareBucketRequested { get; set; }
    public Func<BucketNodeViewModel, Task>? OnHideBucketRequested { get; set; }
    public Func<BucketNodeViewModel, Task>? OnUnhideBucketRequested { get; set; }
    public Func<BucketNodeViewModel, Task>? OnDeleteBucketRequested { get; set; }
    public Func<BookmarkItem, Task>? OnOpenBookmarkRequested { get; set; }
    public Func<BookmarkItem, Task>? OnDeleteBookmarkRequested { get; set; }
    public Func<string, Task>? OnOpenLocalQuickFolderRequested { get; set; }

    public AccountExplorerToolViewModel()
    {
        Id = "AccountExplorerTool";
        Title = "Accounts & Buckets";
        CanClose = false;
        Accounts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoCloudAccounts));
    }

    partial void OnFilterTextChanged(string value) => RefreshAllAccountFilters();

    public void RefreshAllAccountFilters()
    {
        foreach (var account in Accounts)
        {
            account.ApplyFilter(FilterText);
        }
    }

    [RelayCommand]
    private Task AddAccountAsync() => OnAddAccountRequested?.Invoke() ?? Task.CompletedTask;

    [RelayCommand]
    private Task ConnectAllAsync() => OnConnectAllRequested?.Invoke() ?? Task.CompletedTask;

    [RelayCommand]
    private Task ConnectAccountAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false, IsConnected: false }
            ? (OnConnectAccountRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task DisconnectAccountAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false, IsConnected: true }
            ? (OnDisconnectAccountRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task EditAccountAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false }
            ? (OnEditAccountRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task DeleteAccountAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false }
            ? (OnDeleteAccountRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task RefreshAccountAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false, IsConnected: true }
            ? (OnRefreshAccountBucketsRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task AutoHideInaccessibleBucketsAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false, IsConnected: true }
            ? (OnAutoHideInaccessibleBucketsRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task CreateBucketAsync(AccountNodeViewModel? account) =>
        account is { IsBusy: false }
            ? (OnCreateBucketRequested?.Invoke(account) ?? Task.CompletedTask)
            : Task.CompletedTask;

    [RelayCommand]
    private Task AddExternalBucketAsync(AccountNodeViewModel? account) =>
        OnAddExternalBucketRequested?.Invoke(account) ?? Task.CompletedTask;

    [RelayCommand]
    private Task ActivateBucketAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnActivateBucketRequested?.Invoke(bucket) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenBucketLeftAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnOpenBucketRequested?.Invoke(bucket, false) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenBucketRightAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnOpenBucketRequested?.Invoke(bucket, true) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenBucketPropertiesAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnOpenBucketPropertiesRequested?.Invoke(bucket, 0) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenBucketMetricsAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnOpenBucketPropertiesRequested?.Invoke(bucket, 7) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task ShareBucketAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnShareBucketRequested?.Invoke(bucket) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task HideBucketAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnHideBucketRequested?.Invoke(bucket) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task UnhideBucketAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnUnhideBucketRequested?.Invoke(bucket) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task DeleteBucketAsync(BucketNodeViewModel? bucket) =>
        bucket is not null ? (OnDeleteBucketRequested?.Invoke(bucket) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenBookmarkAsync(BookmarkItem? bookmark) =>
        bookmark is not null ? (OnOpenBookmarkRequested?.Invoke(bookmark) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task DeleteBookmarkAsync(BookmarkItem? bookmark) =>
        bookmark is not null ? (OnDeleteBookmarkRequested?.Invoke(bookmark) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenLocalQuickFolderAsync(string? folderKind) =>
        !string.IsNullOrWhiteSpace(folderKind)
            ? (OnOpenLocalQuickFolderRequested?.Invoke(folderKind) ?? Task.CompletedTask)
            : Task.CompletedTask;
}
