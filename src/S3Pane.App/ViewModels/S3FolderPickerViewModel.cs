using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed record S3PickerFolderItem(string Name, string FullPrefix);

public sealed partial class S3FolderPickerViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private readonly List<S3PickerFolderItem> _allFolders = [];

    private bool _isInitializing = true;
    private bool _hasOpened;
    private AccountProfile? _initialAccount;
    private string? _initialBucket;
    private string _initialPrefix = string.Empty;
    private CancellationTokenSource? _bucketsCts;
    private CancellationTokenSource? _foldersCts;

    public string WindowTitle { get; }
    public ObservableCollection<AccountProfile> ConnectedAccounts { get; } = [];
    public ObservableCollection<string> Buckets { get; } = [];
    public ObservableCollection<S3PickerFolderItem> DisplayedFolders { get; } = [];

    [ObservableProperty] private AccountProfile? _selectedAccount;
    [ObservableProperty] private string? _selectedBucket;
    [ObservableProperty] private string _currentPrefix = string.Empty;
    [ObservableProperty] private S3PickerFolderItem? _selectedFolder;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Choose an S3 account, bucket, and folder.";

    public bool CanNavigateUp => !string.IsNullOrEmpty(CurrentPrefix);
    public bool CanSelect => SelectedAccount is not null && !string.IsNullOrWhiteSpace(SelectedBucket);
    public bool CanCreateFolder => CanSelect && !IsBusy;

    public string CurrentBrowseUri => SelectedAccount is not null && !string.IsNullOrWhiteSpace(SelectedBucket)
        ? new ObjectAddress(SelectedAccount.Id, SelectedBucket, CurrentPrefix).ToDisplayUri(SelectedAccount.Alias)
        : string.Empty;

    public string EffectiveSelectedUri
    {
        get
        {
            if (SelectedAccount is null || string.IsNullOrWhiteSpace(SelectedBucket))
            {
                return string.Empty;
            }

            var prefix = SelectedFolder is not null ? SelectedFolder.FullPrefix : CurrentPrefix;
            return new ObjectAddress(SelectedAccount.Id, SelectedBucket, prefix).ToDisplayUri(SelectedAccount.Alias);
        }
    }

    public string? ResultUri { get; private set; }
    public event Action<bool>? CloseRequested;

    public S3FolderPickerViewModel(
        IMultiAccountConnectionPool pool,
        IDialogService dialogs,
        string title,
        string? initialS3Uri = null)
    {
        _pool = pool;
        _dialogs = dialogs;
        WindowTitle = string.IsNullOrWhiteSpace(title) ? "Browse S3 Location" : title;

        foreach (var session in _pool.GetActiveSessions()
            .Where(s => !s.Profile.IsLocalFileSystem)
            .OrderBy(s => s.Profile.DisplayName))
        {
            ConnectedAccounts.Add(session.Profile);
        }

        if (!string.IsNullOrWhiteSpace(initialS3Uri))
        {
            var parsed = S3CliUriParser.Parse(initialS3Uri);
            if (parsed.IsS3 && !string.IsNullOrWhiteSpace(parsed.AccountAlias))
            {
                _initialAccount = ConnectedAccounts.FirstOrDefault(a =>
                                      a.Alias.Equals(parsed.AccountAlias, StringComparison.OrdinalIgnoreCase))
                                  ?? ConnectedAccounts.FirstOrDefault(a =>
                                      a.DisplayName.Equals(parsed.AccountAlias, StringComparison.OrdinalIgnoreCase));
                _initialBucket = string.IsNullOrWhiteSpace(parsed.BucketName) ? null : parsed.BucketName;
                _initialPrefix = S3PathHelper.NormalizePrefix(parsed.KeyOrPrefix);
            }
        }

        _initialAccount ??= ConnectedAccounts.FirstOrDefault();
        SelectedAccount = _initialAccount;
        if (!string.IsNullOrWhiteSpace(_initialBucket))
        {
            Buckets.Add(_initialBucket);
            SelectedBucket = _initialBucket;
        }

        CurrentPrefix = _initialPrefix;
    }

    public void OnWindowOpened()
    {
        if (_hasOpened)
        {
            return;
        }

        _hasOpened = true;
        _isInitializing = true;
        try
        {
            if (_initialAccount is not null)
            {
                SelectedAccount = _initialAccount;
                if (!string.IsNullOrWhiteSpace(_initialBucket) &&
                    !Buckets.Contains(_initialBucket, StringComparer.OrdinalIgnoreCase))
                {
                    Buckets.Add(_initialBucket);
                }

                SelectedBucket = null;
                SelectedBucket = _initialBucket;
                CurrentPrefix = _initialPrefix;
            }
        }
        finally
        {
            _isInitializing = false;
        }

        NotifyUriProperties();
        if (SelectedAccount is not null)
        {
            _ = LoadBucketsAsync(SelectedAccount, _initialBucket, _initialPrefix);
        }
        else
        {
            StatusText = "No connected S3 cloud accounts. Connect an account in the main window first.";
        }
    }

    partial void OnSelectedAccountChanged(AccountProfile? value)
    {
        NotifyUriProperties();
        if (!_isInitializing && value is not null)
        {
            CurrentPrefix = string.Empty;
            SelectedFolder = null;
            _ = LoadBucketsAsync(value, preferredBucket: null, initialPrefix: string.Empty);
        }
    }

    partial void OnSelectedBucketChanged(string? value)
    {
        NotifyUriProperties();
        if (!_isInitializing && !string.IsNullOrWhiteSpace(value))
        {
            CurrentPrefix = string.Empty;
            SelectedFolder = null;
            _ = LoadFoldersAsync();
        }
    }

    partial void OnCurrentPrefixChanged(string value)
    {
        SelectedFolder = null;
        NotifyUriProperties();
    }

    partial void OnSelectedFolderChanged(S3PickerFolderItem? value) => NotifyUriProperties();
    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnIsBusyChanged(bool value) => NotifyUriProperties();

    private void NotifyUriProperties()
    {
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanCreateFolder));
        OnPropertyChanged(nameof(CurrentBrowseUri));
        OnPropertyChanged(nameof(EffectiveSelectedUri));
        NavigateUpCommand.NotifyCanExecuteChanged();
        CreateFolderCommand.NotifyCanExecuteChanged();
        ConfirmSelectCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadBucketsAsync(AccountProfile account, string? preferredBucket, string initialPrefix)
    {
        _bucketsCts?.Cancel();
        _bucketsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _bucketsCts = cts;

        var desired = string.IsNullOrWhiteSpace(preferredBucket) ? null : preferredBucket.Trim();
        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            StatusText = $"Account '{account.DisplayName}' is disconnected.";
            return;
        }

        IsBusy = true;
        StatusText = $"Loading buckets for [{account.Alias}]...";

        try
        {
            var buckets = await session.ListBucketsAsync(cts.Token);
            if (!ReferenceEquals(_bucketsCts, cts) || cts.IsCancellationRequested)
            {
                return;
            }

            var names = new List<string>(buckets.Count + 1);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in buckets)
            {
                if (!string.IsNullOrWhiteSpace(b.Name) && seen.Add(b.Name))
                {
                    names.Add(b.Name);
                }
            }

            if (desired is not null && !seen.Contains(desired))
            {
                names.Insert(0, desired);
            }

            _isInitializing = true;
            try
            {
                Buckets.Clear();
                foreach (var n in names)
                {
                    Buckets.Add(n);
                }

                var matched = desired is not null
                    ? names.FirstOrDefault(n => n.Equals(desired, StringComparison.OrdinalIgnoreCase))
                    : null;
                var chosen = matched ?? (names.Count > 0 ? names[0] : null);
                SelectedBucket = null;
                SelectedBucket = chosen;
                CurrentPrefix = matched is not null ? S3PathHelper.NormalizePrefix(initialPrefix) : string.Empty;

                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_bucketsCts, cts) && !cts.IsCancellationRequested && chosen is not null && Buckets.Contains(chosen, StringComparer.Ordinal))
                    {
                        var prevInit = _isInitializing;
                        _isInitializing = true;
                        SelectedBucket = null;
                        SelectedBucket = chosen;
                        _isInitializing = prevInit;
                        NotifyUriProperties();
                    }
                }, DispatcherPriority.Loaded);
            }
            finally
            {
                _isInitializing = false;
            }

            NotifyUriProperties();
            if (!string.IsNullOrWhiteSpace(SelectedBucket))
            {
                await LoadFoldersAsync();
            }
            else
            {
                _allFolders.Clear();
                DisplayedFolders.Clear();
                StatusText = $"No buckets found in [{account.Alias}].";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_bucketsCts, cts))
            {
                StatusText = $"Bucket list unavailable ({ex.Message}).";
                if (!string.IsNullOrWhiteSpace(SelectedBucket))
                {
                    await LoadFoldersAsync();
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_bucketsCts, cts))
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    public async Task RefreshAsync() => await LoadFoldersAsync();

    public async Task LoadFoldersAsync()
    {
        var account = SelectedAccount;
        var bucket = SelectedBucket;
        if (account is null || string.IsNullOrWhiteSpace(bucket))
        {
            _allFolders.Clear();
            DisplayedFolders.Clear();
            return;
        }

        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            StatusText = $"Account '{account.DisplayName}' is disconnected.";
            return;
        }

        _foldersCts?.Cancel();
        _foldersCts?.Dispose();
        var cts = new CancellationTokenSource();
        _foldersCts = cts;

        IsBusy = true;
        _allFolders.Clear();
        DisplayedFolders.Clear();
        SelectedFolder = null;
        StatusText = $"Loading folders in {CurrentBrowseUri}...";

        try
        {
            string? token = null;
            var pages = 0;
            do
            {
                var page = await session.ListObjectsAsync(
                    bucket,
                    CurrentPrefix,
                    continuationToken: token,
                    maxKeys: 1000,
                    requesterPays: account.DefaultRequesterPays,
                    ct: cts.Token);

                if (!ReferenceEquals(_foldersCts, cts) || cts.IsCancellationRequested)
                {
                    return;
                }

                foreach (var item in page.Items)
                {
                    if (item.IsPrefix)
                    {
                        var cleanName = item.Name.TrimEnd('/');
                        if (!string.IsNullOrEmpty(cleanName))
                        {
                            _allFolders.Add(new S3PickerFolderItem(cleanName + "/", S3PathHelper.NormalizePrefix(item.Key)));
                        }
                    }
                }

                token = page.NextContinuationToken;
                pages++;
            } while (!string.IsNullOrEmpty(token) && pages < 5);

            _allFolders.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            ApplyFilter();

            StatusText = _allFolders.Count == 0
                ? $"No subfolders inside {CurrentBrowseUri} — click Select Folder to use this location."
                : $"{_allFolders.Count:N0} folder(s) — Double-click to open, or click Select Folder.";
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_foldersCts, cts))
            {
                StatusText = $"Failed to list folders: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_foldersCts, cts))
            {
                IsBusy = false;
            }
        }
    }

    public async Task EnterFolderAsync(S3PickerFolderItem? folder)
    {
        if (folder is null)
        {
            return;
        }

        FilterText = string.Empty;
        CurrentPrefix = folder.FullPrefix;
        await LoadFoldersAsync();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateUp))]
    private async Task NavigateUpAsync()
    {
        if (!CanNavigateUp)
        {
            return;
        }

        FilterText = string.Empty;
        CurrentPrefix = S3PathHelper.GetParentPrefix(CurrentPrefix);
        await LoadFoldersAsync();
    }

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private async Task CreateFolderAsync()
    {
        var account = SelectedAccount;
        var bucket = SelectedBucket;
        if (account is null || string.IsNullOrWhiteSpace(bucket))
        {
            return;
        }

        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            return;
        }

        var name = await _dialogs.ShowPromptAsync(
            "Create New S3 Folder",
            $"Create folder inside {CurrentBrowseUri}:",
            "Folder name");

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            var newKey = S3PathHelper.CombinePrefixAndName(CurrentPrefix, name.Trim(), isFolder: true);
            await session.CreateFolderAsync(bucket, newKey);
            CurrentPrefix = newKey;
            await LoadFoldersAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Create folder failed: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void ConfirmSelect()
    {
        ResultUri = EffectiveSelectedUri;
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel()
    {
        ResultUri = null;
        CloseRequested?.Invoke(false);
    }

    private void ApplyFilter()
    {
        var query = FilterText.Trim();
        DisplayedFolders.Clear();
        foreach (var f in _allFolders)
        {
            if (string.IsNullOrEmpty(query) || f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                DisplayedFolders.Add(f);
            }
        }
    }

    public void Dispose()
    {
        _bucketsCts?.Cancel();
        _bucketsCts?.Dispose();
        _bucketsCts = null;
        _foldersCts?.Cancel();
        _foldersCts?.Dispose();
        _foldersCts = null;
    }
}
