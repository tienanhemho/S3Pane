using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Models.TreeDataGrid;
using Avalonia.Controls.Selection;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Local;

namespace S3Pane.App.ViewModels;

public sealed record ObjectGridRowGroup(IReadOnlyList<ObjectRowViewModel> Items);

public sealed partial class ObjectBrowserTabViewModel : Document
{
    private const int CanonicalThumbnailWidth = 256;
    private const int GalleryMaxImageBytes = 12 * 1024 * 1024;
    private const int GalleryMaxTextBytes = 256 * 1024;

    private readonly IMultiAccountConnectionPool _pool;
    private readonly ITransferQueueService _transferQueue;
    private readonly IDialogService _dialogs;
    private readonly ThumbnailPipelineService _thumbnails;
    private readonly SecureObjectOpenerService _opener;
    private readonly SharedObjectCache _sharedCache;
    private readonly Func<ObjectBrowserTabViewModel, ObjectBrowserTabViewModel?> _getOppositeTab;
    private readonly Action<AccountProfile, S3ObjectItem?, bool> _onObjectSelected;
    private readonly Func<AccountProfile, string, string, Task> _onAddBookmark;
    private readonly Func<ObjectBrowserTabViewModel, string, string, Task>? _onSwitchLocalDrive;

    private readonly List<ObjectRowViewModel> _allLoadedRows = [];
    private readonly Dictionary<ObjectRowViewModel, CancellationTokenSource> _rowThumbCts = [];
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private string? _nextContinuationToken;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _galleryCts;
    private CancellationTokenSource? _filterDebounceCts;
    private CancellationTokenSource? _autoRefreshDebounceCts;
    private readonly HashSet<ObjectRowViewModel> _selectedGridRows = [];
    private ObjectRowViewModel? _selectionAnchorRow;
    private int _gridColumns = 5;
    private bool _isDisposed;
    private readonly IBrush _accentBrush;

    public event Action<ObjectBrowserTabViewModel>? TabFocused;

    public AccountProfile Account { get; }
    public string BucketName { get; }
    public bool IsRequesterPays { get; }

    public BulkObservableCollection<ObjectRowViewModel> DisplayedRows { get; } = [];
    public BulkObservableCollection<ObjectGridRowGroup> VirtualizedGridRows { get; } = [];
    public FlatTreeDataGridSource<ObjectRowViewModel> GridSource { get; }

    [ObservableProperty] private string _currentPrefix = string.Empty;
    [ObservableProperty] private string _uriBarText = string.Empty;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasMorePages;
    [ObservableProperty] private string _statusSummary = "Ready";
    [ObservableProperty] private ObjectRowViewModel? _selectedRow;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _hasFileSelection;
    [ObservableProperty] private BrowserViewMode _viewMode = BrowserViewMode.Details;
    [ObservableProperty] private bool _isThumbnailsPaused;
    [ObservableProperty] private bool _isServerSearchActive;
    [ObservableProperty] private bool _isCompactToolbar;
    [ObservableProperty] private bool _isNarrowToolbar;
    [ObservableProperty] private bool _isDragDropTargetActive;
    [ObservableProperty] private string _dragDropOverlayText = string.Empty;

    // Gallery stage properties
    [ObservableProperty] private Bitmap? _galleryPreviewBitmap;
    [ObservableProperty] private string _galleryPreviewText = string.Empty;
    [ObservableProperty] private bool _galleryShowImage;
    [ObservableProperty] private bool _galleryShowText;
    [ObservableProperty] private bool _galleryIsLoading;
    [ObservableProperty] private string _galleryStatusText = "Select an item in the filmstrip below to preview safely in RAM.";

    public string ProviderBadge => ProviderPresets.Get(Account.ProviderType).ShortBadge;
    public bool IsLocalTab => Account.IsLocalFileSystem;
    public bool IsCloudTab => !Account.IsLocalFileSystem;
    public string AccountDisplayName => Account.DisplayName;
    public IBrush AccentBrush => _accentBrush;
    public bool CanNavigateUp => !string.IsNullOrEmpty(CurrentPrefix);
    public bool CanGoBack => _backStack.Count > 0;
    public bool CanGoForward => _forwardStack.Count > 0;
    public bool CanOpenSelectedExternal => SelectedRow is { IsPrefix: false } row && (IsLocalTab || row.SecurityInfo.CanOpenExternally);
    public string UriBarPlaceholder => IsLocalTab
        ? (OperatingSystem.IsWindows() ? @"C:\Users\..." : "/home/...")
        : "s3://account/bucket/prefix/";
    public string CopyUriMenuHeader => IsLocalTab ? "📋 Copy Local Path" : "📋 Copy S3 URI";
    public string CopyUriButtonContent => IsLocalTab ? "📋 Path" : "📋 URI";
    public string CopyUriToolTip => IsLocalTab ? "Copy Local File / Folder Path" : "Copy S3 URI";
    public string OpenExternalMenuHeader => IsLocalTab ? "↗ Open with OS Default App" : "↗ Open with OS App (Sandboxed Temp + MoTW)...";
    public string RefreshToolTip => IsLocalTab ? "Refresh Local Folder (Ctrl+R)" : "Refresh from S3 (bypass cache, Ctrl+R)";

    public bool IsDetailsView => ViewMode == BrowserViewMode.Details;
    public bool IsMediumGridView => ViewMode == BrowserViewMode.MediumGrid;
    public bool IsLargeGridView => ViewMode == BrowserViewMode.LargeGrid;
    public bool IsGridView => ViewMode is BrowserViewMode.MediumGrid or BrowserViewMode.LargeGrid;
    public bool IsGalleryView => ViewMode == BrowserViewMode.Gallery;
    public bool IsVisualThumbnailMode => ViewMode != BrowserViewMode.Details;
    public bool IsWideToolbar => !IsCompactToolbar;
    public bool ShowWideS3Search => IsWideToolbar && IsCloudTab;
    public string UpButtonContent => IsCompactToolbar ? "⬆" : "⬆ Up";
    public string CompactUploadContent => IsNarrowToolbar ? "⬆" : "⬆ Upload";
    public string PauseThumbnailsMenuHeader => IsThumbnailsPaused ? "▶ Resume Thumbnails" : "⏸ Pause Thumbnails";

    public string CurrentViewModeBadge => ViewMode switch
    {
        BrowserViewMode.MediumGrid => IsNarrowToolbar ? "▦ ▾" : "▦ Grid ▾",
        BrowserViewMode.LargeGrid => IsNarrowToolbar ? "⊞ ▾" : "⊞ Large ▾",
        BrowserViewMode.Gallery => IsNarrowToolbar ? "🖼 ▾" : "🖼 Gallery ▾",
        _ => IsNarrowToolbar ? "☰ ▾" : "☰ Details ▾"
    };

    public double GridTileWidth => ViewMode == BrowserViewMode.LargeGrid ? 216 : 148;
    public double GridTileHeight => ViewMode == BrowserViewMode.LargeGrid ? 218 : 148;
    public double GridThumbHeight => ViewMode == BrowserViewMode.LargeGrid ? 150 : 88;

    public ObjectBrowserTabViewModel(
        AccountProfile account,
        string bucketName,
        string initialPrefix,
        bool isRequesterPays,
        IMultiAccountConnectionPool pool,
        ITransferQueueService transferQueue,
        IDialogService dialogs,
        ThumbnailPipelineService thumbnails,
        SecureObjectOpenerService opener,
        SharedObjectCache sharedCache,
        Func<ObjectBrowserTabViewModel, ObjectBrowserTabViewModel?> getOppositeTab,
        Action<AccountProfile, S3ObjectItem?, bool> onObjectSelected,
        Func<AccountProfile, string, string, Task> onAddBookmark,
        BrowserViewMode initialViewMode = BrowserViewMode.Details,
        Func<ObjectBrowserTabViewModel, string, string, Task>? onSwitchLocalDrive = null)
    {
        Account = account;
        _accentBrush = ParseBrush(account.AccentColorHex, "#FF9900");
        BucketName = account.IsLocalFileSystem ? LocalFileSystemPathHelper.NormalizeBucketRoot(bucketName) : bucketName;
        IsRequesterPays = isRequesterPays;
        _pool = pool;
        _transferQueue = transferQueue;
        _dialogs = dialogs;
        _thumbnails = thumbnails;
        _opener = opener;
        _sharedCache = sharedCache;
        _getOppositeTab = getOppositeTab;
        _onObjectSelected = onObjectSelected;
        _onAddBookmark = onAddBookmark;
        _onSwitchLocalDrive = onSwitchLocalDrive;
        _viewMode = initialViewMode;

        Id = $"Tab_{Guid.NewGuid():N}";
        CanClose = true;
        CanFloat = true;

        GridSource = new FlatTreeDataGridSource<ObjectRowViewModel>(DisplayedRows)
        {
            Columns =
            {
                new TextColumn<ObjectRowViewModel, string>(
                    "Name",
                    x => x.DisplayName,
                    width: new GridLength(3, GridUnitType.Star),
                    options: new TextColumnOptions<ObjectRowViewModel>
                    {
                        MinWidth = new GridLength(180, GridUnitType.Pixel),
                        CompareAscending = (a, b) => CompareRows(a, b, ascending: true),
                        CompareDescending = (a, b) => CompareRows(a, b, ascending: false)
                    }),
                new TextColumn<ObjectRowViewModel, string>(
                    "Size",
                    x => x.DisplaySize,
                    width: new GridLength(90),
                    options: new TextColumnOptions<ObjectRowViewModel>
                    {
                        CompareAscending = (a, b) => (a?.SizeBytes ?? -1).CompareTo(b?.SizeBytes ?? -1),
                        CompareDescending = (a, b) => (b?.SizeBytes ?? -1).CompareTo(a?.SizeBytes ?? -1)
                    }),
                new TextColumn<ObjectRowViewModel, string>("Type", x => x.TypeLabel, width: new GridLength(72)),
                new TextColumn<ObjectRowViewModel, string>("Last Modified", x => x.LastModifiedDisplay, width: new GridLength(145))
            }
        };

        if (!account.IsLocalFileSystem)
        {
            GridSource.Columns.Add(new TextColumn<ObjectRowViewModel, string>("Storage Class", x => x.StorageClass, width: new GridLength(105)));
            GridSource.Columns.Add(new TextColumn<ObjectRowViewModel, string>("ETag", x => x.ETag, width: new GridLength(140)));
        }

        if (GridSource.RowSelection is { } selection)
        {
            selection.SingleSelect = false;
            selection.SelectionChanged += OnGridSelectionChanged;
        }

        CurrentPrefix = S3PathHelper.NormalizePrefix(initialPrefix);
        UpdateTitleAndUri();
    }

    partial void OnFilterTextChanged(string value)
    {
        if (IsServerSearchActive && string.IsNullOrWhiteSpace(value))
        {
            IsServerSearchActive = false;
            _ = LoadPrefixAsync(CurrentPrefix, append: false, forceRefresh: false, recordHistory: false);
            return;
        }

        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();

        if (_allLoadedRows.Count < 5_000)
        {
            ApplyFilter();
            return;
        }

        _filterDebounceCts = new CancellationTokenSource();
        var token = _filterDebounceCts.Token;
        _ = Task.Delay(120, token).ContinueWith(t =>
        {
            if (!t.IsCanceled && !_isDisposed)
            {
                Dispatcher.UIThread.Post(ApplyFilter);
            }
        }, TaskScheduler.Default);
    }

    partial void OnCurrentPrefixChanged(string value)
    {
        UpdateTitleAndUri();
        OnPropertyChanged(nameof(CanNavigateUp));
    }

