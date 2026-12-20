using System.Collections.Specialized;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using S3Pane.App.Docking;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IAccountRepository _repository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ICredentialVault _vault;
    private readonly ITransferQueueService _transferQueue;
    private readonly IBandwidthThrottler _throttler;
    private readonly IActivityLogger _logger;
    private readonly IDialogService _dialogs;
    private readonly ThumbnailPipelineService _thumbnails;
    private readonly SecureObjectOpenerService _opener;
    private readonly SharedObjectCache _sharedCache;
    private readonly ICliTerminalLauncher _cliTerminalLauncher;
    private ViewerAndSecuritySettings _viewerSecuritySettings = new();
    private CancellationTokenSource? _selectionDebounceCts;
    private (AccountProfile Account, S3ObjectItem? Item, bool RequesterPays)? _selectedInspectorTarget;
    private ObjectBrowserTabViewModel? _lastInspectorSyncedTab;
    private readonly HashSet<string> _openingBucketKeys = new(StringComparer.OrdinalIgnoreCase);
    private INotifyCollectionChanged? _leftDockablesNotifier;
    private INotifyCollectionChanged? _rightDockablesNotifier;

    public MainDockFactory DockFactory { get; }

    [ObservableProperty] private IRootDock _layout;
    [ObservableProperty] private bool _isSplitPaneActive;
    [ObservableProperty] private bool _hasActiveTab;
    [ObservableProperty] private bool _isVaultLocked;
    [ObservableProperty] private string _connectedSummary = "Connected: 0 / 0 accounts";
    [ObservableProperty] private string _bandwidthBadge = "Speed: Unlimited";
    [ObservableProperty] private string _statusMessage = "Ready — Add multiple S3 / R2 / MinIO accounts to browse simultaneously.";

    public MainWindowViewModel(
        IAccountRepository repository,
        ISettingsRepository settingsRepository,
        IMultiAccountConnectionPool pool,
        ICredentialVault vault,
        ITransferQueueService transferQueue,
        IBandwidthThrottler throttler,
        IActivityLogger logger,
        IDialogService dialogs,
        ThumbnailPipelineService thumbnails,
        SecureObjectOpenerService opener,
        SharedObjectCache sharedCache,
        ICliTerminalLauncher cliTerminalLauncher,
        MainDockFactory dockFactory)
    {
        _repository = repository;
        _settingsRepository = settingsRepository;
        _pool = pool;
        _vault = vault;
        _transferQueue = transferQueue;
        _throttler = throttler;
        _logger = logger;
        _dialogs = dialogs;
        _thumbnails = thumbnails;
        _opener = opener;
        _sharedCache = sharedCache;
        _cliTerminalLauncher = cliTerminalLauncher;
        DockFactory = dockFactory;

        _layout = DockFactory.CreateLayout();
        DockFactory.InitLayout(_layout);

        WireExplorerCallbacks();
        WireDockAndTransferCallbacks();
        _pool.SessionStateChanged += OnPoolSessionStateChanged;
    }

    private void WireDockAndTransferCallbacks()
    {
        AttachVisibleDockablesNotifier(DockFactory.LeftDocumentDock, ref _leftDockablesNotifier);
        AttachVisibleDockablesNotifier(DockFactory.RightDocumentDock, ref _rightDockablesNotifier);

        DockFactory.LeftDocumentDock.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DockFactory.LeftDocumentDock.VisibleDockables))
            {
                AttachVisibleDockablesNotifier(DockFactory.LeftDocumentDock, ref _leftDockablesNotifier);
            }

            if (e.PropertyName is nameof(DockFactory.LeftDocumentDock.ActiveDockable) or nameof(DockFactory.LeftDocumentDock.VisibleDockables))
            {
                if (DockFactory.LeftDocumentDock.ActiveDockable is ObjectBrowserTabViewModel tab)
                {
                    DockFactory.MarkTabFocused(tab);
                }

                SyncBucketFocusIndicators();
            }
        };

        DockFactory.RightDocumentDock.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DockFactory.RightDocumentDock.VisibleDockables))
            {
                AttachVisibleDockablesNotifier(DockFactory.RightDocumentDock, ref _rightDockablesNotifier);
            }

            if (e.PropertyName is nameof(DockFactory.RightDocumentDock.ActiveDockable) or nameof(DockFactory.RightDocumentDock.VisibleDockables))
            {
                if (DockFactory.RightDocumentDock.ActiveDockable is ObjectBrowserTabViewModel tab)
                {
                    DockFactory.MarkTabFocused(tab);
                }

                SyncBucketFocusIndicators();
            }
        };

        if (DockFactory.RootLayout is System.ComponentModel.INotifyPropertyChanged rootNpc)
        {
            rootNpc.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DockFactory.RootLayout.FocusedDockable))
                {
                    if (DockFactory.RootLayout.FocusedDockable is ObjectBrowserTabViewModel tab)
                    {
                        DockFactory.MarkTabFocused(tab);
                    }

                    SyncBucketFocusIndicators();
                }
            };
        }

        DockFactory.BottomToolDock.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DockFactory.BottomToolDock.ActiveDockable))
            {
                DispatchSelectedObjectToActiveBottomInspector();
            }
        };

        DockFactory.TabClosed += closedTab =>
        {
            if (ReferenceEquals(_lastInspectorSyncedTab, closedTab))
            {
                _lastInspectorSyncedTab = null;
            }

            SyncBucketFocusIndicators();
            if (!EnumerateOpenBrowserTabs().Any())
            {
                ScheduleBackgroundMemoryTrim(delayMs: 300);
            }
        };

        DockFactory.VersionsInspector.OnVersionMutated = (accountId, bucketName, key) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var tab in EnumerateOpenBrowserTabs())
                {
                    if (tab.IsAffectedByKey(accountId, bucketName, key))
                    {
                        tab.ScheduleAutoRefresh();
                    }
                }
            });
        };

        // Auto-refresh any open browser tabs when uploads, copies, moves, or sync transfers finish
        _transferQueue.JobUpdated += OnTransferJobUpdatedForAutoRefresh;
    }

    private void OnTransferJobUpdatedForAutoRefresh(object? sender, TransferJobSnapshot snapshot)
    {
        if (snapshot.Status != TransferStatus.Completed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var req = snapshot.Request;
            if (req.DestinationAccountId is Guid cacheDstAcc && !string.IsNullOrEmpty(req.DestinationBucket) && !string.IsNullOrEmpty(req.DestinationKey))
            {
                _sharedCache.InvalidateObject(cacheDstAcc, req.DestinationBucket, req.DestinationKey);
            }

            if ((req.DeleteSourceOnSuccess || req.Direction is TransferDirection.SameAccountMove or TransferDirection.CrossAccountStreamMove) &&
                req.SourceAccountId is Guid cacheSrcAcc && !string.IsNullOrEmpty(req.SourceBucket) && !string.IsNullOrEmpty(req.SourceKey))
            {
                _sharedCache.InvalidateObject(cacheSrcAcc, req.SourceBucket, req.SourceKey);
            }

            var openTabs = EnumerateOpenBrowserTabs().ToList();
            if (openTabs.Count == 0)
            {
                return;
            }

            foreach (var tab in openTabs)
            {
                var affectsDestination =
                    req.DestinationAccountId is Guid dstAccId &&
                    !string.IsNullOrEmpty(req.DestinationBucket) &&
                    tab.IsAffectedByKey(dstAccId, req.DestinationBucket, req.DestinationKey);

                var affectsSourceOnMove =
                    (req.DeleteSourceOnSuccess || req.Direction is TransferDirection.SameAccountMove or TransferDirection.CrossAccountStreamMove) &&
                    req.SourceAccountId is Guid srcAccId &&
                    !string.IsNullOrEmpty(req.SourceBucket) &&
                    tab.IsAffectedByKey(srcAccId, req.SourceBucket, req.SourceKey);

                if (affectsDestination || affectsSourceOnMove)
                {
                    tab.ScheduleAutoRefresh();
                }
            }
        });
    }

    private IEnumerable<ObjectBrowserTabViewModel> EnumerateOpenBrowserTabs()
    {
        if (DockFactory.LeftDocumentDock.VisibleDockables is { } leftTabs)
        {
            foreach (var d in leftTabs.OfType<ObjectBrowserTabViewModel>())
            {
                yield return d;
            }
        }

        if (DockFactory.RightDocumentDock.VisibleDockables is { } rightTabs)
        {
            foreach (var d in rightTabs.OfType<ObjectBrowserTabViewModel>())
            {
                yield return d;
            }
        }
    }

    private void AttachVisibleDockablesNotifier(
        Dock.Model.Mvvm.Controls.DocumentDock dock,
        ref INotifyCollectionChanged? currentNotifier)
    {
        if (currentNotifier is not null)
        {
            currentNotifier.CollectionChanged -= OnDocumentDockCollectionChanged;
            currentNotifier = null;
        }

        if (dock.VisibleDockables is INotifyCollectionChanged notifier)
        {
            notifier.CollectionChanged += OnDocumentDockCollectionChanged;
            currentNotifier = notifier;
        }
    }

    private void OnDocumentDockCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncBucketFocusIndicators();
    }

    private void SyncBucketFocusIndicators()
    {
        var leftTabs = DockFactory.LeftDocumentDock.VisibleDockables?
            .OfType<ObjectBrowserTabViewModel>()
            .ToList() ?? [];
        var rightTabs = DockFactory.IsSplitPaneEnabled
            ? (DockFactory.RightDocumentDock.VisibleDockables?
                .OfType<ObjectBrowserTabViewModel>()
                .ToList() ?? [])
            : [];

        // Single source of truth: Account Explorer highlight ALWAYS matches DockFactory.GetActiveTab()
        // while ALL open tabs (active + background) across both panes stay marked on both Accounts and Buckets.
        var focusedTab = DockFactory.GetActiveTab();
        HasActiveTab = focusedTab is not null;

        if (!ReferenceEquals(_lastInspectorSyncedTab, focusedTab))
        {
            _lastInspectorSyncedTab = focusedTab;
            if (focusedTab is null)
            {
                ClearAllBottomInspectors();
            }
            else
            {
                OnBrowserObjectSelected(focusedTab.Account, focusedTab.SelectedRow?.Item, focusedTab.IsRequesterPays);
            }
        }

        foreach (var accountNode in DockFactory.AccountExplorer.Accounts)
        {
            var accountId = accountNode.Profile.Id;
            var accountOpenTabs = leftTabs.Count(t => t.Account.Id == accountId) +
                                  rightTabs.Count(t => t.Account.Id == accountId);
            accountNode.OpenTabCount = accountOpenTabs;
            accountNode.HasActiveFocusTab = focusedTab is not null && focusedTab.Account.Id == accountId;

            foreach (var bucketNode in accountNode.AllBuckets)
            {
                var leftCount = leftTabs.Count(t =>
                    t.Account.Id == accountId &&
                    t.BucketName.Equals(bucketNode.Bucket.Name, StringComparison.OrdinalIgnoreCase));

                var rightCount = rightTabs.Count(t =>
                    t.Account.Id == accountId &&
                    t.BucketName.Equals(bucketNode.Bucket.Name, StringComparison.OrdinalIgnoreCase));

                var matchFocus = focusedTab is not null &&
                                 focusedTab.Account.Id == accountId &&
                                 focusedTab.BucketName.Equals(bucketNode.Bucket.Name, StringComparison.OrdinalIgnoreCase);

                bucketNode.IsOpenInLeftPane = leftCount > 0;
                bucketNode.IsOpenInRightPane = rightCount > 0;
                bucketNode.OpenTabCount = leftCount + rightCount;
                bucketNode.IsActiveFocus = matchFocus;
            }
        }
    }

    public async Task InitializeAsync()
    {
        await _repository.InitializeAsync();
        var secConfig = await _settingsRepository.LoadSecurityConfigAsync();
        if (secConfig.MasterPasswordEnabled && !string.IsNullOrEmpty(secConfig.MasterPasswordHashBase64))
        {
            IsVaultLocked = true;
            var unlocked = await PromptAndVerifyMasterPasswordAsync(secConfig);
            if (!unlocked)
            {
                StatusMessage = "🔒 Vault locked — authenticate with Master Password before accessing accounts or security settings.";
                return;
            }
        }

        await LoadUnlockedWorkspaceAsync();
    }

    private async Task<bool> PromptAndVerifyMasterPasswordAsync(SecurityAndEncryptionConfig secConfig)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var entered = await _dialogs.ShowPasswordPromptAsync(
                "S3Pane Vault Locked",
                attempt == 1
                    ? "Enter your Master Password to unlock S3Pane and connect saved cloud accounts:"
                    : $"Incorrect password (attempt {attempt} of 3). Try again:");
            if (entered is null)
            {
                return false;
            }

            if (S3Pane.TransferEngine.MasterPasswordManager.VerifyPassword(
                    entered,
                    secConfig.MasterPasswordSaltBase64,
                    secConfig.MasterPasswordHashBase64))
            {
                IsVaultLocked = false;
                return true;
            }
        }

        return false;
    }

    private async Task<bool> EnsureVaultUnlockedAsync()
    {
        if (!IsVaultLocked)
        {
            return true;
        }

        var secConfig = await _settingsRepository.LoadSecurityConfigAsync();
        if (!secConfig.MasterPasswordEnabled || string.IsNullOrEmpty(secConfig.MasterPasswordHashBase64))
        {
            IsVaultLocked = false;
            return true;
        }

        var unlocked = await PromptAndVerifyMasterPasswordAsync(secConfig);
        if (!unlocked)
        {
            StatusMessage = "🔒 Vault remains locked — Master Password authentication is required.";
            return false;
        }

        await LoadUnlockedWorkspaceAsync();
        return true;
    }

    private async Task LoadUnlockedWorkspaceAsync()
    {
        var savedSettings = await _settingsRepository.LoadTransferSettingsAsync();
        ApplyTransferSettings(savedSettings);
        _viewerSecuritySettings = await _settingsRepository.LoadViewerSecuritySettingsAsync();
        _thumbnails.UpdateSettings(_viewerSecuritySettings);
        await _transferQueue.RestorePersistedJobsAsync();

        await ReloadAccountsAndBookmarksAsync();

        var autoConnect = DockFactory.AccountExplorer.Accounts
            .Where(a => a.Profile.AutoConnectOnStartup)
            .ToList();

        if (autoConnect.Count > 0)
        {
            StatusMessage = $"Connecting {autoConnect.Count} account(s) simultaneously...";
            await Task.WhenAll(autoConnect.Select(ConnectAccountCoreAsync));
        }

        UpdateConnectedSummary();
        ScheduleBackgroundMemoryTrim(delayMs: 1500);
    }

    private static void ScheduleBackgroundMemoryTrim(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs);
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: false, compacting: true);
            }
            catch
            {
                // Best-effort memory trim
            }
        });
    }

    private void WireExplorerCallbacks()
    {
        var explorer = DockFactory.AccountExplorer;
        explorer.OnAddAccountRequested = AddAccountAsync;
        explorer.OnConnectAllRequested = ConnectAllAccountsAsync;
        explorer.OnConnectAccountRequested = ConnectAccountCoreAsync;
        explorer.OnDisconnectAccountRequested = DisconnectAccountCoreAsync;
        explorer.OnEditAccountRequested = EditAccountAsync;
        explorer.OnDeleteAccountRequested = DeleteAccountAsync;
        explorer.OnRefreshAccountBucketsRequested = LoadAccountBucketsAsync;
        explorer.OnAutoHideInaccessibleBucketsRequested = AutoHideInaccessibleBucketsAsync;
        explorer.OnCreateBucketRequested = CreateBucketForAccountAsync;
        explorer.OnAddExternalBucketRequested = AddExternalBucketAsync;
        explorer.OnActivateBucketRequested = ActivateOrOpenBucketAsync;
        explorer.OnOpenBucketRequested = OpenBucketAsync;
        explorer.OnOpenBucketPropertiesRequested = OpenBucketPropertiesForNodeAsync;
        explorer.OnShareBucketRequested = ShareBucketForNodeAsync;
        explorer.OnHideBucketRequested = HideBucketAsync;
        explorer.OnUnhideBucketRequested = UnhideBucketAsync;
        explorer.OnDeleteBucketRequested = DeleteBucketAsync;
        explorer.OnOpenBookmarkRequested = OpenBookmarkAsync;
        explorer.OnDeleteBookmarkRequested = DeleteBookmarkAsync;
        explorer.OnOpenLocalQuickFolderRequested = OpenLocalQuickFolderAsync;

        DockFactory.ObjectHeaders.OnRequestWebUrls = (acc, item) =>
            _ = _dialogs.ShowWebUrlsDialogAsync(acc, item.BucketName, [item.Key]);
        DockFactory.ObjectHeaders.OnRequestStorageClassOrGlacier = (acc, item) =>
            _ = _dialogs.ShowStorageClassAndGlacierAsync(acc, item.BucketName, [item.Key]);
    }

    [RelayCommand]
    public async Task AddAccountAsync()
    {
        if (!await EnsureVaultUnlockedAsync()) return;

        var result = await _dialogs.ShowAccountDialogAsync();
        if (result is null)
        {
            return;
        }

        var uniqueAlias = await _repository.EnsureUniqueAliasAsync(result.Profile.Alias);
        var profileToSave = uniqueAlias.Equals(result.Profile.Alias, StringComparison.Ordinal)
            ? result.Profile
            : result.Profile with { Alias = uniqueAlias };

        await _repository.SaveAccountAsync(profileToSave);
        var node = new AccountNodeViewModel(profileToSave);
        DockFactory.AccountExplorer.Accounts.Add(node);
        StatusMessage = uniqueAlias.Equals(result.Profile.Alias, StringComparison.Ordinal)
            ? $"Added account '{profileToSave.DisplayName}'. Connecting..."
            : $"Added account '{profileToSave.DisplayName}' (alias adjusted to '{uniqueAlias}' to avoid duplicate). Connecting...";
        await ConnectAccountCoreAsync(node);
    }

    [RelayCommand]
    public async Task ConnectAllAccountsAsync()
    {
        if (!await EnsureVaultUnlockedAsync()) return;

        var disconnected = DockFactory.AccountExplorer.Accounts
            .Where(a => !a.IsConnected)
            .ToList();

        if (disconnected.Count == 0)
        {
            StatusMessage = "All configured accounts are already connected.";
            return;
        }

        StatusMessage = $"Connecting {disconnected.Count} account(s) concurrently...";
        await Task.WhenAll(disconnected.Select(ConnectAccountCoreAsync));
        UpdateConnectedSummary();
    }

    [RelayCommand]
    public void ToggleSplitPane()
    {
        IsSplitPaneActive = DockFactory.ToggleSplitPane();
        SyncBucketFocusIndicators();
        StatusMessage = IsSplitPaneActive
            ? "Dual-Pane Split View enabled — open a second account/bucket on the right pane for direct F5 Copy / F6 Move."
            : "Single-Pane Multi-Tab View active.";
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        var app = Avalonia.Application.Current;
        if (app is null)
        {
            return;
        }

        var nextIsLight = app.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        app.RequestedThemeVariant = nextIsLight
            ? Avalonia.Styling.ThemeVariant.Light
            : Avalonia.Styling.ThemeVariant.Dark;

        StatusMessage = nextIsLight
            ? "Switched to Soft Paper Light theme (press Ctrl+Shift+T to toggle)."
            : "Switched to Soft Slate Dark theme (press Ctrl+Shift+T to toggle).";
    }

    [RelayCommand]
    public async Task AddExternalBucketFromMenuAsync() =>
        await AddExternalBucketAsync(DockFactory.AccountExplorer.SelectedAccount);

    [RelayCommand]
    public async Task CreateBucketFromMenuAsync()
    {
        var selected = DockFactory.AccountExplorer.SelectedAccount;
        var target = (selected is { IsCloudAccount: true } ? selected : null)
                     ?? DockFactory.AccountExplorer.Accounts.FirstOrDefault(a => a.IsCloudAccount && a.IsConnected);

        if (target is null)
        {
            await _dialogs.ShowMessageAsync("No Connected Cloud Account", "Connect an S3 cloud account first before creating a bucket.");
            return;
        }

        await CreateBucketForAccountAsync(target);
    }

    [RelayCommand]
    public Task ActiveTabUploadAsync() =>
        DockFactory.GetActiveTab()?.UploadFilesAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabDownloadAsync() =>
        DockFactory.GetActiveTab()?.DownloadSelectedAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabCopyAcrossPaneAsync() =>
        DockFactory.GetActiveTab()?.CopySelectedToOppositePaneAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabMoveAcrossPaneAsync() =>
        DockFactory.GetActiveTab()?.MoveSelectedToOppositePaneAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabNewFolderAsync() =>
        DockFactory.GetActiveTab()?.CreateFolderAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabRefreshAsync() =>
        DockFactory.GetActiveTab()?.RefreshAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabDeleteAsync() =>
        DockFactory.GetActiveTab()?.DeleteSelectedAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public async Task OpenSyncToolAsync()
    {
        var (leftTab, rightTab) = DockFactory.GetSplitPaneActiveTabs();
        await _dialogs.ShowSyncToolAsync(leftTab, rightTab);
        // Mirror Sync deletions execute directly via DeleteObjectsAsync (bypassing TransferQueue JobUpdated);
        // invalidate affected open tabs so deleted items disappear immediately.
        foreach (var tab in EnumerateOpenBrowserTabs().ToList())
        {
            _sharedCache.InvalidateBucket(tab.Account.Id, tab.BucketName);
            tab.ScheduleAutoRefresh();
        }
    }

    [RelayCommand]
    public async Task OpenMultipartManagerAsync()
    {
        var activeTab = DockFactory.GetActiveTab();
        var preferredAccount = activeTab is { IsCloudTab: true } ? activeTab.Account : null;
        var preferredBucket = activeTab is { IsCloudTab: true } ? activeTab.BucketName : null;
        await _dialogs.ShowMultipartManagerAsync(preferredAccount, preferredBucket);
    }

    [RelayCommand]
    public async Task OpenCliTerminalAsync()
    {
        var activeTab = DockFactory.GetActiveTab();
        var activeS3Uri = activeTab is { IsCloudTab: true } ? activeTab.UriBarText : null;
        var workingDir = activeTab is { IsLocalTab: true }
            ? LocalFileSystemPathHelper.ToLocalPath(activeTab.BucketName, activeTab.CurrentPrefix)
            : null;
        var result = _cliTerminalLauncher.LaunchCliTerminal(activeS3Uri, workingDir);
        if (result.Succeeded)
        {
            StatusMessage = result.Message ?? "Opened S3Pane CLI Terminal — 's3pane-cli' is ready to use.";
        }
        else
        {
            StatusMessage = result.Message ?? "Could not open CLI terminal.";
            await _dialogs.ShowMessageAsync("CLI Terminal Unavailable", StatusMessage);
        }
    }

    [RelayCommand]
    public async Task OpenSettingsDialogAsync()
    {
        if (!await EnsureVaultUnlockedAsync()) return;

        var updated = await _dialogs.ShowSettingsDialogAsync(_throttler.CurrentSettings, _viewerSecuritySettings);
        if (updated is null)
        {
            return;
        }

        await _settingsRepository.SaveTransferSettingsAsync(updated.TransferSettings);
        await _settingsRepository.SaveViewerSecuritySettingsAsync(updated.ViewerSecuritySettings);
        ApplyTransferSettings(updated.TransferSettings);
        _viewerSecuritySettings = updated.ViewerSecuritySettings;
        _thumbnails.UpdateSettings(_viewerSecuritySettings);
        _transferQueue.InvalidateCachedConfigs();
        StatusMessage = "Saved transfer, thumbnail, view mode & open security settings.";
    }

    private void ApplyTransferSettings(TransferSettings settings)
    {
        _throttler.UpdateSettings(settings);
        _transferQueue.GlobalConcurrencyLimit = settings.GlobalConcurrencyLimit;
        var activeLimit = settings.GetActiveBandwidthLimitBytesPerSecond(DateTime.Now);
        BandwidthBadge = activeLimit > 0
            ? $"Throttle: {S3PathHelper.FormatByteSize(activeLimit)}/s"
            : "Speed: Unlimited";
    }

    [RelayCommand]
    public async Task OpenActiveBucketPropertiesTabAsync(string tabIndexStr)
    {
        var tabIndex = int.TryParse(tabIndexStr, out var parsed) ? parsed : 0;
        var activeTab = DockFactory.GetActiveTab();
        if (activeTab is { IsCloudTab: true })
        {
            await _dialogs.ShowBucketPropertiesAsync(activeTab.Account, activeTab.BucketName, tabIndex);
            return;
        }

        var selectedBucket = DockFactory.AccountExplorer.SelectedBucket;
        if (selectedBucket is { IsCloudBucket: true })
        {
            await OpenBucketPropertiesForNodeAsync(selectedBucket, tabIndex);
            return;
        }

        await _dialogs.ShowMessageAsync("No S3 Bucket Selected", "Open an S3 cloud bucket tab (or right-click an S3 bucket in the left tree) first to manage its properties.");
    }

    [RelayCommand]
    public Task ActiveTabWebUrlsAsync() =>
        DockFactory.GetActiveTab()?.GenerateWebUrlsAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabStorageClassOrGlacierAsync() =>
        DockFactory.GetActiveTab()?.ChangeStorageClassOrGlacierAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task ActiveTabFolderMetricsAsync() =>
        DockFactory.GetActiveTab()?.CalculateCurrentFolderMetricsAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public async Task OpenDefaultHeadersDialogAsync()
    {
        var current = await _settingsRepository.LoadHeaderRulesAsync();
        var updated = await _dialogs.ShowDefaultHeadersDialogAsync(current);
        if (updated is null)
        {
            return;
        }

        await _settingsRepository.SaveHeaderRulesAsync(updated);
        _transferQueue.InvalidateCachedConfigs();
        StatusMessage = $"Saved {updated.DefaultHeaders.Count} Default HTTP Header rule(s) & {updated.CustomMimeTypes.Count} Custom MIME mapping(s).";
    }

    private async Task OpenBucketPropertiesForNodeAsync(BucketNodeViewModel bucketNode, int initialTabIndex)
    {
        if (bucketNode.IsLocalDrive)
        {
            await _dialogs.ShowMessageAsync("Local Drive", "Bucket Properties (Policy, CORS, Lifecycle, Hosting, Tags) are only available for S3 cloud buckets.");
            return;
        }

        if (!bucketNode.Account.IsConnected)
        {
            await ConnectAccountCoreAsync(bucketNode.Account);
            if (!bucketNode.Account.IsConnected) return;
        }

        await _dialogs.ShowBucketPropertiesAsync(bucketNode.Account.Profile, bucketNode.Bucket.Name, initialTabIndex);
    }

    [RelayCommand]
    public async Task OpenObjectLockDialogAsync()
    {
        var activeTab = DockFactory.GetActiveTab();
        if (activeTab is null || activeTab.IsLocalTab)
        {
            await _dialogs.ShowMessageAsync("No S3 Bucket Open", "Open an S3 cloud bucket tab first to manage S3 Object Lock (WORM), Legal Hold, or Auto-Retention Rules.");
            return;
        }

        var selectedKeys = activeTab.GetSelectedRows().Where(r => !r.IsPrefix).Select(r => r.Item.Key).ToList();
        await _dialogs.ShowObjectLockDialogAsync(activeTab.Account, activeTab.BucketName, selectedKeys);
        // Immediately invalidate cached upload rules so newly saved Object Lock auto-rules apply on the next upload
        _transferQueue.InvalidateCachedConfigs();
    }

    [RelayCommand]
    public async Task OpenSecurityAndEncryptionDialogAsync()
    {
        if (!await EnsureVaultUnlockedAsync()) return;

        var imported = await _dialogs.ShowSecurityAndEncryptionDialogAsync();
        _transferQueue.InvalidateCachedConfigs();
        if (imported)
        {
            await ReloadAccountsAndBookmarksAsync();
            StatusMessage = "Reloaded accounts after encrypted backup import.";
        }
    }

    [RelayCommand]
    public async Task OpenCloudFrontManagerAsync(string tabIndexStr)
    {
        var tabIdx = int.TryParse(tabIndexStr, out var p) ? p : 0;
        var activeTab = DockFactory.GetActiveTab();
        var cloudTab = activeTab is { IsCloudTab: true } ? activeTab : null;
        IReadOnlyList<string>? paths = null;

        if (cloudTab is not null && tabIdx == 1)
        {
            var selected = cloudTab.GetSelectedRows();
            paths = selected.Count > 0
                ? selected.Select(r => r.IsPrefix ? $"/{r.Item.Key.TrimStart('/')}*" : $"/{r.Item.Key.TrimStart('/')}").ToList()
                : string.IsNullOrEmpty(cloudTab.CurrentPrefix)
                    ? ["/*"]
                    : [$"/{cloudTab.CurrentPrefix.TrimStart('/')}*"];
        }

        await _dialogs.ShowCloudFrontManagerAsync(cloudTab?.Account, cloudTab?.BucketName, paths, tabIdx);
    }

    [RelayCommand]
    public async Task OpenIamManagerAsync(string tabIndexStr)
    {
        var tabIdx = int.TryParse(tabIndexStr, out var p) ? p : 0;
        var activeTab = DockFactory.GetActiveTab();
        var cloudTab = activeTab is { IsCloudTab: true } ? activeTab : null;
        await _dialogs.ShowIamManagerAsync(cloudTab?.Account, cloudTab?.BucketName, cloudTab?.CurrentPrefix, tabIdx);
    }

    private Task ShareBucketForNodeAsync(BucketNodeViewModel bucketNode) =>
        bucketNode.IsLocalDrive
            ? Task.CompletedTask
            : _dialogs.ShowIamManagerAsync(bucketNode.Account.Profile, bucketNode.Bucket.Name, bucketNode.Bucket.ExternalPrefix, initialTabIndex: 2);

    [RelayCommand]
    public async Task ShowAboutAsync()
    {
        await _dialogs.ShowMessageAsync(
            "About S3Pane",
            """
            S3Pane v1.0.0 — Simultaneous Multi-Account Object Storage Manager
            Cross-Platform GPU-Native Object Storage Client (.NET 10 LTS + Avalonia 12)

            • Unlimited Simultaneous Multi-Account Pool (AWS S3, Cloudflare R2, MinIO, Wasabi, B2, DO Spaces, GCS, Ceph, Custom S3)
            • Dual-Pane Split Workspace with Zero-Disk Cross-Account RAM Streaming (System.IO.Pipelines)
            • Resumable 5 TB Multipart Engine, 5-Algorithm Integrity Checksums, Scheduled Bandwidth Throttle, Proxy & 3-Way Sync
            • Full Bucket Administration (Policy, CORS, Lifecycle, Website Hosting, Logging, Tags, Acceleration, Metrics & Cross-Account Clone)
            • Versioning Manager, Storage Classes, Glacier Restore, Batch Web/Presigned URLs & Default HTTP Headers / MIME Rules
            • S3 Object Lock (WORM), SSE-S3/KMS/SSE-C, Client-Side AES-256-GCM + Brotli/GZip, Master Password, STS/SSO/IMDSv2 & Live ACL Editor
            • Amazon CloudFront Distributions + Unlimited Batch Invalidation, AWS IAM Manager + 2-Click Bucket Sharing & Full s3pane-cli

            Copyright (c) 2026 S3Pane Contributors
            Licensed under the GNU General Public License v3.0 or later (GPL-3.0-or-later).
            """);
    }

    [RelayCommand]
    public async Task ShowRoadmapFeatureHintAsync(string featureName)
    {
        await _dialogs.ShowMessageAsync(
            featureName,
            $"'{featureName}' is tracked in the S3Pane Engineering Roadmap (see docs/FEATURE_PARITY_ROADMAP.md).");
    }

    private async Task ReloadAccountsAndBookmarksAsync()
    {
        var accounts = await _repository.GetAllAccountsAsync();
        DockFactory.AccountExplorer.Accounts.Clear();

        // Always include built-in "This PC" local filesystem account at the top for dual-pane local <-> cloud drag & drop
        DockFactory.AccountExplorer.Accounts.Add(new AccountNodeViewModel(LocalFileSystemPathHelper.CreateBuiltInProfile()));

        foreach (var account in accounts)
        {
            if (account.IsLocalFileSystem)
            {
                continue;
            }

            DockFactory.AccountExplorer.Accounts.Add(new AccountNodeViewModel(account));
        }

        var bookmarks = await _repository.GetBookmarksAsync();
        DockFactory.AccountExplorer.Bookmarks.Clear();
        foreach (var bm in bookmarks)
        {
            DockFactory.AccountExplorer.Bookmarks.Add(bm);
        }

        UpdateConnectedSummary();
    }

    private async Task ConnectAccountCoreAsync(AccountNodeViewModel node)
    {
        node.IsBusy = true;
        node.ErrorMessage = null;
        try
        {
            await _pool.ConnectAsync(node.Profile);
            await LoadAccountBucketsAsync(node);
            StatusMessage = node.IsLocalAccount
                ? $"Mounted '{node.Profile.DisplayName}' ({node.Buckets.Count} local drive(s))."
                : $"Connected to '{node.Profile.DisplayName}' ({node.Buckets.Count} bucket(s)).";
        }
        catch (Exception ex)
        {
            node.ErrorMessage = ex.Message;
            StatusMessage = $"Failed to connect '{node.Profile.DisplayName}': {ex.Message}";
        }
        finally
        {
            node.IsBusy = false;
            UpdateConnectedSummary();
        }
    }

    private async Task DisconnectAccountCoreAsync(AccountNodeViewModel node)
    {
        if (node.IsLocalAccount)
        {
            return;
        }

        await _pool.DisconnectAsync(node.Profile.Id);
        _sharedCache.InvalidateAccount(node.Profile.Id);
        node.ClearBuckets();
        UpdateConnectedSummary();
        StatusMessage = $"Disconnected '{node.Profile.DisplayName}'.";
    }

    private async Task LoadAccountBucketsAsync(AccountNodeViewModel node)
    {
        var session = _pool.GetSession(node.Profile.Id);
        if (session is null)
        {
            return;
        }

        node.IsBusy = true;
        try
        {
            var buckets = await session.ListBucketsAsync();
            node.SetBuckets(buckets, DockFactory.AccountExplorer.FilterText);
            node.IsExpanded = true;
            SyncBucketFocusIndicators();
        }
        finally
        {
            node.IsBusy = false;
        }
    }

    private async Task HideBucketAsync(BucketNodeViewModel bucketNode)
    {
        if (bucketNode.IsLocalDrive) return;
        var accountNode = bucketNode.Account;
        await _repository.HideBucketAsync(accountNode.Profile.Id, bucketNode.Bucket.Name);
        var updatedProfile = await _repository.GetAccountByIdAsync(accountNode.Profile.Id);
        if (updatedProfile is not null)
        {
            accountNode.Profile = updatedProfile;
        }

        accountNode.ApplyFilter(DockFactory.AccountExplorer.FilterText);
        SyncBucketFocusIndicators();
        StatusMessage = $"Hidden bucket '{bucketNode.Bucket.Name}' on [{accountNode.Profile.Alias}]. Click 'Hidden Buckets' below the account's bucket list to view or unhide.";
    }

    private async Task UnhideBucketAsync(BucketNodeViewModel bucketNode)
    {
        var accountNode = bucketNode.Account;
        await _repository.UnhideBucketAsync(accountNode.Profile.Id, bucketNode.Bucket.Name);
        var updatedProfile = await _repository.GetAccountByIdAsync(accountNode.Profile.Id);
        if (updatedProfile is not null)
        {
            accountNode.Profile = updatedProfile;
        }

        accountNode.ApplyFilter(DockFactory.AccountExplorer.FilterText);
        SyncBucketFocusIndicators();
        StatusMessage = $"Restored visibility of bucket '{bucketNode.Bucket.Name}' on [{accountNode.Profile.Alias}].";
    }

    private async Task AutoHideInaccessibleBucketsAsync(AccountNodeViewModel node)
    {
        if (node.IsLocalAccount) return;
        var session = _pool.GetSession(node.Profile.Id);
        if (session is null)
        {
            return;
        }

        var candidates = node.AllBuckets.Where(b => !b.IsHidden).ToList();
        if (candidates.Count == 0)
        {
            StatusMessage = $"No visible buckets to check on '{node.Profile.DisplayName}'.";
            return;
        }

        node.IsBusy = true;
        StatusMessage = $"Probing access across {candidates.Count} bucket(s) on '{node.Profile.DisplayName}'...";
        var newlyHidden = 0;

        try
        {
            using var gate = new SemaphoreSlim(8);
            var tasks = candidates.Select(async bucketNode =>
            {
                await gate.WaitAsync();
                try
                {
                    var accessible = await session.CanAccessBucketAsync(bucketNode.Bucket.Name, bucketNode.Bucket.IsRequesterPays);
                    if (!accessible)
                    {
                        await _repository.HideBucketAsync(node.Profile.Id, bucketNode.Bucket.Name);
                        Interlocked.Increment(ref newlyHidden);
                    }
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);

            var updatedProfile = await _repository.GetAccountByIdAsync(node.Profile.Id);
            if (updatedProfile is not null)
            {
                node.Profile = updatedProfile;
            }

            node.ApplyFilter(DockFactory.AccountExplorer.FilterText);
            SyncBucketFocusIndicators();

            StatusMessage = newlyHidden > 0
                ? $"Auto-hid {newlyHidden} inaccessible (403/No-Access) bucket(s) on '{node.Profile.DisplayName}'."
                : $"All {candidates.Count} visible bucket(s) on '{node.Profile.DisplayName}' are accessible.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Auto-hide probe failed: {ex.Message}";
        }
        finally
        {
            node.IsBusy = false;
        }
    }

    private async Task EditAccountAsync(AccountNodeViewModel node)
    {
        if (node.IsLocalAccount) return;
        string secret = string.Empty;
        string? token = null;
        var decryptWarning = false;
        try
        {
            secret = string.IsNullOrEmpty(node.Profile.EncryptedSecretKey)
                ? string.Empty
                : _vault.Unprotect(node.Profile.EncryptedSecretKey);
            token = string.IsNullOrEmpty(node.Profile.EncryptedSessionToken)
                ? null
                : _vault.Unprotect(node.Profile.EncryptedSessionToken);
        }
        catch (Exception ex)
        {
            decryptWarning = true;
            await _dialogs.ShowMessageAsync(
                "Vault Decryption Warning",
                $"Could not decrypt saved credentials for '{node.Profile.DisplayName}' ({ex.Message}).\n\nPlease re-enter the Secret Access Key / Session Token and save to re-encrypt.");
        }

        var result = await _dialogs.ShowAccountDialogAsync(
            node.Profile,
            new AccountSecrets(node.Profile.AccessKeyId, secret, token));

        if (result is null)
        {
            return;
        }

        _ = decryptWarning;

        var uniqueAlias = await _repository.EnsureUniqueAliasAsync(result.Profile.Alias, excludeAccountId: result.Profile.Id);
        var profileToSave = uniqueAlias.Equals(result.Profile.Alias, StringComparison.Ordinal)
            ? result.Profile
            : result.Profile with { Alias = uniqueAlias };

        await _repository.SaveAccountAsync(profileToSave);
        node.Profile = profileToSave;

        if (!uniqueAlias.Equals(result.Profile.Alias, StringComparison.Ordinal))
        {
            StatusMessage = $"Saved account '{profileToSave.DisplayName}' (alias adjusted to '{uniqueAlias}' to avoid duplicate).";
        }

        if (node.IsConnected)
        {
            await ConnectAccountCoreAsync(node);
        }
    }

    private async Task DeleteAccountAsync(AccountNodeViewModel node)
    {
        if (node.IsLocalAccount) return;
        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete Account",
            $"Remove account '{node.Profile.DisplayName}' from S3Pane? (Cloud data is untouched.)");
        if (!confirmed)
        {
            return;
        }

        DockFactory.CloseTabsMatching(t => t.Account.Id == node.Profile.Id);
        await _pool.DisconnectAsync(node.Profile.Id);
        _sharedCache.InvalidateAccount(node.Profile.Id);
        await _repository.DeleteAccountAsync(node.Profile.Id);
        DockFactory.AccountExplorer.Accounts.Remove(node);
        if (ReferenceEquals(DockFactory.AccountExplorer.SelectedAccount, node))
        {
            DockFactory.AccountExplorer.SelectedAccount = null;
            DockFactory.AccountExplorer.SelectedBucket = null;
        }

        SyncBucketFocusIndicators();
        UpdateConnectedSummary();
        StatusMessage = $"Removed account '{node.Profile.DisplayName}'.";
    }

    private async Task CreateBucketForAccountAsync(AccountNodeViewModel node)
    {
        if (node.IsLocalAccount) return;
        if (!node.IsConnected)
        {
            await ConnectAccountCoreAsync(node);
            if (!node.IsConnected)
            {
                return;
            }
        }

        var bucketName = await _dialogs.ShowPromptAsync(
            $"Create Bucket — {node.Profile.DisplayName}",
            $"Enter globally unique bucket name for [{node.Profile.Alias}] ({node.Profile.Region}):",
            "Bucket name");

        if (string.IsNullOrWhiteSpace(bucketName))
        {
            return;
        }

        var (isValid, validationError) = S3PathHelper.ValidateBucketName(bucketName.Trim());
        if (!isValid)
        {
            await _dialogs.ShowMessageAsync("Invalid Bucket Name", validationError!);
            return;
        }

        try
        {
            var session = _pool.GetSession(node.Profile.Id)!;
            await session.CreateBucketAsync(bucketName.Trim(), node.Profile.Region);
            await LoadAccountBucketsAsync(node);
            StatusMessage = $"Created bucket '{bucketName.Trim()}' in '{node.Profile.DisplayName}'.";
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Create Bucket Failed", ex.Message);
        }
    }

    private async Task DeleteBucketAsync(BucketNodeViewModel bucketNode)
    {
        if (bucketNode.IsLocalDrive) return;
        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete Bucket",
            $"Delete bucket '{bucketNode.Bucket.Name}' from account '{bucketNode.Account.Profile.DisplayName}'? The bucket must be empty.");
        if (!confirmed)
        {
            return;
        }

        var session = _pool.GetSession(bucketNode.Account.Profile.Id);
        if (session is null)
        {
            return;
        }

        try
        {
            var accountId = bucketNode.Account.Profile.Id;
            var bucketName = bucketNode.Bucket.Name;
            await session.DeleteBucketAsync(bucketName);
            DockFactory.CloseTabsMatching(t =>
                t.Account.Id == accountId &&
                t.BucketName.Equals(bucketName, StringComparison.OrdinalIgnoreCase));
            _sharedCache.InvalidateBucket(accountId, bucketName);
            if (ReferenceEquals(DockFactory.AccountExplorer.SelectedBucket, bucketNode))
            {
                DockFactory.AccountExplorer.SelectedBucket = null;
            }

            await LoadAccountBucketsAsync(bucketNode.Account);
            StatusMessage = $"Deleted bucket '{bucketName}'.";
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("Delete Bucket Failed", ex.Message);
        }
    }

    private async Task AddExternalBucketAsync(AccountNodeViewModel? preferredAccount)
    {
        var allProfiles = DockFactory.AccountExplorer.Accounts
            .Where(a => a.IsCloudAccount)
            .Select(a => a.Profile)
            .ToList();
        if (allProfiles.Count == 0)
        {
            await _dialogs.ShowMessageAsync("No Cloud Accounts", "Add an S3 cloud account first (or an Anonymous account for public buckets) before mounting an External Bucket.");
            return;
        }

        var preferredCloudId = preferredAccount is { IsCloudAccount: true } ? preferredAccount.Profile.Id : (Guid?)null;
        var entry = await _dialogs.ShowExternalBucketDialogAsync(allProfiles, preferredCloudId);
        if (entry is null)
        {
            return;
        }

        await _repository.AddExternalBucketAsync(entry);
        var updatedProfile = await _repository.GetAccountByIdAsync(entry.AccountId);
        var node = DockFactory.AccountExplorer.Accounts.FirstOrDefault(a => a.Profile.Id == entry.AccountId);
        if (node is not null && updatedProfile is not null)
        {
            node.Profile = updatedProfile;
            if (node.IsConnected)
            {
                await ConnectAccountCoreAsync(node);
            }
        }
    }

    private async Task ActivateOrOpenBucketAsync(BucketNodeViewModel bucketNode)
    {
        var preferRight = DockFactory.IsRightPaneFocused();
        var existing = DockFactory.FindOpenTabAnyPane(bucketNode.Account.Profile.Id, bucketNode.Bucket.Name, preferRight);
        if (existing is { } match)
        {
            DockFactory.FocusExistingTab(match.Tab, match.IsRightPane);
            IsSplitPaneActive = DockFactory.IsSplitPaneEnabled;
            SyncBucketFocusIndicators();
            return;
        }

        await OpenBucketAsync(bucketNode, useRightPane: preferRight);
    }

    private async Task OpenBucketAsync(BucketNodeViewModel bucketNode, bool useRightPane)
    {
        var guardKey = $"{bucketNode.Account.Profile.Id:N}:{bucketNode.Bucket.Name}:{useRightPane}";
        if (!_openingBucketKeys.Add(guardKey))
        {
            return;
        }

        try
        {
            if (!bucketNode.Account.IsConnected)
            {
                await ConnectAccountCoreAsync(bucketNode.Account);
                if (!bucketNode.Account.IsConnected)
                {
                    return;
                }
            }

            await OpenLocationInPaneAsync(
                bucketNode.Account.Profile,
                bucketNode.Bucket.Name,
                bucketNode.Bucket.ExternalPrefix,
                bucketNode.Bucket.IsRequesterPays,
                useRightPane);
        }
        finally
        {
            _openingBucketKeys.Remove(guardKey);
        }
    }

    private async Task OpenBookmarkAsync(BookmarkItem bookmark)
    {
        var node = DockFactory.AccountExplorer.Accounts.FirstOrDefault(a => a.Profile.Id == bookmark.AccountId);
        if (node is null)
        {
            return;
        }

        if (!node.IsConnected)
        {
            await ConnectAccountCoreAsync(node);
            if (!node.IsConnected)
            {
                return;
            }
        }

        await OpenLocationInPaneAsync(
            node.Profile,
            bookmark.BucketName,
            bookmark.Prefix,
            node.Profile.DefaultRequesterPays,
            useRightPane: false);
    }

    private async Task DeleteBookmarkAsync(BookmarkItem bookmark)
    {
        await _repository.DeleteBookmarkAsync(bookmark.Id);
        DockFactory.AccountExplorer.Bookmarks.Remove(bookmark);
    }

    private async Task OpenLocalQuickFolderAsync(string folderKind)
    {
        var localNode = DockFactory.AccountExplorer.Accounts.FirstOrDefault(a => a.IsLocalAccount);
        if (localNode is null)
        {
            return;
        }

        if (!localNode.IsConnected)
        {
            await ConnectAccountCoreAsync(localNode);
            if (!localNode.IsConnected)
            {
                return;
            }
        }

        var resolved = folderKind.ToLowerInvariant() switch
        {
            "home" => LocalFileSystemPathHelper.TryGetSpecialFolderLocation(Environment.SpecialFolder.UserProfile, out var hb, out var hp) ? (hb, hp) : default,
            "desktop" => LocalFileSystemPathHelper.TryGetSpecialFolderLocation(Environment.SpecialFolder.DesktopDirectory, out var db, out var dp) ? (db, dp) : default,
            "downloads" => LocalFileSystemPathHelper.TryGetDownloadsFolderLocation(out var dlb, out var dlp) ? (dlb, dlp) : default,
            _ => default
        };

        if (string.IsNullOrEmpty(resolved.Item1))
        {
            StatusMessage = $"Could not locate local '{folderKind}' folder on this machine.";
            return;
        }

        await OpenLocationInPaneAsync(
            localNode.Profile,
            resolved.Item1,
            resolved.Item2,
            isRequesterPays: false,
            useRightPane: DockFactory.IsRightPaneFocused());
    }

    private Task SwitchLocalDriveFromTabAsync(ObjectBrowserTabViewModel sourceTab, string targetDriveBucket, string targetPrefix)
    {
        var isRightPane = DockFactory.IsSplitPaneEnabled &&
                          DockFactory.RightDocumentDock.VisibleDockables?.Contains(sourceTab) == true;
        return OpenLocationInPaneAsync(
            sourceTab.Account,
            targetDriveBucket,
            targetPrefix,
            isRequesterPays: false,
            useRightPane: isRightPane);
    }

    private async Task OpenLocationInPaneAsync(
        AccountProfile account,
        string bucketName,
        string prefix,
        bool isRequesterPays,
        bool useRightPane)
    {
        // Deduplicate: focus existing open tab for this (Account, Bucket) in the target pane instead of spawning duplicates
        var existingTab = DockFactory.FindOpenTab(account.Id, bucketName, useRightPane);
        if (existingTab is not null)
        {
            DockFactory.FocusExistingTab(existingTab, useRightPane);
            IsSplitPaneActive = DockFactory.IsSplitPaneEnabled;
            SyncBucketFocusIndicators();

            var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
            if (!existingTab.CurrentPrefix.Equals(normalizedPrefix, StringComparison.Ordinal))
            {
                await existingTab.NavigateToPrefixAsync(normalizedPrefix);
            }

            return;
        }

        var tab = new ObjectBrowserTabViewModel(
            account,
            bucketName,
            prefix,
            isRequesterPays,
            _pool,
            _transferQueue,
            _dialogs,
            _thumbnails,
            _opener,
            _sharedCache,
            DockFactory.GetOppositeActiveTab,
            OnBrowserObjectSelected,
            AddBookmarkFromBrowserAsync,
            _viewerSecuritySettings.DefaultViewMode,
            account.IsLocalFileSystem ? SwitchLocalDriveFromTabAsync : null);

        tab.TabFocused += focused =>
        {
            DockFactory.MarkTabFocused(focused);
            SyncBucketFocusIndicators();
        };

        DockFactory.OpenDocumentTab(tab, useRightPane);
        IsSplitPaneActive = DockFactory.IsSplitPaneEnabled;
        SyncBucketFocusIndicators();
        await tab.InitializeAsync();
    }

    private async Task AddBookmarkFromBrowserAsync(AccountProfile account, string bucketName, string prefix)
    {
        var label = account.IsLocalFileSystem
            ? $"💻 {LocalFileSystemPathHelper.ToDisplayPath(bucketName, prefix)}"
            : string.IsNullOrEmpty(prefix)
                ? $"[{account.Alias}] {bucketName}"
                : $"[{account.Alias}] {bucketName}/{prefix.TrimEnd('/')}";

        var bookmark = new BookmarkItem(Guid.NewGuid(), account.Id, bucketName, prefix, label, DateTimeOffset.UtcNow);
        await _repository.SaveBookmarkAsync(bookmark);
        DockFactory.AccountExplorer.Bookmarks.Add(bookmark);
    }

    private void ClearAllBottomInspectors()
    {
        _selectionDebounceCts?.Cancel();
        _selectionDebounceCts?.Dispose();
        _selectionDebounceCts = null;
        _selectedInspectorTarget = null;

        var dummyProfile = new AccountProfile { DisplayName = string.Empty, Alias = string.Empty };
        _ = DockFactory.PermissionsInspector.LoadPermissionsAsync(dummyProfile, null);
        _ = DockFactory.ObjectHeaders.LoadMetadataAsync(dummyProfile, null, false);
        _ = DockFactory.ObjectPreview.LoadObjectAsync(dummyProfile, null, false);
        DockFactory.VersionsInspector.ClearTarget();
    }

    private void OnBrowserObjectSelected(AccountProfile account, S3ObjectItem? item, bool requesterPays)
    {
        _selectionDebounceCts?.Cancel();
        _selectionDebounceCts?.Dispose();
        _selectionDebounceCts = null;

        _selectedInspectorTarget = (account, item, requesterPays);

        // Clear all inspectors immediately when selection is cleared or folder selected (0 S3 calls)
        if (item is null || item.IsPrefix)
        {
            _ = DockFactory.PermissionsInspector.LoadPermissionsAsync(account, null);
            _ = DockFactory.ObjectHeaders.LoadMetadataAsync(account, null, requesterPays);
            _ = DockFactory.ObjectPreview.LoadObjectAsync(account, null, requesterPays);
            DockFactory.VersionsInspector.ClearTarget();
            return;
        }

        // 130ms debounce so holding arrow keys across rows never floods S3 with wasted requests
        _selectionDebounceCts = new CancellationTokenSource();
        var token = _selectionDebounceCts.Token;
        _ = Task.Delay(130, token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                Dispatcher.UIThread.Post(DispatchSelectedObjectToActiveBottomInspector);
            }
        }, TaskScheduler.Default);
    }

    private void DispatchSelectedObjectToActiveBottomInspector()
    {
        if (_selectedInspectorTarget is not { Item: { IsPrefix: false } item } target)
        {
            return;
        }

        // Lazy-load ONLY the currently visible bottom inspector tab (0 S3 calls when on Tasks or Event Log!)
        var activeTool = DockFactory.BottomToolDock.ActiveDockable;
        if (ReferenceEquals(activeTool, DockFactory.ObjectPreview))
        {
            _ = DockFactory.ObjectPreview.LoadObjectAsync(target.Account, item, target.RequesterPays);
        }
        else if (ReferenceEquals(activeTool, DockFactory.ObjectHeaders))
        {
            _ = DockFactory.ObjectHeaders.LoadMetadataAsync(target.Account, item, target.RequesterPays);
        }
        else if (ReferenceEquals(activeTool, DockFactory.VersionsInspector))
        {
            _ = DockFactory.VersionsInspector.LoadVersionsAsync(target.Account, item.BucketName, item.Key);
        }
        else if (ReferenceEquals(activeTool, DockFactory.PermissionsInspector))
        {
            _ = DockFactory.PermissionsInspector.LoadPermissionsAsync(target.Account, item);
        }
    }

    private void OnPoolSessionStateChanged(object? sender, AccountSessionStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var node = DockFactory.AccountExplorer.Accounts.FirstOrDefault(a => a.Profile.Id == e.AccountId);
            if (node is not null)
            {
                node.ConnectionState = e.State;
                node.ErrorMessage = e.ErrorMessage;
            }

            UpdateConnectedSummary();
        });
    }

    private void UpdateConnectedSummary()
    {
        var cloudAccounts = DockFactory.AccountExplorer.Accounts.Where(a => a.IsCloudAccount).ToList();
        var total = cloudAccounts.Count;
        var connected = cloudAccounts.Count(a => a.IsConnected);
        ConnectedSummary = total > 0
            ? $"This PC + {connected} / {total} cloud account(s)"
            : "This PC ready • Add cloud accounts";
    }
}