    partial void OnViewModeChanged(BrowserViewMode value)
    {
        OnPropertyChanged(nameof(IsDetailsView));
        OnPropertyChanged(nameof(IsMediumGridView));
        OnPropertyChanged(nameof(IsLargeGridView));
        OnPropertyChanged(nameof(IsGridView));
        OnPropertyChanged(nameof(IsGalleryView));
        OnPropertyChanged(nameof(IsVisualThumbnailMode));
        OnPropertyChanged(nameof(CurrentViewModeBadge));
        OnPropertyChanged(nameof(GridTileWidth));
        OnPropertyChanged(nameof(GridTileHeight));
        OnPropertyChanged(nameof(GridThumbHeight));

        if (value == BrowserViewMode.Details)
        {
            CancelAndReleaseAllThumbnails();
            VirtualizedGridRows.Clear();
            ClearGalleryPreview();
            ResetGridSelectionInternal();
        }
        else if (value is BrowserViewMode.MediumGrid or BrowserViewMode.LargeGrid)
        {
            ClearGalleryPreview();
            // Carry over active Details selection into Thumbnails Grid seamlessly
            if (_selectedGridRows.Count == 0)
            {
                if (GridSource.RowSelection is { SelectedItems.Count: > 0 } sel)
                {
                    foreach (var item in sel.SelectedItems.Where(r => r is not null).Cast<ObjectRowViewModel>())
                    {
                        _selectedGridRows.Add(item);
                        item.IsSelected = true;
                    }
                }
                else if (SelectedRow is not null)
                {
                    _selectedGridRows.Add(SelectedRow);
                    SelectedRow.IsSelected = true;
                }

                _selectionAnchorRow = SelectedRow ?? _selectedGridRows.FirstOrDefault();
            }

            RebuildVirtualizedGridRows();
            SyncGridSelectionSummary();
        }
        else if (value == BrowserViewMode.Gallery)
        {
            VirtualizedGridRows.Clear();
            ResetGridSelectionInternal();
            var target = SelectedRow ?? DisplayedRows.FirstOrDefault(r => !r.IsPrefix) ?? DisplayedRows.FirstOrDefault();
            if (target is not null)
            {
                target.IsSelected = true;
                SelectedRow = target;
                _ = LoadGalleryPreviewAsync(target);
            }
        }
    }

    partial void OnSelectedRowChanged(ObjectRowViewModel? oldValue, ObjectRowViewModel? newValue)
    {
        // In Thumbnails Grid mode, IsSelected is managed across multiple rows by _selectedGridRows
        if (!IsGridView)
        {
            if (oldValue is not null)
            {
                oldValue.IsSelected = false;
            }

            if (newValue is not null)
            {
                newValue.IsSelected = true;
            }
        }

        if (!IsDetailsView && !IsGridView)
        {
            SelectedCount = newValue is not null ? 1 : 0;
            HasSelection = newValue is not null;
            HasFileSelection = newValue is { IsPrefix: false };
            _onObjectSelected(Account, newValue?.Item, IsRequesterPays);
        }

        OnPropertyChanged(nameof(CanOpenSelectedExternal));
        QuickLookSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedExternalCommand.NotifyCanExecuteChanged();

        if (IsGalleryView)
        {
            _ = LoadGalleryPreviewAsync(newValue);
        }
    }

    partial void OnIsThumbnailsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseThumbnailsMenuHeader));
        if (value)
        {
            CancelPendingThumbnailDownloads();
        }
        else if (IsGridView)
        {
            RebuildVirtualizedGridRows();
        }
    }

    partial void OnIsCompactToolbarChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWideToolbar));
        OnPropertyChanged(nameof(ShowWideS3Search));
        OnPropertyChanged(nameof(UpButtonContent));
    }

    partial void OnIsNarrowToolbarChanged(bool value)
    {
        OnPropertyChanged(nameof(CompactUploadContent));
        OnPropertyChanged(nameof(CurrentViewModeBadge));
    }

    public void UpdateToolbarViewportWidth(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        // Hysteresis deadband prevents toolbar flicker when dragging the Dual-Pane splitter
        var compact = IsCompactToolbar ? viewportWidth < 1050 : viewportWidth < 1000;
        var narrow = IsNarrowToolbar ? viewportWidth < 600 : viewportWidth < 560;
        IsCompactToolbar = compact;
        IsNarrowToolbar = narrow;
    }

    public async Task InitializeAsync() => await LoadPrefixAsync(CurrentPrefix, append: false, forceRefresh: false, recordHistory: false);

    public async Task NavigateToPrefixAsync(string prefix, bool forceRefresh = false) =>
        await LoadPrefixAsync(S3PathHelper.NormalizePrefix(prefix), append: false, forceRefresh: forceRefresh, recordHistory: true);

    public void NotifyFocused() => TabFocused?.Invoke(this);

    public void UpdateGridViewportWidth(double viewportWidth)
    {
        if (viewportWidth <= 0) return;
        var tileOuter = GridTileWidth + 10;
        var cols = Math.Max(1, (int)Math.Floor((viewportWidth - 16) / tileOuter));
        if (cols != _gridColumns)
        {
            _gridColumns = cols;
            if (IsGridView)
            {
                RebuildVirtualizedGridRows();
            }
        }
    }

    public bool IsAffectedByKey(Guid accountId, string bucketName, string? key)
    {
        if (Account.Id != accountId ||
            !BucketName.Equals(bucketName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsLocalTab && OperatingSystem.IsWindows())
        {
            var normPrefix = S3PathHelper.NormalizePrefix(CurrentPrefix);
            if (string.IsNullOrEmpty(normPrefix))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            var normKey = key.Replace('\\', '/').TrimStart('/');
            return normKey.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase);
        }

        return S3PathHelper.IsKeyUnderPrefix(CurrentPrefix, key);
    }

    public void ScheduleAutoRefresh(int delayMs = 350)
    {
        if (_isDisposed) return;
        _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);

        _autoRefreshDebounceCts?.Cancel();
        _autoRefreshDebounceCts?.Dispose();
        _autoRefreshDebounceCts = new CancellationTokenSource();
        var token = _autoRefreshDebounceCts.Token;

        _ = Task.Delay(delayMs, token).ContinueWith(t =>
        {
            if (!t.IsCanceled && !_isDisposed)
            {
                Dispatcher.UIThread.Post(() => _ = RefreshAsync());
            }
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    public void SetDetailsView() => ViewMode = BrowserViewMode.Details;

    [RelayCommand]
    public void SetMediumGridView() => ViewMode = BrowserViewMode.MediumGrid;

    [RelayCommand]
    public void SetLargeGridView() => ViewMode = BrowserViewMode.LargeGrid;

    [RelayCommand]
    public void SetGalleryView() => ViewMode = BrowserViewMode.Gallery;

    [RelayCommand]
    public void ToggleThumbnailsPaused() => IsThumbnailsPaused = !IsThumbnailsPaused;

    [RelayCommand]
    public void CancelLoad()
    {
        _loadCts?.Cancel();
        IsLoading = false;
        StatusSummary = $"Loading cancelled ({_allLoadedRows.Count:N0} items loaded).";
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    public async Task GoBackAsync()
    {
        if (_backStack.Count == 0) return;
        _forwardStack.Push(CurrentPrefix);
        var prev = _backStack.Pop();
        NotifyHistoryChanged();
        await LoadPrefixAsync(prev, append: false, forceRefresh: false, recordHistory: false);
    }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    public async Task GoForwardAsync()
    {
        if (_forwardStack.Count == 0) return;
        _backStack.Push(CurrentPrefix);
        var next = _forwardStack.Pop();
        NotifyHistoryChanged();
        await LoadPrefixAsync(next, append: false, forceRefresh: false, recordHistory: false);
    }

    [RelayCommand]
    public void GalleryPrevious()
    {
        if (DisplayedRows.Count == 0) return;
        var idx = SelectedRow is not null ? DisplayedRows.IndexOf(SelectedRow) : 0;
        if (idx > 0)
        {
            SelectedRow = DisplayedRows[idx - 1];
        }
    }

    [RelayCommand]
    public void GalleryNext()
    {
        if (DisplayedRows.Count == 0) return;
        var idx = SelectedRow is not null ? DisplayedRows.IndexOf(SelectedRow) : -1;
        if (idx < DisplayedRows.Count - 1)
        {
            SelectedRow = DisplayedRows[idx + 1];
        }
    }

    /// <summary>
    /// Server-side S3 Prefix Search (searches directly across 100k+ objects on S3 without loading all pages first).
    /// </summary>
    [RelayCommand]
    public async Task SearchServerPrefixAsync()
    {
        if (IsLocalTab)
        {
            ApplyFilter();
            return;
        }

        var query = FilterText.Trim();
        if (string.IsNullOrEmpty(query))
        {
            IsServerSearchActive = false;
            await LoadPrefixAsync(CurrentPrefix, append: false, forceRefresh: false, recordHistory: false);
            return;
        }

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            StatusSummary = $"Account '{Account.DisplayName}' is disconnected.";
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        IsLoading = true;
        IsServerSearchActive = true;
        CancelAndReleaseAllThumbnails();
        ResetGridSelectionInternal();
        _allLoadedRows.Clear();
        DisplayedRows.Clear();
        VirtualizedGridRows.Clear();

        var searchPrefix = CurrentPrefix + query.Replace('\\', '/').TrimStart('/');
        StatusSummary = $"Server-side S3 prefix search: '{searchPrefix}*'...";

        try
        {
            var page = await session.ListObjectsAsync(
                BucketName,
                searchPrefix,
                continuationToken: null,
                maxKeys: 1000,
                requesterPays: IsRequesterPays,
                ct: ct);

            if (ct.IsCancellationRequested) return;

            foreach (var item in page.Items)
            {
                _allLoadedRows.Add(new ObjectRowViewModel(item));
            }

            _nextContinuationToken = page.NextContinuationToken;
            HasMorePages = page.IsTruncated;
            DisplayedRows.ReplaceRange(_allLoadedRows);
            if (IsGridView) RebuildVirtualizedGridRows();

            StatusSummary = $"S3 Prefix Search '{searchPrefix}*': {_allLoadedRows.Count:N0} match(es)" +
                            (HasMorePages ? " (more on S3)" : " (clear filter to return)");
        }
        catch (OperationCanceledException)
        {
            // Cancelled
        }
        catch (Exception ex)
        {
            StatusSummary = $"Server prefix search failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void RequestThumbnail(ObjectRowViewModel row)
    {
        if (_isDisposed || IsThumbnailsPaused || row.IsPrefix || row.Thumbnail is not null || row.IsThumbnailLoading)
        {
            return;
        }

        if (!_thumbnails.IsEligibleForThumbnail(row.Item, IsRequesterPays))
        {
            return;
        }

        // Fast synchronous L1 encoded-bytes decode (~0.8ms, caller-owned Bitmap)
        if (_thumbnails.TryCreateBitmapFromMemory(Account, row.Item, CanonicalThumbnailWidth) is { } cached)
        {
            row.SetThumbnailOwned(cached);
            return;
        }

        CancelThumbnailDownload(row);

        var linked = _loadCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token)
            : new CancellationTokenSource();
        _rowThumbCts[row] = linked;
        row.IsThumbnailLoading = true;

        _ = LoadThumbnailIntoRowAsync(row, linked);
    }

    public void ReleaseThumbnail(ObjectRowViewModel row)
    {
        CancelThumbnailDownload(row);
        row.ReleaseThumbnail();
    }

    private void CancelThumbnailDownload(ObjectRowViewModel row)
    {
        if (_rowThumbCts.Remove(row, out var cts))
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
            row.IsThumbnailLoading = false;
        }
    }

    private void CancelPendingThumbnailDownloads()
    {
        foreach (var (row, cts) in _rowThumbCts.ToList())
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
            row.IsThumbnailLoading = false;
        }

        _rowThumbCts.Clear();
    }

    private void CancelAndReleaseAllThumbnails()
    {
        CancelPendingThumbnailDownloads();
        foreach (var row in _allLoadedRows)
        {
            row.ReleaseThumbnail();
        }
    }

    private async Task LoadThumbnailIntoRowAsync(ObjectRowViewModel row, CancellationTokenSource cts)
    {
        try
        {
            var bmp = await _thumbnails.GetOrLoadThumbnailAsync(
                Account,
                row.Item,
                CanonicalThumbnailWidth,
                IsRequesterPays,
                cts.Token);

            if (cts.IsCancellationRequested || _isDisposed)
            {
                bmp?.Dispose();
                return;
            }

            if (bmp is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!cts.IsCancellationRequested && !_isDisposed && IsVisualThumbnailMode)
                    {
                        row.SetThumbnailOwned(bmp);
                    }
                    else
                    {
                        bmp.Dispose();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Container recycled or folder navigated away
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                row.IsThumbnailLoading = false;
                if (_rowThumbCts.TryGetValue(row, out var current) && ReferenceEquals(current, cts))
                {
                    _rowThumbCts.Remove(row);
                }

                cts.Dispose();
            });
        }
    }

    private async Task LoadGalleryPreviewAsync(ObjectRowViewModel? row)
    {
        _galleryCts?.Cancel();
        _galleryCts?.Dispose();
        _galleryCts = null;
        ClearGalleryPreview();

        if (row is null)
        {
            GalleryStatusText = "Select an item in the filmstrip below to preview safely in RAM.";
            return;
        }

        if (row.IsPrefix)
        {
            GalleryShowText = true;
            GalleryPreviewText = $"Folder: {row.Name}\nDouble-click to open folder.";
            GalleryStatusText = $"📁 Folder: {row.Item.Key}";
            return;
        }

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            GalleryStatusText = $"Account '{Account.DisplayName}' is disconnected.";
            return;
        }

        var assessment = row.SecurityInfo;
        if (FileSecurityGuard.IsGlacierArchivedStorageClass(row.StorageClass, skipGlacierIr: false))
        {
            GalleryShowText = true;
            GalleryPreviewText = $"Object is archived in '{row.StorageClass}'. Restore from Glacier before previewing.";
            GalleryStatusText = $"❄ {row.Name} ({row.StorageClass})";
            return;
        }

        var isRaster = assessment.IsRasterImage && row.SizeBytes <= GalleryMaxImageBytes;
        var maxBytes = isRaster ? GalleryMaxImageBytes : GalleryMaxTextBytes;

        // Instant reuse from SharedObjectCache (0 GET requests if Thumbnail/Preview/Lightbox already fetched!)
        if (_sharedCache.TryGetPayloadSlice(row.Item.Address, row.Item.ETag, maxBytes, out var cachedSlice) && cachedSlice is not null)
        {
            RenderGallerySlice(row, cachedSlice, isRaster);
            return;
        }

        _galleryCts = new CancellationTokenSource();
        var ct = _galleryCts.Token;
        GalleryIsLoading = true;
        GalleryStatusText = $"Loading safe RAM preview for {row.Name}...";

        try
        {
            var slice = await session.ReadObjectSliceAsync(row.Item.Address, maxBytes, IsRequesterPays, ct);
            if (ct.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            _sharedCache.SetPayloadSlice(slice, row.Item.ETag);
            RenderGallerySlice(row, slice, isRaster);
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            GalleryShowText = true;
            GalleryPreviewText = $"Preview failed: {ex.Message}";
            GalleryStatusText = $"Error previewing {row.Name}";
        }
        finally
        {
            GalleryIsLoading = false;
        }
    }

    private void RenderGallerySlice(ObjectRowViewModel row, ObjectPreviewSlice slice, bool isRaster)
    {
        var assessment = row.SecurityInfo;
        if (isRaster && !slice.IsTruncated)
        {
            var hdr = ImageHeaderInspector.Inspect(slice.Bytes);
            if (hdr.IsSafeDimensions)
            {
                try
                {
                    using var ms = new MemoryStream(slice.Bytes, writable: false);
                    GalleryPreviewBitmap = new Bitmap(ms);
                    GalleryShowImage = true;
                    GalleryStatusText = $"🛡 {row.Name}  •  {hdr.Format} {GalleryPreviewBitmap.PixelSize.Width}×{GalleryPreviewBitmap.PixelSize.Height}  •  {row.DisplaySize}";
                    return;
                }
                catch
                {
                    // Corrupted raster payload -> fall through cleanly to Read-Only Hex Preview
                }
            }
            else
            {
                GalleryShowText = true;
                GalleryPreviewText = hdr.RejectionReason ?? "Rejected unsafe image header.";
                GalleryStatusText = $"⛔ {row.Name} — Blocked unsafe image";
                return;
            }
        }

        GalleryShowText = true;
        if (assessment.IsReadableText || S3PathHelper.IsTextContentType(slice.ContentType, row.Item.Key))
        {
            GalleryPreviewText = Encoding.UTF8.GetString(slice.Bytes);
            var note = assessment.Tier is FileRiskTier.ActiveContentRestricted or FileRiskTier.ExecutableBlocked
                ? "Read-Only Source (scripts/execution disabled)"
                : "Read-Only Text";
            GalleryStatusText = $"🛡 {row.Name}  •  {note}  •  {row.DisplaySize}";
        }
        else
        {
            GalleryPreviewText = S3PathHelper.FormatHexDump(slice.Bytes, maxBytes: 8192);
            GalleryStatusText = $"🛡 {row.Name}  •  Hex Preview ({slice.ContentType})  •  {row.DisplaySize}";
        }
    }

    private void ClearGalleryPreview()
    {
        GalleryShowImage = false;
        GalleryShowText = false;
        // Detach bound Bitmap BEFORE disposing native Skia image!
        var old = GalleryPreviewBitmap;
        GalleryPreviewBitmap = null;
        if (old is not null)
        {
            try { old.Dispose(); } catch { /* ignore */ }
        }

        GalleryPreviewText = string.Empty;
    }

    public IReadOnlyList<ObjectRowViewModel> GetSelectedRows()
    {
        if (IsDetailsView && GridSource.RowSelection is { SelectedItems.Count: > 0 } selection)
        {
            return selection.SelectedItems.Where(r => r is not null).Cast<ObjectRowViewModel>().ToList();
        }

        if (IsGridView && _selectedGridRows.Count > 0)
        {
            var ordered = new List<ObjectRowViewModel>(_selectedGridRows.Count);
            foreach (var row in DisplayedRows)
            {
                if (_selectedGridRows.Contains(row))
                {
                    ordered.Add(row);
                }
            }

            if (ordered.Count > 0)
            {
                return ordered;
            }
        }

        return SelectedRow is not null ? [SelectedRow] : [];
    }

    /// <summary>
    /// Handles single-click, Ctrl+Click toggle, Shift+Click range, and checkmark multi-select in Thumbnails Grid.
    /// Returns true when clicking an already-selected card in a multi-selection was preserved for potential Drag &amp; Drop.
    /// </summary>
    public bool SelectGridCard(
        ObjectRowViewModel row,
        bool toggleModifier,
        bool rangeModifier,
        bool preserveIfAlreadySelected = false)
    {
        if (rangeModifier)
        {
            var anchor = _selectionAnchorRow ?? SelectedRow ?? row;
            var anchorIdx = DisplayedRows.IndexOf(anchor);
            var targetIdx = DisplayedRows.IndexOf(row);

            if (!toggleModifier)
            {
                foreach (var existing in _selectedGridRows)
                {
                    existing.IsSelected = false;
                }

                _selectedGridRows.Clear();
            }

            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                var start = Math.Min(anchorIdx, targetIdx);
                var end = Math.Max(anchorIdx, targetIdx);
                for (var i = start; i <= end; i++)
                {
                    var item = DisplayedRows[i];
                    item.IsSelected = true;
                    _selectedGridRows.Add(item);
                }
            }
            else
            {
                row.IsSelected = true;
                _selectedGridRows.Add(row);
            }

            _selectionAnchorRow ??= anchor;
            SelectedRow = row;
            SyncGridSelectionSummary();
            return false;
        }

        if (toggleModifier)
        {
            if (_selectedGridRows.Remove(row))
            {
                row.IsSelected = false;
                if (ReferenceEquals(SelectedRow, row))
                {
                    SelectedRow = _selectedGridRows.FirstOrDefault();
                }
            }
            else
            {
                _selectedGridRows.Add(row);
                row.IsSelected = true;
                _selectionAnchorRow = row;
                SelectedRow = row;
            }

            SyncGridSelectionSummary();
            return false;
        }

        if (preserveIfAlreadySelected && _selectedGridRows.Contains(row) && _selectedGridRows.Count > 1)
        {
            // Keep full multi-selection intact so user can drag all selected thumbnails or open context menu
            return true;
        }

        foreach (var existing in _selectedGridRows)
        {
            existing.IsSelected = false;
        }

        _selectedGridRows.Clear();
        _selectedGridRows.Add(row);
        row.IsSelected = true;
        _selectionAnchorRow = row;
        SelectedRow = row;
        SyncGridSelectionSummary();
        return false;
    }

    public void SelectAllDisplayed()
    {
        if (DisplayedRows.Count == 0)
        {
            return;
        }

        if (IsDetailsView)
        {
            if (GridSource.RowSelection is { } selection)
            {
                selection.BeginBatchUpdate();
                try
                {
                    for (var i = 0; i < DisplayedRows.Count; i++)
                    {
                        selection.Select(new IndexPath(i));
                    }
                }
                finally
                {
                    selection.EndBatchUpdate();
                }
            }

            return;
        }

        if (IsGridView)
        {
            _selectedGridRows.Clear();
            foreach (var row in DisplayedRows)
            {
                row.IsSelected = true;
                _selectedGridRows.Add(row);
            }

            _selectionAnchorRow = DisplayedRows[0];
            SelectedRow = DisplayedRows[0];
            SyncGridSelectionSummary();
        }
    }

    public void ClearSelection()
    {
        if (IsDetailsView)
        {
            GridSource.RowSelection?.Clear();
            SelectedRow = null;
            SelectedCount = 0;
            HasSelection = false;
            HasFileSelection = false;
            UpdateListingStatusSummary();
            return;
        }

        ResetGridSelectionInternal();
        SelectedRow = null;
        SelectedCount = 0;
        HasSelection = false;
        HasFileSelection = false;
        _onObjectSelected(Account, null, IsRequesterPays);
        OnPropertyChanged(nameof(CanOpenSelectedExternal));
        QuickLookSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedExternalCommand.NotifyCanExecuteChanged();
        UpdateListingStatusSummary();
    }

    private void ResetGridSelectionInternal()
    {
        foreach (var row in _selectedGridRows)
        {
            row.IsSelected = false;
        }

        _selectedGridRows.Clear();
        _selectionAnchorRow = null;
    }

    private void SyncGridSelectionSummary()
    {
        SelectedCount = _selectedGridRows.Count;
        HasSelection = _selectedGridRows.Count > 0;
        HasFileSelection = _selectedGridRows.Any(r => !r.IsPrefix);

        var primary = SelectedRow is not null && _selectedGridRows.Contains(SelectedRow)
            ? SelectedRow
            : _selectedGridRows.FirstOrDefault();

        _onObjectSelected(Account, primary?.Item, IsRequesterPays);
        OnPropertyChanged(nameof(CanOpenSelectedExternal));
        QuickLookSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedExternalCommand.NotifyCanExecuteChanged();

        if (_selectedGridRows.Count > 1)
        {
            var selectedBytes = _selectedGridRows.Where(r => !r.IsPrefix).Sum(r => r.SizeBytes);
            StatusSummary = $"{_selectedGridRows.Count:N0} items selected ({S3PathHelper.FormatByteSize(selectedBytes)})  •  Drag to Copy/Shift+Move, Del to Delete, Esc to clear";
        }
        else if (!IsLoading)
        {
            UpdateListingStatusSummary();
        }
    }

    public async Task ActivateRowAsync(ObjectRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.IsPrefix)
        {
            await LoadPrefixAsync(row.Item.Key, append: false, forceRefresh: false, recordHistory: true);
        }
        else
        {
            _onObjectSelected(Account, row.Item, IsRequesterPays);
            StatusSummary = await _opener.OpenObjectAsync(
                Account,
                row.Item,
                _allLoadedRows.Select(r => r.Item).ToList(),
                IsRequesterPays,
                forceExternal: false,
                onRequestDownload: EnqueueSingleItemDownload);
        }
    }

    [RelayCommand(CanExecute = nameof(HasFileSelection))]
    public async Task QuickLookSelectedAsync()
    {
        var target = SelectedRow is { IsPrefix: false }
            ? SelectedRow
            : GetSelectedRows().FirstOrDefault(r => !r.IsPrefix);

        if (target is null)
        {
            return;
        }

        await _dialogs.ShowInAppLightboxAsync(
            Account,
            target.Item,
            _allLoadedRows.Select(r => r.Item).ToList(),
            IsRequesterPays,
            EnqueueSingleItemDownload);
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelectedExternal))]
    public async Task OpenSelectedExternalAsync()
    {
        var target = SelectedRow is { IsPrefix: false }
            ? SelectedRow
            : GetSelectedRows().FirstOrDefault(r => !r.IsPrefix);

        if (target is null)
        {
            return;
        }

        StatusSummary = await _opener.OpenObjectAsync(
            Account,
            target.Item,
            _allLoadedRows.Select(r => r.Item).ToList(),
            IsRequesterPays,
            forceExternal: true,
            onRequestDownload: EnqueueSingleItemDownload);
    }

    private void EnqueueSingleItemDownload(S3ObjectItem item) => _ = DownloadSingleObjectAsync(item);

    private async Task DownloadSingleObjectAsync(S3ObjectItem item)
    {
        var targetPath = await _dialogs.PickDownloadFilePathAsync(item.Name);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        _transferQueue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.Download,
            SourceAccountId = Account.Id,
            SourceAccountName = Account.Alias,
            SourceBucket = BucketName,
            SourceKey = item.Key,
            DestinationLocalPath = targetPath,
            TotalBytes = Math.Max(0, item.SizeBytes)
        });
        StatusSummary = $"Queued download for '{item.Name}' -> {targetPath}";
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsServerSearchActive = false;
        _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
        await LoadPrefixAsync(CurrentPrefix, append: false, forceRefresh: true, recordHistory: false);
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (HasMorePages && !IsLoading)
        {
            await LoadPrefixAsync(CurrentPrefix, append: true, forceRefresh: true, recordHistory: false);
        }
    }

    /// <summary>
    /// O(N) batched multi-page loader (refreshes UI every 3,000 items instead of O(N^2) reset per page)
    /// and supports immediate cancellation via CancelLoadCommand.
    /// </summary>
    [RelayCommand]
    public async Task LoadAllRemainingPagesAsync()
    {
        if (!HasMorePages || IsLoading)
        {
            return;
        }

        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        IsLoading = true;
        var pagesFetched = 0;

        try
        {
            while (HasMorePages && !ct.IsCancellationRequested)
            {
                var page = await session.ListObjectsAsync(
                    BucketName,
                    CurrentPrefix,
                    _nextContinuationToken,
                    maxKeys: 1000,
                    requesterPays: IsRequesterPays,
                    ct: ct);

                if (ct.IsCancellationRequested) break;

                foreach (var item in page.Items)
                {
                    _allLoadedRows.Add(new ObjectRowViewModel(item));
                }

                _nextContinuationToken = page.NextContinuationToken;
                HasMorePages = page.IsTruncated;
                pagesFetched++;

                StatusSummary = $"Loading pages... {_allLoadedRows.Count:N0} items loaded" +
                                (HasMorePages ? " (click ⏹ Stop to pause)" : string.Empty);

                if (pagesFetched % 3 == 0)
                {
                    ApplyFilter();
                }
            }

            ApplyFilter();
            UpdateListingStatusSummary();
            _sharedCache.SetDirectoryListing(
                Account.Id,
                BucketName,
                CurrentPrefix,
                _allLoadedRows.Select(r => r.Item).ToList(),
                _nextContinuationToken,
                HasMorePages);
        }
        catch (OperationCanceledException)
        {
            ApplyFilter();
            StatusSummary = $"Stopped loading at {_allLoadedRows.Count:N0} items.";
        }
        catch (Exception ex)
        {
            StatusSummary = $"Error loading remaining pages: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task NavigateUpAsync()
    {
        if (!CanNavigateUp) return;
        var parent = S3PathHelper.GetParentPrefix(CurrentPrefix);
        await LoadPrefixAsync(parent, append: false, forceRefresh: false, recordHistory: true);
    }

    [RelayCommand]
    public async Task NavigateToUriAsync()
    {
        var text = UriBarText.Trim();

        if (IsLocalTab)
        {
            if (LocalFileSystemPathHelper.TryParseLocalPath(text, out var parsedBucket, out var parsedKey, out _))
            {
                var targetPrefix = S3PathHelper.NormalizePrefix(parsedKey);
                if (!parsedBucket.Equals(BucketName, StringComparison.OrdinalIgnoreCase))
                {
                    if (_onSwitchLocalDrive is not null)
                    {
                        await _onSwitchLocalDrive(this, parsedBucket, targetPrefix);
                        return;
                    }

                    StatusSummary = $"Open drive '{parsedBucket}' from This PC in the left panel to browse '{text}'.";
                    return;
                }

                await LoadPrefixAsync(targetPrefix, append: false, forceRefresh: false, recordHistory: true);
                return;
            }

            await LoadPrefixAsync(S3PathHelper.NormalizePrefix(text), append: false, forceRefresh: false, recordHistory: true);
            return;
        }

        var prefix = text;

        if (text.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
        {
            var withoutScheme = text["s3://".Length..];
            var parts = withoutScheme.Split('/', 3);
            prefix = parts.Length >= 3 ? parts[2] : string.Empty;
        }

        await LoadPrefixAsync(S3PathHelper.NormalizePrefix(prefix), append: false, forceRefresh: false, recordHistory: true);
    }

    [RelayCommand]
    public void RevealInOsExplorer()
    {
        if (!IsLocalTab)
        {
            return;
        }

        try
        {
            var targetPath = SelectedRow is not null
                ? LocalFileSystemPathHelper.ToLocalPath(BucketName, SelectedRow.Item.Key)
                : LocalFileSystemPathHelper.ToLocalPath(BucketName, CurrentPrefix);

            if (OperatingSystem.IsWindows())
            {
                if (SelectedRow is { IsPrefix: false } && File.Exists(targetPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetPath}\"") { UseShellExecute = true });
                }
                else
                {
                    var dir = Directory.Exists(targetPath) ? targetPath : LocalFileSystemPathHelper.ToLocalPath(BucketName, CurrentPrefix);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                var args = SelectedRow is { IsPrefix: false } && File.Exists(targetPath)
                    ? $"-R \"{targetPath}\""
                    : $"\"{targetPath}\"";
                Process.Start(new ProcessStartInfo("open", args) { UseShellExecute = false });
            }
            else
            {
                var dir = Directory.Exists(targetPath) ? targetPath : Path.GetDirectoryName(targetPath) ?? targetPath;
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{dir}\"") { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            StatusSummary = $"Could not open OS file manager: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task CreateFolderAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            await _dialogs.ShowMessageAsync("Disconnected", $"Account '{Account.DisplayName}' is not connected.");
            return;
        }

        var parentDisplay = LocalFileSystemPathHelper.FormatLocationUri(Account, BucketName, CurrentPrefix);
        var folderName = await _dialogs.ShowPromptAsync(
            "Create New Folder",
            $"Create folder inside {parentDisplay}",
            "Folder name");

        if (string.IsNullOrWhiteSpace(folderName)) return;

        try
        {
            var key = S3PathHelper.CombinePrefixAndName(CurrentPrefix, folderName, isFolder: true);
            await session.CreateFolderAsync(BucketName, key);
            _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Create Folder Failed", ex.Message);
        }
    }

    [RelayCommand]
    public async Task UploadFilesAsync()
    {
        if (IsLocalTab)
        {
            return;
        }

        var files = await _dialogs.PickFilesToUploadAsync();
        if (files.Count > 0)
        {
            EnqueueLocalPathsUpload(files);
        }
    }

    public void EnqueueLocalPathsUpload(IEnumerable<string> localPaths, string? targetPrefixOverride = null)
    {
        var snapshot = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (snapshot.Count == 0)
        {
            return;
        }

        var targetPrefix = targetPrefixOverride is not null
            ? S3PathHelper.NormalizePrefix(targetPrefixOverride)
            : CurrentPrefix;

        if (IsLocalTab)
        {
            EnqueueExternalLocalCopy(snapshot, targetPrefix);
            return;
        }

        var hasDirectory = snapshot.Any(Directory.Exists);
        if (!hasDirectory)
        {
            foreach (var path in snapshot)
            {
                if (File.Exists(path))
                {
                    EnqueueSingleFileUpload(path, Path.GetFileName(path), targetPrefix);
                }
            }

            return;
        }

        // Offload recursive folder enumeration to background thread with inaccessible/reparse protection
        StatusSummary = "Scanning dropped folder(s) for upload...";
        _ = Task.Run(() =>
        {
            var items = new List<(string LocalPath, string RelativeName, long Length)>();
            var skippedErrors = 0;
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var path in snapshot)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        items.Add((path, Path.GetFileName(path), info.Length));
                    }
                    else if (Directory.Exists(path))
                    {
                        var rootFolderName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        foreach (var file in Directory.EnumerateFiles(path, "*", enumOptions))
                        {
                            try
                            {
                                var info = new FileInfo(file);
                                var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
                                items.Add((file, $"{rootFolderName}/{relative}", info.Length));
                            }
                            catch
                            {
                                skippedErrors++;
                            }
                        }
                    }
                }
                catch
                {
                    skippedErrors++;
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_isDisposed) return;

                foreach (var (localPath, relativeName, length) in items)
                {
                    var key = S3PathHelper.CombinePrefixAndName(targetPrefix, relativeName, isFolder: false);
                    _transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.Upload,
                        SourceAccountName = "Local",
                        SourceLocalPath = localPath,
                        DestinationAccountId = Account.Id,
                        DestinationAccountName = Account.Alias,
                        DestinationBucket = BucketName,
                        DestinationKey = key,
                        TotalBytes = length,
                        ContentType = null
                    });
                }

                StatusSummary = skippedErrors > 0
                    ? $"Queued {items.Count:N0} file(s) for upload ({skippedErrors} inaccessible item(s) skipped)."
                    : $"Queued {items.Count:N0} file(s) for upload.";
            });
        });
    }

    [RelayCommand]
    public async Task DownloadSelectedAsync()
    {
        if (IsLocalTab)
        {
            StatusSummary = "Files in this pane are already on This PC. Drag or press F5/F6 to transfer to another pane.";
            return;
        }

        var selected = GetSelectedRows();
        if (selected.Count == 0) return;

        if (selected.Count == 1 && !selected[0].IsPrefix)
        {
            await DownloadSingleObjectAsync(selected[0].Item);
            return;
        }

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            await _dialogs.ShowMessageAsync("Disconnected", $"Account '{Account.DisplayName}' is not connected.");
            return;
        }

        var targetRoot = await _dialogs.PickFolderAsync(
            selected.Any(r => r.IsPrefix)
                ? "Select Destination Folder for Recursive Download"
                : $"Select Destination Folder for {selected.Count} Files");
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            return;
        }

        Directory.CreateDirectory(targetRoot);
        var queued = 0;
        var blocked = 0;
        IsLoading = true;
        StatusSummary = "Preparing download queue...";

        try
        {
            foreach (var row in selected)
            {
                if (!row.IsPrefix)
                {
                    try
                    {
                        var safePath = FileSecurityGuard.ResolveSafeLocalSubPath(targetRoot, row.Name);
                        _transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = TransferDirection.Download,
                            SourceAccountId = Account.Id,
                            SourceAccountName = Account.Alias,
                            SourceBucket = BucketName,
                            SourceKey = row.Item.Key,
                            DestinationLocalPath = safePath,
                            TotalBytes = Math.Max(0, row.SizeBytes)
                        });
                        queued++;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        blocked++;
                    }
                }
                else
                {
                    StatusSummary = $"Scanning folder '{row.Name}' for recursive download...";
                    var folderName = row.Name.TrimEnd('/');
                    var children = await session.ListAllObjectsRecursiveAsync(BucketName, row.Item.Key, IsRequesterPays);
                    foreach (var child in children)
                    {
                        var relPath = string.IsNullOrEmpty(folderName)
                            ? child.Name.TrimStart('/')
                            : $"{folderName}/{child.Name.TrimStart('/')}";
                        try
                        {
                            var safePath = FileSecurityGuard.ResolveSafeLocalSubPath(targetRoot, relPath);
                            _transferQueue.Enqueue(new TransferJobRequest
                            {
                                Direction = TransferDirection.Download,
                                SourceAccountId = Account.Id,
                                SourceAccountName = Account.Alias,
                                SourceBucket = BucketName,
                                SourceKey = child.Key,
                                DestinationLocalPath = safePath,
                                TotalBytes = Math.Max(0, child.SizeBytes)
                            });
                            queued++;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            blocked++;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Download Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        StatusSummary = blocked > 0
            ? $"Queued {queued} download(s) to {targetRoot} (blocked {blocked} unsafe path traversal key(s))."
            : queued > 0
                ? $"Queued {queued} download(s) to {targetRoot}"
                : "Selected folder(s) contained no downloadable files.";

        if (blocked > 0)
        {
            await _dialogs.ShowMessageAsync(
                "Unsafe Object Keys Blocked",
                $"Skipped {blocked} object(s) whose S3 keys contained path traversal or illegal filesystem segments.");
        }
    }

    [RelayCommand]
    public Task CopySelectedToOppositePaneAsync() => TransferSelectedToOppositePaneAsync(move: false);

    [RelayCommand]
    public Task MoveSelectedToOppositePaneAsync() => TransferSelectedToOppositePaneAsync(move: true);

    private async Task TransferSelectedToOppositePaneAsync(bool move)
    {
        var opposite = _getOppositeTab(this);
        if (opposite is null)
        {
            await _dialogs.ShowMessageAsync(
                "No Opposite Pane Open",
                "Enable Split-Pane (Dual View) and open a target bucket on the opposite side to copy or move objects directly across accounts or buckets.");
            return;
        }

        var selected = GetSelectedRows();
        if (selected.Count == 0)
        {
            await _dialogs.ShowMessageAsync("Select Objects", "Select one or more files or folders to transfer to the opposite pane.");
            return;
        }

        await TransferRowsToTargetAsync(selected, opposite, opposite.CurrentPrefix, move);
    }

    public bool CanAcceptDroppedRows(
        ObjectBrowserTabViewModel sourceTab,
        IReadOnlyList<ObjectRowViewModel> rows,
        string destinationPrefix)
    {
        if (rows.Count == 0)
        {
            return false;
        }

        var normalizedDestPrefix = S3PathHelper.NormalizePrefix(destinationPrefix);
        var pathComparison = IsLocalTab && OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var sameBucket = sourceTab.Account.Id == Account.Id &&
                         sourceTab.BucketName.Equals(BucketName, pathComparison);

        if (!sameBucket)
        {
            return true;
        }

        // Accept if at least one dragged item targets a different key and is not dropping a folder into itself/child
        foreach (var row in rows)
        {
            if (row.IsPrefix)
            {
                var srcFolderKey = S3PathHelper.NormalizePrefix(row.Item.Key);
                if (!string.IsNullOrEmpty(srcFolderKey) &&
                    normalizedDestPrefix.StartsWith(srcFolderKey, pathComparison))
                {
                    continue;
                }

                var destFolderKey = S3PathHelper.CombinePrefixAndName(normalizedDestPrefix, row.Name.TrimEnd('/'), isFolder: true);
                if (!srcFolderKey.Equals(destFolderKey, pathComparison))
                {
                    return true;
                }
            }
            else
            {
                var destKey = S3PathHelper.CombinePrefixAndName(normalizedDestPrefix, row.Name);
                if (!row.Item.Key.Equals(destKey, pathComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public async Task TransferRowsToTargetAsync(
        IReadOnlyList<ObjectRowViewModel> rowsToTransfer,
        ObjectBrowserTabViewModel destinationTab,
        string destinationPrefix,
        bool move)
    {
        if (rowsToTransfer.Count == 0)
        {
            return;
        }

        var sourceSession = _pool.GetSession(Account.Id);
        var destSession = _pool.GetSession(destinationTab.Account.Id);
        if (sourceSession is null || destSession is null)
        {
            await _dialogs.ShowMessageAsync("Disconnected", "Both source and destination accounts must be connected.");
            return;
        }

        var targetPrefix = S3PathHelper.NormalizePrefix(destinationPrefix);
        var sourceIsLocal = Account.IsLocalFileSystem;
        var destIsLocal = destinationTab.Account.IsLocalFileSystem;

        if (sourceIsLocal && !destIsLocal)
        {
            await TransferLocalRowsToCloudAsync(rowsToTransfer, destinationTab, targetPrefix, move, sourceSession, destSession);
            return;
        }

        if (!sourceIsLocal && destIsLocal)
        {
            await TransferCloudRowsToLocalAsync(rowsToTransfer, destinationTab, targetPrefix, move, sourceSession, destSession);
            return;
        }

        if (sourceIsLocal && destIsLocal)
        {
            await TransferLocalRowsToLocalAsync(rowsToTransfer, destinationTab, targetPrefix, move, sourceSession, destSession);
            return;
        }

        var sameAccount = Account.Id == destinationTab.Account.Id;
        var sameBucket = sameAccount && BucketName.Equals(destinationTab.BucketName, StringComparison.Ordinal);
        var direction = (sameAccount, move) switch
        {
            (true, false) => TransferDirection.SameAccountCopy,
            (true, true) => TransferDirection.SameAccountMove,
            (false, false) => TransferDirection.CrossAccountStreamCopy,
            (false, true) => TransferDirection.CrossAccountStreamMove
        };

        var queued = 0;
        var skippedSelf = 0;
        var emptyFoldersHandled = 0;
        IsLoading = true;
        StatusSummary = $"Preparing {(move ? "move" : "copy")} to s3://{destinationTab.Account.Alias}/{destinationTab.BucketName}/{targetPrefix}...";

        try
        {
            foreach (var row in rowsToTransfer)
            {
                if (!row.IsPrefix)
                {
                    var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, row.Name);
                    if (sameBucket && row.Item.Key.Equals(destKey, StringComparison.Ordinal))
                    {
                        skippedSelf++;
                        continue;
                    }

                    _transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = direction,
                        SourceAccountId = Account.Id,
                        SourceAccountName = Account.Alias,
                        SourceBucket = BucketName,
                        SourceKey = row.Item.Key,
                        DestinationAccountId = destinationTab.Account.Id,
                        DestinationAccountName = destinationTab.Account.Alias,
                        DestinationBucket = destinationTab.BucketName,
                        DestinationKey = destKey,
                        TotalBytes = Math.Max(0, row.SizeBytes),
                        DeleteSourceOnSuccess = move
                    });
                    queued++;
                }
                else
                {
                    var srcFolderKey = S3PathHelper.NormalizePrefix(row.Item.Key);
                    if (sameBucket &&
                        !string.IsNullOrEmpty(srcFolderKey) &&
                        targetPrefix.StartsWith(srcFolderKey, StringComparison.Ordinal))
                    {
                        skippedSelf++;
                        continue;
                    }

                    var folderName = row.Name.TrimEnd('/');
                    StatusSummary = $"Scanning folder '{folderName}' for recursive {(move ? "move" : "copy")}...";
                    var children = await sourceSession.ListAllObjectsRecursiveAsync(BucketName, row.Item.Key, IsRequesterPays);

                    if (children.Count == 0)
                    {
                        var destFolderKey = S3PathHelper.CombinePrefixAndName(targetPrefix, folderName, isFolder: true);
                        if (sameBucket && srcFolderKey.Equals(destFolderKey, StringComparison.Ordinal))
                        {
                            skippedSelf++;
                            continue;
                        }

                        await destSession.CreateFolderAsync(destinationTab.BucketName, destFolderKey);
                        if (move)
                        {
                            await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                        }

                        emptyFoldersHandled++;
                        continue;
                    }

                    var anyMovedInFolder = false;
                    foreach (var child in children)
                    {
                        var relPath = string.IsNullOrEmpty(folderName)
                            ? child.Name.TrimStart('/')
                            : $"{folderName}/{child.Name.TrimStart('/')}";
                        var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, relPath);

                        if (sameBucket && child.Key.Equals(destKey, StringComparison.Ordinal))
                        {
                            skippedSelf++;
                            continue;
                        }

                        _transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = direction,
                            SourceAccountId = Account.Id,
                            SourceAccountName = Account.Alias,
                            SourceBucket = BucketName,
                            SourceKey = child.Key,
                            DestinationAccountId = destinationTab.Account.Id,
                            DestinationAccountName = destinationTab.Account.Alias,
                            DestinationBucket = destinationTab.BucketName,
                            DestinationKey = destKey,
                            TotalBytes = Math.Max(0, child.SizeBytes),
                            DeleteSourceOnSuccess = move
                        });
                        queued++;
                        anyMovedInFolder = true;
                    }

                    // Remove any explicit 0-byte source folder marker when moving a non-empty folder to another location
                    if (move && anyMovedInFolder)
                    {
                        try
                        {
                            await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                        }
                        catch
                        {
                            // Virtual prefix had no marker object
                        }
                    }
                }
            }

            if (emptyFoldersHandled > 0)
            {
                _sharedCache.InvalidatePrefix(destinationTab.Account.Id, destinationTab.BucketName, targetPrefix);
                destinationTab.ScheduleAutoRefresh();
                if (move)
                {
                    _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
                    ScheduleAutoRefresh();
                }
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync($"{(move ? "Move" : "Copy")} Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        var verb = move ? "Move" : "Copy";
        var mode = sameAccount ? "Server-Side" : "Zero-Disk Cross-Account RAM Stream";
        var extra = skippedSelf > 0 ? $" ({skippedSelf} identical/self target skipped)" : string.Empty;
        var summary = $"Queued {queued} {mode} {verb}(s)" +
                      (emptyFoldersHandled > 0 ? $" + {emptyFoldersHandled} empty folder(s)" : string.Empty) +
                      $" -> s3://{destinationTab.Account.Alias}/{destinationTab.BucketName}/{targetPrefix}{extra}";
        StatusSummary = summary;
        if (!ReferenceEquals(destinationTab, this))
        {
            destinationTab.StatusSummary = summary;
        }
    }

    private async Task TransferLocalRowsToCloudAsync(
        IReadOnlyList<ObjectRowViewModel> rowsToTransfer,
        ObjectBrowserTabViewModel destinationTab,
        string targetPrefix,
        bool move,
        IS3AccountSession sourceSession,
        IS3AccountSession destSession)
    {
        var queued = 0;
        var emptyFoldersHandled = 0;
        IsLoading = true;
        StatusSummary = $"Preparing {(move ? "move" : "upload")} to s3://{destinationTab.Account.Alias}/{destinationTab.BucketName}/{targetPrefix}...";

        try
        {
            foreach (var row in rowsToTransfer)
            {
                if (!row.IsPrefix)
                {
                    var localPath = LocalFileSystemPathHelper.ToLocalPath(BucketName, row.Item.Key);
                    var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, row.Name);
                    _transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.Upload,
                        SourceAccountId = Account.Id,
                        SourceAccountName = Account.Alias,
                        SourceBucket = BucketName,
                        SourceKey = row.Item.Key,
                        SourceLocalPath = localPath,
                        DestinationAccountId = destinationTab.Account.Id,
                        DestinationAccountName = destinationTab.Account.Alias,
                        DestinationBucket = destinationTab.BucketName,
                        DestinationKey = destKey,
                        TotalBytes = Math.Max(0, row.SizeBytes),
                        DeleteSourceOnSuccess = move,
                        ContentType = null
                    });
                    queued++;
                }
                else
                {
                    var folderName = row.Name.TrimEnd('/');
                    StatusSummary = $"Scanning local folder '{folderName}' for {(move ? "move" : "upload")}...";
                    var children = await sourceSession.ListAllObjectsRecursiveAsync(BucketName, row.Item.Key);

                    if (children.Count == 0)
                    {
                        var destFolderKey = S3PathHelper.CombinePrefixAndName(targetPrefix, folderName, isFolder: true);
                        await destSession.CreateFolderAsync(destinationTab.BucketName, destFolderKey);
                        if (move)
                        {
                            await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                        }

                        emptyFoldersHandled++;
                        continue;
                    }

                    foreach (var child in children)
                    {
                        var localPath = LocalFileSystemPathHelper.ToLocalPath(BucketName, child.Key);
                        var relPath = string.IsNullOrEmpty(folderName)
                            ? child.Name.TrimStart('/')
                            : $"{folderName}/{child.Name.TrimStart('/')}";
                        var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, relPath);

                        _transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = TransferDirection.Upload,
                            SourceAccountId = Account.Id,
                            SourceAccountName = Account.Alias,
                            SourceBucket = BucketName,
                            SourceKey = child.Key,
                            SourceLocalPath = localPath,
                            DestinationAccountId = destinationTab.Account.Id,
                            DestinationAccountName = destinationTab.Account.Alias,
                            DestinationBucket = destinationTab.BucketName,
                            DestinationKey = destKey,
                            TotalBytes = Math.Max(0, child.SizeBytes),
                            DeleteSourceOnSuccess = move,
                            ContentType = null
                        });
                        queued++;
                    }
                }
            }

            if (emptyFoldersHandled > 0)
            {
                _sharedCache.InvalidatePrefix(destinationTab.Account.Id, destinationTab.BucketName, targetPrefix);
                destinationTab.ScheduleAutoRefresh();
                if (move)
                {
                    _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
                    ScheduleAutoRefresh();
                }
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync($"{(move ? "Move" : "Upload")} Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        var verb = move ? "Upload (Move)" : "Upload";
        var summary = $"Queued {queued} {verb}(s)" +
                      (emptyFoldersHandled > 0 ? $" + {emptyFoldersHandled} empty folder(s)" : string.Empty) +
                      $" -> s3://{destinationTab.Account.Alias}/{destinationTab.BucketName}/{targetPrefix}";
        StatusSummary = summary;
        destinationTab.StatusSummary = summary;
    }

    private async Task TransferCloudRowsToLocalAsync(
        IReadOnlyList<ObjectRowViewModel> rowsToTransfer,
        ObjectBrowserTabViewModel destinationTab,
        string targetPrefix,
        bool move,
        IS3AccountSession sourceSession,
        IS3AccountSession destSession)
    {
        var destRootDir = LocalFileSystemPathHelper.ToLocalPath(destinationTab.BucketName, targetPrefix);
        Directory.CreateDirectory(destRootDir);

        var queued = 0;
        var blocked = 0;
        var emptyFoldersHandled = 0;
        IsLoading = true;
        StatusSummary = $"Preparing {(move ? "move" : "download")} to {destRootDir}...";

        try
        {
            foreach (var row in rowsToTransfer)
            {
                if (!row.IsPrefix)
                {
                    try
                    {
                        var safeLocalPath = FileSecurityGuard.ResolveSafeLocalSubPath(destRootDir, row.Name);
                        var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, row.Name);
                        _transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = TransferDirection.Download,
                            SourceAccountId = Account.Id,
                            SourceAccountName = Account.Alias,
                            SourceBucket = BucketName,
                            SourceKey = row.Item.Key,
                            DestinationAccountId = destinationTab.Account.Id,
                            DestinationAccountName = destinationTab.Account.Alias,
                            DestinationBucket = destinationTab.BucketName,
                            DestinationKey = destKey,
                            DestinationLocalPath = safeLocalPath,
                            TotalBytes = Math.Max(0, row.SizeBytes),
                            DeleteSourceOnSuccess = move
                        });
                        queued++;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        blocked++;
                    }
                }
                else
                {
                    var folderName = row.Name.TrimEnd('/');
                    StatusSummary = $"Scanning S3 folder '{folderName}' for {(move ? "move" : "download")}...";
                    var children = await sourceSession.ListAllObjectsRecursiveAsync(BucketName, row.Item.Key, IsRequesterPays);

                    if (children.Count == 0)
                    {
                        try
                        {
                            var destFolderKey = S3PathHelper.CombinePrefixAndName(targetPrefix, folderName, isFolder: true);
                            _ = FileSecurityGuard.ResolveSafeLocalSubPath(destRootDir, folderName);
                            await destSession.CreateFolderAsync(destinationTab.BucketName, destFolderKey);
                            if (move)
                            {
                                await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                            }

                            emptyFoldersHandled++;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            blocked++;
                        }

                        continue;
                    }

                    var anyQueued = false;
                    foreach (var child in children)
                    {
                        var relPath = string.IsNullOrEmpty(folderName)
                            ? child.Name.TrimStart('/')
                            : $"{folderName}/{child.Name.TrimStart('/')}";
                        try
                        {
                            var safeLocalPath = FileSecurityGuard.ResolveSafeLocalSubPath(destRootDir, relPath);
                            var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, relPath);
                            _transferQueue.Enqueue(new TransferJobRequest
                            {
                                Direction = TransferDirection.Download,
                                SourceAccountId = Account.Id,
                                SourceAccountName = Account.Alias,
                                SourceBucket = BucketName,
                                SourceKey = child.Key,
                                DestinationAccountId = destinationTab.Account.Id,
                                DestinationAccountName = destinationTab.Account.Alias,
                                DestinationBucket = destinationTab.BucketName,
                                DestinationKey = destKey,
                                DestinationLocalPath = safeLocalPath,
                                TotalBytes = Math.Max(0, child.SizeBytes),
                                DeleteSourceOnSuccess = move
                            });
                            queued++;
                            anyQueued = true;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            blocked++;
                        }
                    }

                    if (move && anyQueued)
                    {
                        try
                        {
                            await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                        }
                        catch
                        {
                            // Virtual prefix had no marker object
                        }
                    }
                }
            }

            if (emptyFoldersHandled > 0)
            {
                _sharedCache.InvalidatePrefix(destinationTab.Account.Id, destinationTab.BucketName, targetPrefix);
                destinationTab.ScheduleAutoRefresh();
                if (move)
                {
                    _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
                    ScheduleAutoRefresh();
                }
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync($"{(move ? "Move" : "Download")} Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        var verb = move ? "Download (Move)" : "Download";
        var blockedSuffix = blocked > 0 ? $" (blocked {blocked} unsafe path key(s))" : string.Empty;
        var summary = $"Queued {queued} {verb}(s)" +
                      (emptyFoldersHandled > 0 ? $" + {emptyFoldersHandled} empty folder(s)" : string.Empty) +
                      $" -> {destRootDir}{blockedSuffix}";
        StatusSummary = summary;
        destinationTab.StatusSummary = summary;

        if (blocked > 0)
        {
            await _dialogs.ShowMessageAsync(
                "Unsafe Object Keys Blocked",
                $"Skipped {blocked} object(s) whose S3 keys contained path traversal or illegal filesystem segments.");
        }
    }

    private async Task TransferLocalRowsToLocalAsync(
        IReadOnlyList<ObjectRowViewModel> rowsToTransfer,
        ObjectBrowserTabViewModel destinationTab,
        string targetPrefix,
        bool move,
        IS3AccountSession sourceSession,
        IS3AccountSession destSession)
    {
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sameDrive = BucketName.Equals(destinationTab.BucketName, pathComparison);
        var direction = move ? TransferDirection.SameAccountMove : TransferDirection.SameAccountCopy;
        var destDisplayDir = LocalFileSystemPathHelper.ToDisplayPath(destinationTab.BucketName, targetPrefix);

        var queued = 0;
        var skippedSelf = 0;
        var instantMovedFolders = 0;
        var emptyFoldersHandled = 0;
        IsLoading = true;
        StatusSummary = $"Preparing local {(move ? "move" : "copy")} to {destDisplayDir}...";

        try
        {
            foreach (var row in rowsToTransfer)
            {
                if (!row.IsPrefix)
                {
                    var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, row.Name);
                    if (sameDrive && row.Item.Key.Equals(destKey, pathComparison))
                    {
                        skippedSelf++;
                        continue;
                    }

                    _transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = direction,
                        SourceAccountId = Account.Id,
                        SourceAccountName = Account.Alias,
                        SourceBucket = BucketName,
                        SourceKey = row.Item.Key,
                        SourceLocalPath = LocalFileSystemPathHelper.ToLocalPath(BucketName, row.Item.Key),
                        DestinationAccountId = destinationTab.Account.Id,
                        DestinationAccountName = destinationTab.Account.Alias,
                        DestinationBucket = destinationTab.BucketName,
                        DestinationKey = destKey,
                        DestinationLocalPath = LocalFileSystemPathHelper.ToLocalPath(destinationTab.BucketName, destKey),
                        TotalBytes = Math.Max(0, row.SizeBytes),
                        DeleteSourceOnSuccess = move
                    });
                    queued++;
                }
                else
                {
                    var srcFolderKey = S3PathHelper.NormalizePrefix(row.Item.Key);
                    if (sameDrive &&
                        !string.IsNullOrEmpty(srcFolderKey) &&
                        targetPrefix.StartsWith(srcFolderKey, pathComparison))
                    {
                        skippedSelf++;
                        continue;
                    }

                    var folderName = row.Name.TrimEnd('/');
                    var destFolderKey = S3PathHelper.CombinePrefixAndName(targetPrefix, folderName, isFolder: true);
                    if (sameDrive && srcFolderKey.Equals(destFolderKey, pathComparison))
                    {
                        skippedSelf++;
                        continue;
                    }

                    // Instant O(1) OS Directory.Move when moving a folder within the same drive!
                    if (move && sameDrive && sourceSession is LocalFileSystemSession localSess)
                    {
                        var destDirFull = LocalFileSystemPathHelper.ToLocalPath(destinationTab.BucketName, destFolderKey);
                        if (!Directory.Exists(destDirFull))
                        {
                            await localSess.MoveLocalAsync(BucketName, srcFolderKey, destinationTab.BucketName, destFolderKey, isFolder: true);
                            instantMovedFolders++;
                            continue;
                        }
                    }

                    StatusSummary = $"Scanning local folder '{folderName}' for {(move ? "move" : "copy")}...";
                    var children = await sourceSession.ListAllObjectsRecursiveAsync(BucketName, row.Item.Key);
                    if (children.Count == 0)
                    {
                        await destSession.CreateFolderAsync(destinationTab.BucketName, destFolderKey);
                        if (move)
                        {
                            await sourceSession.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                        }

                        emptyFoldersHandled++;
                        continue;
                    }

                    foreach (var child in children)
                    {
                        var relPath = string.IsNullOrEmpty(folderName)
                            ? child.Name.TrimStart('/')
                            : $"{folderName}/{child.Name.TrimStart('/')}";
                        var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, relPath);
                        if (sameDrive && child.Key.Equals(destKey, pathComparison))
                        {
                            skippedSelf++;
                            continue;
                        }

                        _transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = direction,
                            SourceAccountId = Account.Id,
                            SourceAccountName = Account.Alias,
                            SourceBucket = BucketName,
                            SourceKey = child.Key,
                            SourceLocalPath = LocalFileSystemPathHelper.ToLocalPath(BucketName, child.Key),
                            DestinationAccountId = destinationTab.Account.Id,
                            DestinationAccountName = destinationTab.Account.Alias,
                            DestinationBucket = destinationTab.BucketName,
                            DestinationKey = destKey,
                            DestinationLocalPath = LocalFileSystemPathHelper.ToLocalPath(destinationTab.BucketName, destKey),
                            TotalBytes = Math.Max(0, child.SizeBytes),
                            DeleteSourceOnSuccess = move
                        });
                        queued++;
                    }
                }
            }

            if (instantMovedFolders > 0 || emptyFoldersHandled > 0)
            {
                _sharedCache.InvalidatePrefix(destinationTab.Account.Id, destinationTab.BucketName, targetPrefix);
                destinationTab.ScheduleAutoRefresh();
                if (move)
                {
                    _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
                    ScheduleAutoRefresh();
                }
            }
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync($"Local {(move ? "Move" : "Copy")} Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        var parts = new List<string>();
        if (queued > 0) parts.Add($"queued {queued} file(s)");
        if (instantMovedFolders > 0) parts.Add($"moved {instantMovedFolders} folder(s)");
        if (emptyFoldersHandled > 0) parts.Add($"{emptyFoldersHandled} empty folder(s)");
        var extra = skippedSelf > 0 ? $" ({skippedSelf} identical/self skipped)" : string.Empty;
        var summary = $"Local {(move ? "Move" : "Copy")}: {(parts.Count > 0 ? string.Join(" + ", parts) : "nothing to transfer")} -> {destDisplayDir}{extra}";
        StatusSummary = summary;
        if (!ReferenceEquals(destinationTab, this))
        {
            destinationTab.StatusSummary = summary;
        }
    }

    private void EnqueueExternalLocalCopy(IReadOnlyList<string> sourceLocalPaths, string targetPrefix)
    {
        StatusSummary = "Scanning dropped local item(s) for copy...";
        _ = Task.Run(() =>
        {
            var items = new List<(string SrcPath, string RelativeName, long Length)>();
            var skippedErrors = 0;
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var path in sourceLocalPaths)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        items.Add((path, Path.GetFileName(path), info.Length));
                    }
                    else if (Directory.Exists(path))
                    {
                        var rootFolderName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        foreach (var file in Directory.EnumerateFiles(path, "*", enumOptions))
                        {
                            try
                            {
                                var info = new FileInfo(file);
                                var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
                                items.Add((file, $"{rootFolderName}/{relative}", info.Length));
                            }
                            catch
                            {
                                skippedErrors++;
                            }
                        }
                    }
                }
                catch
                {
                    skippedErrors++;
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_isDisposed) return;

                var destDir = LocalFileSystemPathHelper.ToDisplayPath(BucketName, targetPrefix);
                foreach (var (srcPath, relativeName, length) in items)
                {
                    var destKey = S3PathHelper.CombinePrefixAndName(targetPrefix, relativeName, isFolder: false);
                    var destLocalPath = LocalFileSystemPathHelper.ToLocalPath(BucketName, destKey);
                    LocalFileSystemPathHelper.TryParseLocalPath(srcPath, out var srcBucket, out var srcKey, out _);

                    _transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.SameAccountCopy,
                        SourceAccountId = Account.Id,
                        SourceAccountName = Account.Alias,
                        SourceBucket = string.IsNullOrEmpty(srcBucket) ? BucketName : srcBucket,
                        SourceKey = srcKey,
                        SourceLocalPath = srcPath,
                        DestinationAccountId = Account.Id,
                        DestinationAccountName = Account.Alias,
                        DestinationBucket = BucketName,
                        DestinationKey = destKey,
                        DestinationLocalPath = destLocalPath,
                        TotalBytes = length
                    });
                }

                StatusSummary = skippedErrors > 0
                    ? $"Queued {items.Count:N0} local copy item(s) -> {destDir} ({skippedErrors} skipped)."
                    : $"Queued {items.Count:N0} local copy item(s) -> {destDir}";
            });
        });
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync()
    {
        var selected = GetSelectedRows();
        if (selected.Count == 0) return;

        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        var selectedFolders = selected.Where(r => r.IsPrefix).ToList();
        var selectedFiles = selected.Where(r => !r.IsPrefix).ToList();
        var keysToDelete = new HashSet<string>(StringComparer.Ordinal);
        var fileObjectCount = 0;

        foreach (var file in selectedFiles)
        {
            if (keysToDelete.Add(file.Item.Key))
            {
                fileObjectCount++;
            }
        }

        if (selectedFolders.Count > 0)
        {
            IsLoading = true;
            StatusSummary = $"Scanning {selectedFolders.Count} folder(s) for recursive deletion...";
            try
            {
                foreach (var folder in selectedFolders)
                {
                    var children = await session.ListAllObjectsRecursiveAsync(BucketName, folder.Item.Key, IsRequesterPays);
                    foreach (var child in children)
                    {
                        if (keysToDelete.Add(child.Key))
                        {
                            fileObjectCount++;
                        }
                    }

                    // Include explicit folder marker key if present
                    keysToDelete.Add(folder.Item.Key);
                }
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync("Scan Failed", $"Could not enumerate folder contents before deletion: {ex.Message}");
                return;
            }
            finally
            {
                IsLoading = false;
            }
        }

        var locationDisplay = LocalFileSystemPathHelper.FormatLocationUri(Account, BucketName, CurrentPrefix);
        var confirmMsg = selectedFolders.Count > 0
            ? $"Permanently delete {selectedFolders.Count} folder(s) and {fileObjectCount:N0} {(IsLocalTab ? "file" : "object")}(s) recursively from {locationDisplay}?\n\nAll nested files inside the selected folder(s) will be deleted."
            : $"Permanently delete {keysToDelete.Count} selected {(IsLocalTab ? "file" : "object")}(s) from {locationDisplay}?";

        var confirmed = await _dialogs.ShowConfirmAsync(IsLocalTab ? "Delete Local Files" : "Delete Objects", confirmMsg);
        if (!confirmed) return;

        IsLoading = true;
        StatusSummary = $"Deleting {keysToDelete.Count:N0} key(s)...";
        try
        {
            var keyList = keysToDelete.ToList();
            var deleted = await session.DeleteObjectsAsync(BucketName, keyList);

            if (selectedFolders.Count > 0)
            {
                _sharedCache.InvalidateBucket(Account.Id, BucketName);
            }
            else
            {
                foreach (var k in keyList)
                {
                    _sharedCache.InvalidateObject(Account.Id, BucketName, k);
                }
            }

            StatusSummary = $"Deleted {deleted:N0} key(s).";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Delete Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task RenameSelectedAsync()
    {
        var selected = GetSelectedRows();
        if (selected.Count != 1)
        {
            await _dialogs.ShowMessageAsync("Rename", "Select a single file or folder to rename (F2).");
            return;
        }

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            await _dialogs.ShowMessageAsync("Disconnected", $"Account '{Account.DisplayName}' is not connected.");
            return;
        }

        var row = selected[0];
        var currentName = row.Name.TrimEnd('/');
        var newName = await _dialogs.ShowPromptAsync(
            row.IsPrefix ? "Rename Folder" : (IsLocalTab ? "Rename File" : "Rename Object"),
            row.IsPrefix
                ? (IsLocalTab
                    ? $"Enter new name for local folder '{currentName}':"
                    : $"Enter new name for folder '{currentName}/' (all nested objects will be server-side copied to the new prefix):")
                : $"Enter new name for '{currentName}':",
            "New name",
            defaultValue: currentName);

        if (string.IsNullOrWhiteSpace(newName))
        {
            return;
        }

        var trimmed = newName.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            await _dialogs.ShowMessageAsync("Invalid Name", "Name cannot contain '/' or '\\'. Use Move (F6) to move objects across folders.");
            return;
        }

        if (trimmed.Equals(currentName, StringComparison.Ordinal))
        {
            return;
        }

        // Instant O(1) OS rename for Local files and folders!
        if (IsLocalTab && session is LocalFileSystemSession localSession)
        {
            var newKey = S3PathHelper.CombinePrefixAndName(CurrentPrefix, trimmed, isFolder: row.IsPrefix);
            IsLoading = true;
            StatusSummary = $"Renaming '{currentName}' -> '{trimmed}'...";
            try
            {
                await localSession.MoveLocalAsync(BucketName, row.Item.Key, BucketName, newKey, isFolder: row.IsPrefix);
                _sharedCache.InvalidatePrefix(Account.Id, BucketName, CurrentPrefix);
                StatusSummary = $"Renamed '{currentName}' -> '{trimmed}'.";
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync("Rename Failed", ex.Message);
            }
            finally
            {
                IsLoading = false;
            }

            return;
        }

        if (!row.IsPrefix)
        {
            var newKey = S3PathHelper.CombinePrefixAndName(CurrentPrefix, trimmed, isFolder: false);
            IsLoading = true;
            StatusSummary = $"Renaming '{currentName}' -> '{trimmed}'...";
            try
            {
                await session.ServerSideCopyAsync(BucketName, row.Item.Key, BucketName, newKey);
                await session.DeleteObjectsAsync(BucketName, [row.Item.Key]);
                _sharedCache.InvalidateObject(Account.Id, BucketName, row.Item.Key);
                _sharedCache.InvalidateObject(Account.Id, BucketName, newKey);
                StatusSummary = $"Renamed '{currentName}' -> '{trimmed}'.";
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync("Rename Failed", ex.Message);
            }
            finally
            {
                IsLoading = false;
            }

            return;
        }

        // Folder rename: scan children, confirm, server-side copy every object to new prefix, then delete old keys
        var oldPrefix = S3PathHelper.NormalizePrefix(row.Item.Key);
        var newPrefix = S3PathHelper.CombinePrefixAndName(CurrentPrefix, trimmed, isFolder: true);

        IsLoading = true;
        StatusSummary = $"Scanning folder '{currentName}/' before rename...";
        IReadOnlyList<S3ObjectItem> children;
        try
        {
            children = await session.ListAllObjectsRecursiveAsync(BucketName, oldPrefix, IsRequesterPays);
        }
        catch (Exception ex)
        {
            IsLoading = false;
            await _dialogs.ShowMessageAsync("Rename Scan Failed", ex.Message);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        if (children.Count > 0)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Confirm Folder Rename",
                $"Rename folder '{currentName}/' to '{trimmed}/'?\n\nS3 will server-side copy {children.Count:N0} nested object(s) to '{newPrefix}' and remove the old keys.");
            if (!confirmed)
            {
                return;
            }
        }

        IsLoading = true;
        try
        {
            if (children.Count == 0)
            {
                await session.CreateFolderAsync(BucketName, newPrefix);
                await session.DeleteObjectsAsync(BucketName, [oldPrefix]);
            }
            else
            {
                var copiedOldKeys = new List<string>(children.Count + 1);
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    var destKey = newPrefix + child.Name.TrimStart('/');
                    StatusSummary = $"Renaming folder ({i + 1}/{children.Count}): {child.Name}...";
                    await session.ServerSideCopyAsync(BucketName, child.Key, BucketName, destKey);
                    copiedOldKeys.Add(child.Key);
                }

                copiedOldKeys.Add(oldPrefix);
                await session.DeleteObjectsAsync(BucketName, copiedOldKeys);
            }

            _sharedCache.InvalidateBucket(Account.Id, BucketName);
            StatusSummary = $"Renamed folder '{currentName}/' -> '{trimmed}/' ({children.Count:N0} object(s)).";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Folder Rename Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task CopyS3UriAsync()
    {
        var row = SelectedRow;
        var key = row is not null ? row.Item.Key : CurrentPrefix;
        var display = LocalFileSystemPathHelper.FormatLocationUri(Account, BucketName, key);

        await _dialogs.CopyTextToClipboardAsync(display);
        StatusSummary = IsLocalTab ? $"Copied path: {display}" : $"Copied URI: {display}";
    }

    [RelayCommand]
    public async Task BookmarkCurrentLocationAsync()
    {
        await _onAddBookmark(Account, BucketName, CurrentPrefix);
        var display = LocalFileSystemPathHelper.FormatLocationUri(Account, BucketName, CurrentPrefix);
        StatusSummary = $"Bookmarked {display}";
    }

    [RelayCommand]
    public async Task GenerateWebUrlsAsync()
    {
        if (IsLocalTab)
        {
            await _dialogs.ShowMessageAsync("S3 Cloud Feature", "Presigned / Web URLs are only available for S3 cloud accounts.");
            return;
        }

        var selected = GetSelectedRows().Where(r => !r.IsPrefix).Select(r => r.Item.Key).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.ShowMessageAsync("Select Files", "Select one or more files to generate Web / Presigned URLs.");
            return;
        }

        await _dialogs.ShowWebUrlsDialogAsync(Account, BucketName, selected);
    }

    [RelayCommand]
    public async Task ChangeStorageClassOrGlacierAsync()
    {
        if (IsLocalTab)
        {
            await _dialogs.ShowMessageAsync("S3 Cloud Feature", "Storage Class & Glacier Restore are only available for S3 cloud accounts.");
            return;
        }

        var selected = GetSelectedRows().Where(r => !r.IsPrefix).Select(r => r.Item.Key).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.ShowMessageAsync("Select Files", "Select one or more files to change Storage Class or initiate a Glacier Restore.");
            return;
        }

        await _dialogs.ShowStorageClassAndGlacierAsync(Account, BucketName, selected);
        foreach (var key in selected)
        {
            _sharedCache.InvalidateObject(Account.Id, BucketName, key);
        }

        await RefreshAsync();
    }

    [RelayCommand]
    public async Task InvalidateSelectedInCloudFrontAsync()
    {
        if (IsLocalTab)
        {
            await _dialogs.ShowMessageAsync("AWS CloudFront", "CloudFront invalidation is only available for AWS S3 cloud accounts.");
            return;
        }

        var selected = GetSelectedRows();
        var paths = selected.Count > 0
            ? selected.Select(r => r.IsPrefix ? $"/{r.Item.Key.TrimStart('/')}*" : $"/{r.Item.Key.TrimStart('/')}").ToList()
            : [string.IsNullOrEmpty(CurrentPrefix) ? "/*" : $"/{CurrentPrefix.TrimStart('/')}*"];

        await _dialogs.ShowCloudFrontManagerAsync(Account, BucketName, paths, initialTabIndex: 1);
    }

    [RelayCommand]
    public async Task CalculateCurrentFolderMetricsAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        var targetPrefix = SelectedRow is { IsPrefix: true } folder ? folder.Item.Key : CurrentPrefix;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        StatusSummary = $"Calculating recursive size for '{BucketName}/{targetPrefix}' (click ⏹ Stop to cancel)...";
        IsLoading = true;
        try
        {
            var summary = await session.CalculatePrefixMetricsAsync(BucketName, targetPrefix, IsRequesterPays, ct);
            var breakdown = string.Join(
                Environment.NewLine,
                summary.SizeByStorageClass.Select(kv => $"  • {kv.Key}: {summary.CountByStorageClass.GetValueOrDefault(kv.Key):N0} obj — {S3PathHelper.FormatByteSize(kv.Value)}"));

            StatusSummary = $"Size of '{targetPrefix}': {summary.TotalObjects:N0} objects, {S3PathHelper.FormatByteSize(summary.TotalSizeBytes)}";
            await _dialogs.ShowMessageAsync(
                $"Folder / Prefix Metrics — [{Account.Alias}] {BucketName}",
                $"Prefix: {(string.IsNullOrEmpty(targetPrefix) ? "(Bucket Root)" : targetPrefix)}\n" +
                $"Total Objects: {summary.TotalObjects:N0}\n" +
                $"Total Size: {S3PathHelper.FormatByteSize(summary.TotalSizeBytes)} ({summary.TotalSizeBytes:N0} bytes)\n\n" +
                $"Storage Class Breakdown:\n{(string.IsNullOrEmpty(breakdown) ? "  (empty)" : breakdown)}");
        }
        catch (OperationCanceledException)
        {
            StatusSummary = "Folder metrics calculation cancelled.";
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Metrics Failed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void EnqueueSingleFileUpload(string localFilePath, string relativeName, string? targetPrefixOverride = null)
    {
        var info = new FileInfo(localFilePath);
        var prefix = targetPrefixOverride is not null
            ? S3PathHelper.NormalizePrefix(targetPrefixOverride)
            : CurrentPrefix;
        var key = S3PathHelper.CombinePrefixAndName(prefix, relativeName, isFolder: false);
        _transferQueue.Enqueue(new TransferJobRequest
        {
            Direction = TransferDirection.Upload,
            SourceAccountName = "Local",
            SourceLocalPath = localFilePath,
            DestinationAccountId = Account.Id,
            DestinationAccountName = Account.Alias,
            DestinationBucket = BucketName,
            DestinationKey = key,
            TotalBytes = info.Length,
            // Leave ContentType null so TransferQueueService applies Custom MIME mappings & Default Header Rules first
            ContentType = null
        });
    }

    private async Task LoadPrefixAsync(string prefix, bool append, bool forceRefresh, bool recordHistory)
    {
        var normalized = S3PathHelper.NormalizePrefix(prefix);
        if (!append && recordHistory && !normalized.Equals(CurrentPrefix, StringComparison.Ordinal))
        {
            _backStack.Push(CurrentPrefix);
            _forwardStack.Clear();
            NotifyHistoryChanged();
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            StatusSummary = $"Account '{Account.DisplayName}' is disconnected.";
            return;
        }

        // Instant Directory Listing Cache hit when navigating Back / Forward / Up!
        if (!append && !forceRefresh &&
            _sharedCache.TryGetDirectoryListing(Account.Id, BucketName, normalized, out var cached) &&
            cached is not null)
        {
            CancelAndReleaseAllThumbnails();
            ClearGalleryPreview();
            IsServerSearchActive = false;
            CurrentPrefix = normalized;
            _nextContinuationToken = cached.NextContinuationToken;
            HasMorePages = cached.IsTruncated;
            _allLoadedRows.Clear();
            foreach (var item in cached.Items)
            {
                _allLoadedRows.Add(new ObjectRowViewModel(item));
            }

            ResetGridSelectionInternal();
            SelectedRow = null;
            SelectedCount = 0;
            HasSelection = false;
            HasFileSelection = false;
            ApplyFilter();
            UpdateListingStatusSummary(fromCache: true);

            if (IsGalleryView && DisplayedRows.Count > 0)
            {
                SelectedRow = DisplayedRows.FirstOrDefault(r => !r.IsPrefix) ?? DisplayedRows[0];
            }

            return;
        }

        IsLoading = true;
        if (!append)
        {
            CancelAndReleaseAllThumbnails();
            ClearGalleryPreview();
            IsServerSearchActive = false;
            CurrentPrefix = normalized;
            _nextContinuationToken = null;
            _allLoadedRows.Clear();
            DisplayedRows.Clear();
            VirtualizedGridRows.Clear();
            ResetGridSelectionInternal();
            SelectedRow = null;
            SelectedCount = 0;
            HasSelection = false;
            HasFileSelection = false;
        }

        try
        {
            var page = await session.ListObjectsAsync(
                BucketName,
                CurrentPrefix,
                append ? _nextContinuationToken : null,
                maxKeys: 1000,
                requesterPays: IsRequesterPays,
                ct: ct);

            if (ct.IsCancellationRequested || _isDisposed) return;

            foreach (var item in page.Items)
            {
                _allLoadedRows.Add(new ObjectRowViewModel(item));
            }

            _nextContinuationToken = page.NextContinuationToken;
            HasMorePages = page.IsTruncated;
            ApplyFilter();
            UpdateListingStatusSummary(fromCache: false);

            _sharedCache.SetDirectoryListing(
                Account.Id,
                BucketName,
                CurrentPrefix,
                _allLoadedRows.Select(r => r.Item).ToList(),
                _nextContinuationToken,
                HasMorePages);

            if (IsGalleryView && SelectedRow is null && DisplayedRows.Count > 0)
            {
                SelectedRow = DisplayedRows.FirstOrDefault(r => !r.IsPrefix) ?? DisplayedRows[0];
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer navigation
        }
        catch (Exception ex)
        {
            StatusSummary = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void UpdateListingStatusSummary(bool fromCache = false)
    {
        var totalBytes = _allLoadedRows.Where(r => !r.IsPrefix).Sum(r => r.SizeBytes);
        var folderCount = _allLoadedRows.Count(r => r.IsPrefix);
        var fileCount = _allLoadedRows.Count - folderCount;
        var suffix = HasMorePages
            ? " loaded — more pages available"
            : fromCache ? " • cached" : string.Empty;

        StatusSummary = HasMorePages
            ? $"{folderCount:N0} folders, {fileCount:N0}+ files ({S3PathHelper.FormatByteSize(totalBytes)}{suffix})"
            : $"{folderCount:N0} folders, {fileCount:N0} files ({S3PathHelper.FormatByteSize(totalBytes)}){suffix}";
    }

    private void ApplyFilter()
    {
        if (IsServerSearchActive)
        {
            return;
        }

        var query = FilterText.Trim();
        if (string.IsNullOrEmpty(query))
        {
            DisplayedRows.ReplaceRange(_allLoadedRows);
        }
        else
        {
            var filtered = new List<ObjectRowViewModel>(_allLoadedRows.Count);
            foreach (var row in _allLoadedRows)
            {
                if (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    row.StorageClass.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    filtered.Add(row);
                }
            }

            DisplayedRows.ReplaceRange(filtered);
        }

        if (IsGridView)
        {
            if (_selectedGridRows.Count > 0)
            {
                var visibleSet = DisplayedRows.ToHashSet();
                var removed = _selectedGridRows.Where(r => !visibleSet.Contains(r)).ToList();
                foreach (var stale in removed)
                {
                    stale.IsSelected = false;
                    _selectedGridRows.Remove(stale);
                }

                if (removed.Count > 0)
                {
                    SyncGridSelectionSummary();
                }
            }

            RebuildVirtualizedGridRows();
        }
    }

    private void RebuildVirtualizedGridRows()
    {
        var cols = Math.Max(1, _gridColumns);
        var groups = new List<ObjectGridRowGroup>((DisplayedRows.Count + cols - 1) / cols);
        for (var i = 0; i < DisplayedRows.Count; i += cols)
        {
            var count = Math.Min(cols, DisplayedRows.Count - i);
            var slice = new ObjectRowViewModel[count];
            for (var j = 0; j < count; j++)
            {
                slice[j] = DisplayedRows[i + j];
            }

            groups.Add(new ObjectGridRowGroup(slice));
        }

        VirtualizedGridRows.ReplaceRange(groups);
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    private void UpdateTitleAndUri()
    {
        if (IsLocalTab)
        {
            var root = LocalFileSystemPathHelper.GetRootDirectoryPath(BucketName);
            var leaf = string.IsNullOrEmpty(CurrentPrefix)
                ? root
                : $"{CurrentPrefix.TrimEnd('/').Split('/').Last()} ({BucketName})";
            Title = $"[{ProviderBadge}] {leaf}";
            UriBarText = LocalFileSystemPathHelper.ToDisplayPath(BucketName, CurrentPrefix);
            return;
        }

        var s3Leaf = string.IsNullOrEmpty(CurrentPrefix)
            ? BucketName
            : $"{BucketName}/{CurrentPrefix.TrimEnd('/').Split('/').Last()}";
        Title = $"[{ProviderBadge}] {Account.Alias}: {s3Leaf}";
        UriBarText = new ObjectAddress(Account.Id, BucketName, CurrentPrefix).ToDisplayUri(Account.Alias);
    }

    private void OnGridSelectionChanged(object? sender, TreeSelectionModelSelectionChangedEventArgs<ObjectRowViewModel> e)
    {
        var selected = GetSelectedRows();
        var current = selected.LastOrDefault();
        SelectedRow = current;
        SelectedCount = selected.Count;
        HasSelection = selected.Count > 0;
        HasFileSelection = selected.Any(r => !r.IsPrefix);
        OnPropertyChanged(nameof(CanOpenSelectedExternal));
        QuickLookSelectedCommand.NotifyCanExecuteChanged();
        OpenSelectedExternalCommand.NotifyCanExecuteChanged();
        _onObjectSelected(Account, current?.Item, IsRequesterPays);
    }

    public void Cleanup()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _galleryCts?.Cancel();
        _galleryCts?.Dispose();
        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        _autoRefreshDebounceCts?.Cancel();
        _autoRefreshDebounceCts?.Dispose();

        CancelAndReleaseAllThumbnails();
        ClearGalleryPreview();
        ResetGridSelectionInternal();
        VirtualizedGridRows.Clear();
        DisplayedRows.Clear();
        _allLoadedRows.Clear();
        TabFocused = null;
    }

    private static int CompareRows(ObjectRowViewModel? a, ObjectRowViewModel? b, bool ascending)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;

        if (a.IsPrefix != b.IsPrefix)
        {
            return a.IsPrefix ? -1 : 1;
        }

        var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        return ascending ? cmp : -cmp;
    }

    private static IBrush ParseBrush(string hex, string fallbackHex)
    {
        try
        {
            return new SolidColorBrush(Color.Parse(string.IsNullOrWhiteSpace(hex) ? fallbackHex : hex));
        }
        catch
        {
            return new SolidColorBrush(Color.Parse(fallbackHex));
        }
    }
}
