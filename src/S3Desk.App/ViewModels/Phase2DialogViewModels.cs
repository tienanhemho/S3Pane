using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Desk.App.Services;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using S3Desk.Infrastructure.Aws;

namespace S3Desk.App.ViewModels;

public sealed partial class SyncDiffRowViewModel : ObservableObject
{
    public SyncActionItem Item { get; }

    [ObservableProperty] private bool _isSelected;

    public SyncDiffRowViewModel(SyncActionItem item)
    {
        Item = item;
        _isSelected = item.IsSelectedByDefault;
    }

    public string RelativePath => Item.RelativePath;
    public string Reason => Item.Reason;
    public bool IsSkipped => Item.Action == SyncActionKind.SkipIdentical;

    public string ActionBadge => Item.Action switch
    {
        SyncActionKind.Upload => "⬆ Upload",
        SyncActionKind.Download => "⬇ Download",
        SyncActionKind.SameAccountCopy => "⧉ Server Copy",
        SyncActionKind.CrossAccountStreamCopy => "⚡ RAM Stream",
        SyncActionKind.UploadToSource => "⬅ Sync Back",
        SyncActionKind.DownloadToSource => "⬅ Download Back",
        SyncActionKind.DeleteDestination => "🗑 Delete Dest",
        SyncActionKind.DeleteSource => "🗑 Delete Src",
        _ => "✓ Identical"
    };

    public IBrush ActionBrush => Item.Action switch
    {
        SyncActionKind.DeleteDestination or SyncActionKind.DeleteSource => Brushes.IndianRed,
        SyncActionKind.CrossAccountStreamCopy => Brushes.Orange,
        SyncActionKind.SkipIdentical => Brushes.Gray,
        _ => Brushes.DeepSkyBlue
    };

    public string SourceSizeDisplay => Item.SourceSizeBytes >= 0 ? S3PathHelper.FormatByteSize(Item.SourceSizeBytes) : "—";
    public string DestSizeDisplay => Item.DestinationSizeBytes >= 0 ? S3PathHelper.FormatByteSize(Item.DestinationSizeBytes) : "—";
}

public sealed partial class SyncToolViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ISyncEngine _syncEngine;
    private readonly IDialogService _dialogs;
    private readonly IBandwidthThrottler _throttler;

    private SyncPlan? _lastPlan;
    private List<SyncDiffRowViewModel> _allRows = [];
    private bool _isInitializing = true;
    private CancellationTokenSource? _srcBucketsCts;
    private CancellationTokenSource? _dstBucketsCts;
    private CancellationTokenSource? _analyzeCts;

    public ObservableCollection<AccountProfile> ConnectedAccounts { get; } = [];
    public ObservableCollection<string> SourceBuckets { get; } = [];
    public ObservableCollection<string> DestinationBuckets { get; } = [];
    public ObservableCollection<SyncDiffRowViewModel> DisplayedRows { get; } = [];

    public IReadOnlyList<SyncEndpointKind> EndpointKinds { get; } = [SyncEndpointKind.LocalDirectory, SyncEndpointKind.S3BucketPrefix];
    public IReadOnlyList<SyncMode> SyncModes { get; } = [SyncMode.OneWayCopy, SyncMode.OneWayMirror, SyncMode.TwoWayBidirectional];
    public IReadOnlyList<SyncCompareMode> CompareModes { get; } = [SyncCompareMode.SizeAndModifiedTime, SyncCompareMode.ETagOrMd5, SyncCompareMode.ExistenceOnly];

    // Source config
    [ObservableProperty] private SyncEndpointKind _sourceKind = SyncEndpointKind.LocalDirectory;
    [ObservableProperty] private string _sourceLocalPath = string.Empty;
    [ObservableProperty] private AccountProfile? _sourceAccount;
    [ObservableProperty] private string? _sourceBucket;
    [ObservableProperty] private string _sourcePrefix = string.Empty;

    // Destination config
    [ObservableProperty] private SyncEndpointKind _destinationKind = SyncEndpointKind.S3BucketPrefix;
    [ObservableProperty] private string _destinationLocalPath = string.Empty;
    [ObservableProperty] private AccountProfile? _destinationAccount;
    [ObservableProperty] private string? _destinationBucket;
    [ObservableProperty] private string _destinationPrefix = string.Empty;

    // Sync options
    [ObservableProperty] private SyncMode _selectedSyncMode = SyncMode.OneWayCopy;
    [ObservableProperty] private SyncCompareMode _selectedCompareMode = SyncCompareMode.SizeAndModifiedTime;
    [ObservableProperty] private string _includePatterns = string.Empty;
    [ObservableProperty] private string _excludePatterns = "*.tmp;*.s3deskpart;Thumbs.db;.DS_Store";
    [ObservableProperty] private bool _showSkipped;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Choose Local Folder or Connected S3 Accounts on both sides, then click Analyze (Dry-Run).";
    [ObservableProperty] private bool _canExecute;

    public bool IsSourceLocal => SourceKind == SyncEndpointKind.LocalDirectory;
    public bool IsSourceS3 => SourceKind == SyncEndpointKind.S3BucketPrefix;
    public bool IsDestinationLocal => DestinationKind == SyncEndpointKind.LocalDirectory;
    public bool IsDestinationS3 => DestinationKind == SyncEndpointKind.S3BucketPrefix;

    public event Action? CloseRequested;

    public SyncToolViewModel(
        IMultiAccountConnectionPool pool,
        ISyncEngine syncEngine,
        IDialogService dialogs,
        IBandwidthThrottler throttler,
        ObjectBrowserTabViewModel? leftTab = null,
        ObjectBrowserTabViewModel? rightTab = null)
    {
        _pool = pool;
        _syncEngine = syncEngine;
        _dialogs = dialogs;
        _throttler = throttler;

        IncludePatterns = throttler.CurrentSettings.IncludePatterns;
        ExcludePatterns = throttler.CurrentSettings.ExcludePatterns;

        foreach (var session in _pool.GetActiveSessions().OrderBy(s => s.Profile.DisplayName))
        {
            ConnectedAccounts.Add(session.Profile);
        }

        // Pre-populate smart defaults from currently open Split-Pane tabs!
        if (leftTab is not null && rightTab is not null)
        {
            SourceKind = SyncEndpointKind.S3BucketPrefix;
            SourceAccount = ConnectedAccounts.FirstOrDefault(a => a.Id == leftTab.Account.Id);
            SourceBucket = leftTab.BucketName;
            SourcePrefix = leftTab.CurrentPrefix;

            DestinationKind = SyncEndpointKind.S3BucketPrefix;
            DestinationAccount = ConnectedAccounts.FirstOrDefault(a => a.Id == rightTab.Account.Id);
            DestinationBucket = rightTab.BucketName;
            DestinationPrefix = rightTab.CurrentPrefix;
        }
        else if (leftTab is not null)
        {
            DestinationKind = SyncEndpointKind.S3BucketPrefix;
            DestinationAccount = ConnectedAccounts.FirstOrDefault(a => a.Id == leftTab.Account.Id);
            DestinationBucket = leftTab.BucketName;
            DestinationPrefix = leftTab.CurrentPrefix;
        }
        else if (ConnectedAccounts.Count > 0)
        {
            DestinationAccount = ConnectedAccounts[0];
        }

        _isInitializing = false;
        if (SourceAccount is not null)
        {
            _ = LoadSourceBucketsAsync(SourceAccount, SourceBucket);
        }

        if (DestinationAccount is not null)
        {
            _ = LoadDestinationBucketsAsync(DestinationAccount, DestinationBucket);
        }
    }

    private void InvalidateStalePlan()
    {
        if (_lastPlan is null && !CanExecute && _allRows.Count == 0)
        {
            return;
        }

        _lastPlan = null;
        CanExecute = false;
        _allRows.Clear();
        DisplayedRows.Clear();
        StatusText = "Sync configuration changed — click Analyze (Dry-Run) to recompute the plan.";
    }

    partial void OnSourceKindChanged(SyncEndpointKind value)
    {
        OnPropertyChanged(nameof(IsSourceLocal));
        OnPropertyChanged(nameof(IsSourceS3));
        InvalidateStalePlan();
    }

    partial void OnDestinationKindChanged(SyncEndpointKind value)
    {
        OnPropertyChanged(nameof(IsDestinationLocal));
        OnPropertyChanged(nameof(IsDestinationS3));
        InvalidateStalePlan();
    }

    partial void OnSourceLocalPathChanged(string value) => InvalidateStalePlan();
    partial void OnDestinationLocalPathChanged(string value) => InvalidateStalePlan();
    partial void OnSourceBucketChanged(string? value) => InvalidateStalePlan();
    partial void OnDestinationBucketChanged(string? value) => InvalidateStalePlan();
    partial void OnSourcePrefixChanged(string value) => InvalidateStalePlan();
    partial void OnDestinationPrefixChanged(string value) => InvalidateStalePlan();
    partial void OnSelectedSyncModeChanged(SyncMode value) => InvalidateStalePlan();
    partial void OnSelectedCompareModeChanged(SyncCompareMode value) => InvalidateStalePlan();
    partial void OnIncludePatternsChanged(string value) => InvalidateStalePlan();
    partial void OnExcludePatternsChanged(string value) => InvalidateStalePlan();

    partial void OnSourceAccountChanged(AccountProfile? value)
    {
        InvalidateStalePlan();
        if (!_isInitializing)
        {
            _ = LoadSourceBucketsAsync(value, SourceBucket);
        }
    }

    partial void OnDestinationAccountChanged(AccountProfile? value)
    {
        InvalidateStalePlan();
        if (!_isInitializing)
        {
            _ = LoadDestinationBucketsAsync(value, DestinationBucket);
        }
    }

    partial void OnShowSkippedChanged(bool value) => RefreshDisplayedRows();

    private Task LoadSourceBucketsAsync(AccountProfile? account, string? preferredBucket)
    {
        _srcBucketsCts?.Cancel();
        _srcBucketsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _srcBucketsCts = cts;
        return LoadBucketsCoreAsync(account, SourceBuckets, preferredBucket, b => SourceBucket = b, () => ReferenceEquals(_srcBucketsCts, cts), cts.Token);
    }

    private Task LoadDestinationBucketsAsync(AccountProfile? account, string? preferredBucket)
    {
        _dstBucketsCts?.Cancel();
        _dstBucketsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _dstBucketsCts = cts;
        return LoadBucketsCoreAsync(account, DestinationBuckets, preferredBucket, b => DestinationBucket = b, () => ReferenceEquals(_dstBucketsCts, cts), cts.Token);
    }

    private async Task LoadBucketsCoreAsync(
        AccountProfile? account,
        ObservableCollection<string> target,
        string? preferredBucket,
        Action<string?> setBucket,
        Func<bool> isCurrent,
        CancellationToken ct)
    {
        var desired = preferredBucket;
        target.Clear();
        if (account is null)
        {
            return;
        }

        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            return;
        }

        try
        {
            var buckets = await session.ListBucketsAsync(ct);
            if (!isCurrent() || ct.IsCancellationRequested)
            {
                return;
            }

            foreach (var b in buckets)
            {
                target.Add(b.Name);
            }

            if (!string.IsNullOrWhiteSpace(desired) && target.Contains(desired, StringComparer.Ordinal))
            {
                setBucket(desired);
                return;
            }

            if (target.Count > 0)
            {
                setBucket(target[0]);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed
        }
        catch
        {
            // Keep manual entry available if bucket listing fails
        }
    }

    [RelayCommand]
    private async Task BrowseSourceFolderAsync()
    {
        var folder = await _dialogs.PickFolderAsync("Select Local Source Folder");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            SourceLocalPath = folder;
        }
    }

    [RelayCommand]
    private async Task BrowseDestinationFolderAsync()
    {
        var folder = await _dialogs.PickFolderAsync("Select Local Destination Folder");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            DestinationLocalPath = folder;
        }
    }

    [RelayCommand]
    private void SwapSides()
    {
        var oldSrcBucket = SourceBucket;
        var oldDstBucket = DestinationBucket;
        var oldSrcAccount = SourceAccount;
        var oldDstAccount = DestinationAccount;

        _isInitializing = true;
        try
        {
            (SourceKind, DestinationKind) = (DestinationKind, SourceKind);
            (SourceLocalPath, DestinationLocalPath) = (DestinationLocalPath, SourceLocalPath);
            SourceAccount = oldDstAccount;
            DestinationAccount = oldSrcAccount;
            SourceBucket = oldDstBucket;
            DestinationBucket = oldSrcBucket;
            (SourcePrefix, DestinationPrefix) = (DestinationPrefix, SourcePrefix);
        }
        finally
        {
            _isInitializing = false;
        }

        InvalidateStalePlan();
        _ = LoadSourceBucketsAsync(SourceAccount, oldDstBucket);
        _ = LoadDestinationBucketsAsync(DestinationAccount, oldSrcBucket);
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        if (!TryBuildRequest(out var request, out var error))
        {
            StatusText = error!;
            return;
        }

        _analyzeCts?.Cancel();
        _analyzeCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _analyzeCts = currentCts;

        IsBusy = true;
        CanExecute = false;
        _lastPlan = null;
        _allRows.Clear();
        DisplayedRows.Clear();

        try
        {
            var progress = new Progress<string>(msg => StatusText = msg);
            var plan = await _syncEngine.AnalyzeAsync(request!, progress, currentCts.Token);
            if (!ReferenceEquals(_analyzeCts, currentCts) || currentCts.IsCancellationRequested)
            {
                return;
            }

            _lastPlan = plan;
            _allRows = _lastPlan.Actions.Select(a => new SyncDiffRowViewModel(a)).ToList();
            RefreshDisplayedRows();

            CanExecute = _allRows.Any(r => r.IsSelected);
            StatusText = $"Dry-Run Ready: {_lastPlan.TransferCount} transfer(s) ({S3PathHelper.FormatByteSize(_lastPlan.TotalTransferBytes)}), {_lastPlan.DeleteCount} delete(s), {_lastPlan.SkippedCount} identical.";
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_analyzeCts, currentCts))
            {
                StatusText = "Analyze cancelled.";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_analyzeCts, currentCts))
            {
                StatusText = $"Analyze failed: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_analyzeCts, currentCts))
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task ExecuteSyncAsync()
    {
        if (_lastPlan is null)
        {
            return;
        }

        var selected = _allRows.Where(r => r.IsSelected && !r.IsSkipped).Select(r => r.Item).ToList();
        if (selected.Count == 0)
        {
            StatusText = "No actions selected to execute.";
            return;
        }

        if (selected.Any(a => a.Action is SyncActionKind.DeleteDestination or SyncActionKind.DeleteSource))
        {
            var delCount = selected.Count(a => a.Action is SyncActionKind.DeleteDestination or SyncActionKind.DeleteSource);
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Confirm Mirror Deletions",
                $"This sync plan will permanently delete {delCount} extraneous file(s) in destination. Continue?");
            if (!confirmed)
            {
                return;
            }
        }

        IsBusy = true;
        try
        {
            var count = await _syncEngine.ExecutePlanAsync(_lastPlan, selected);
            StatusText = $"Dispatched {count} sync operation(s) to the unified Transfer Queue (Tasks panel).";
            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = $"Sync execution failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    public void Dispose()
    {
        _srcBucketsCts?.Cancel();
        _srcBucketsCts?.Dispose();
        _srcBucketsCts = null;
        _dstBucketsCts?.Cancel();
        _dstBucketsCts?.Dispose();
        _dstBucketsCts = null;
        _analyzeCts?.Cancel();
        _analyzeCts?.Dispose();
        _analyzeCts = null;
    }

    private void RefreshDisplayedRows()
    {
        DisplayedRows.Clear();
        foreach (var row in _allRows)
        {
            if (ShowSkipped || !row.IsSkipped)
            {
                DisplayedRows.Add(row);
            }
        }
    }

    private bool TryBuildRequest(out SyncRequest? request, out string? error)
    {
        request = null;
        error = null;

        if (!TryBuildEndpoint(SourceKind, SourceLocalPath, SourceAccount, SourceBucket, SourcePrefix, "Source", requireExistingLocalDir: true, out var src, out error))
        {
            return false;
        }

        if (!TryBuildEndpoint(DestinationKind, DestinationLocalPath, DestinationAccount, DestinationBucket, DestinationPrefix, "Destination", requireExistingLocalDir: false, out var dst, out error))
        {
            return false;
        }

        if (src!.Kind == SyncEndpointKind.LocalDirectory && dst!.Kind == SyncEndpointKind.LocalDirectory)
        {
            error = "Select at least one S3 Bucket/Prefix endpoint (Local <-> S3 or Account A <-> Account B).";
            return false;
        }

        request = new SyncRequest
        {
            Source = src,
            Destination = dst!,
            Mode = SelectedSyncMode,
            CompareMode = SelectedCompareMode,
            IncludePatterns = IncludePatterns,
            ExcludePatterns = ExcludePatterns
        };
        return true;
    }

    private static bool TryBuildEndpoint(
        SyncEndpointKind kind,
        string localPath,
        AccountProfile? account,
        string? bucket,
        string prefix,
        string label,
        bool requireExistingLocalDir,
        out SyncEndpoint? endpoint,
        out string? error)
    {
        endpoint = null;
        error = null;

        if (kind == SyncEndpointKind.LocalDirectory)
        {
            if (string.IsNullOrWhiteSpace(localPath))
            {
                error = $"{label} local folder path is required.";
                return false;
            }

            var trimmedLocal = localPath.Trim();
            if (requireExistingLocalDir && !Directory.Exists(trimmedLocal))
            {
                error = $"{label} local folder does not exist: '{trimmedLocal}'. Check path or drive before syncing.";
                return false;
            }

            endpoint = new SyncEndpoint
            {
                Kind = SyncEndpointKind.LocalDirectory,
                LocalPath = trimmedLocal,
                AccountAlias = "Local"
            };
            return true;
        }

        if (account is null)
        {
            error = $"{label} connected S3 account is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(bucket))
        {
            error = $"{label} bucket name is required.";
            return false;
        }

        endpoint = new SyncEndpoint
        {
            Kind = SyncEndpointKind.S3BucketPrefix,
            AccountId = account.Id,
            AccountAlias = account.Alias,
            BucketName = bucket.Trim(),
            Prefix = S3PathHelper.NormalizePrefix(prefix),
            IsRequesterPays = account.DefaultRequesterPays
        };
        return true;
    }
}

public sealed partial class MultipartUploadRowViewModel : ObservableObject
{
    public IncompleteMultipartUploadInfo Info { get; }

    [ObservableProperty] private bool _isSelected = true;

    public MultipartUploadRowViewModel(IncompleteMultipartUploadInfo info)
    {
        Info = info;
    }

    public string Key => Info.Key;
    public string UploadIdShort => Info.UploadId.Length > 24 ? Info.UploadId[..24] + "..." : Info.UploadId;
    public string UploadIdFull => Info.UploadId;
    public string InitiatedDisplay => Info.InitiatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
    public string StorageClass => Info.StorageClass;
}

public sealed partial class MultipartManagerViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService? _dialogs;
    private bool _isInitialized;
    private CancellationTokenSource? _bucketsCts;
    private CancellationTokenSource? _scanCts;

    public ObservableCollection<AccountProfile> ConnectedAccounts { get; } = [];
    public ObservableCollection<string> Buckets { get; } = [];
    public ObservableCollection<MultipartUploadRowViewModel> Uploads { get; } = [];

    [ObservableProperty] private AccountProfile? _selectedAccount;
    [ObservableProperty] private string? _selectedBucket;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Select an account and bucket, then click Scan Incomplete Uploads.";

    public event Action? CloseRequested;

    public MultipartManagerViewModel(
        IMultiAccountConnectionPool pool,
        AccountProfile? preferredAccount = null,
        string? preferredBucket = null,
        IDialogService? dialogs = null)
    {
        _pool = pool;
        _dialogs = dialogs;
        foreach (var session in _pool.GetActiveSessions().OrderBy(s => s.Profile.DisplayName))
        {
            ConnectedAccounts.Add(session.Profile);
        }

        SelectedAccount = preferredAccount is not null
            ? ConnectedAccounts.FirstOrDefault(a => a.Id == preferredAccount.Id) ?? ConnectedAccounts.FirstOrDefault()
            : ConnectedAccounts.FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(preferredBucket))
        {
            SelectedBucket = preferredBucket;
        }

        _isInitialized = true;
        if (SelectedAccount is not null)
        {
            _ = LoadBucketsAsync(SelectedAccount, preferredBucket);
        }
    }

    partial void OnSelectedAccountChanged(AccountProfile? value)
    {
        if (_isInitialized)
        {
            _ = LoadBucketsAsync(value, SelectedBucket);
        }
    }

    private async Task LoadBucketsAsync(AccountProfile? account, string? preferredBucket)
    {
        _bucketsCts?.Cancel();
        _bucketsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _bucketsCts = cts;

        var desired = preferredBucket;
        Buckets.Clear();
        if (account is null) return;
        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        try
        {
            var list = await session.ListBucketsAsync(cts.Token);
            if (!ReferenceEquals(_bucketsCts, cts) || cts.IsCancellationRequested) return;

            foreach (var b in list)
            {
                Buckets.Add(b.Name);
            }

            if (!string.IsNullOrWhiteSpace(desired) && Buckets.Contains(desired, StringComparer.Ordinal))
            {
                SelectedBucket = desired;
            }
            else if (Buckets.Count > 0)
            {
                SelectedBucket = Buckets[0];
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed
        }
        catch
        {
            // Ignore bucket list failure
        }
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (SelectedAccount is null || string.IsNullOrWhiteSpace(SelectedBucket))
        {
            StatusText = "Select a connected account and bucket first.";
            return;
        }

        var session = _pool.GetSession(SelectedAccount.Id);
        if (session is null)
        {
            StatusText = "Selected account is disconnected.";
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        IsBusy = true;
        Uploads.Clear();
        try
        {
            var bucket = SelectedBucket.Trim();
            var found = await session.ListIncompleteMultipartUploadsAsync(bucket, cts.Token);
            if (!ReferenceEquals(_scanCts, cts) || cts.IsCancellationRequested) return;

            foreach (var u in found)
            {
                Uploads.Add(new MultipartUploadRowViewModel(u));
            }

            StatusText = found.Count == 0
                ? $"Clean! No orphaned incomplete multipart uploads found in '{bucket}'."
                : $"Found {found.Count} incomplete multipart upload(s) in '{bucket}'. Abort them to reclaim storage costs.";
        }
        catch (OperationCanceledException)
        {
            // Cancelled
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                StatusText = $"Scan failed: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task AbortSelectedAsync()
    {
        if (SelectedAccount is null || string.IsNullOrWhiteSpace(SelectedBucket)) return;
        var session = _pool.GetSession(SelectedAccount.Id);
        if (session is null) return;

        var targets = Uploads.Where(u => u.IsSelected).ToList();
        if (targets.Count == 0)
        {
            StatusText = "No incomplete uploads checked.";
            return;
        }

        if (_dialogs is not null)
        {
            var confirmed = await _dialogs.ShowConfirmAsync(
                "Abort Incomplete Multipart Uploads",
                $"Abort {targets.Count} selected incomplete multipart upload(s) in '{SelectedBucket}'? Any currently active upload using these Upload IDs will fail.");
            if (!confirmed) return;
        }

        IsBusy = true;
        var aborted = 0;
        try
        {
            foreach (var row in targets)
            {
                await session.AbortMultipartUploadAsync(row.Info.BucketName, row.Info.Key, row.Info.UploadId);
                Uploads.Remove(row);
                aborted++;
            }

            StatusText = $"Aborted {aborted} incomplete multipart upload(s).";
        }
        catch (Exception ex)
        {
            StatusText = $"Aborted {aborted}, then failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    public void Dispose()
    {
        _bucketsCts?.Cancel();
        _bucketsCts?.Dispose();
        _bucketsCts = null;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
    }
}

public sealed partial class SettingsDialogViewModel : ObservableObject
{
    private readonly ICredentialVault _vault;
    private readonly ThumbnailPipelineService _thumbnailPipeline;

    public IReadOnlyList<ChecksumMode> ChecksumModes { get; } =
    [
        ChecksumMode.Md5,
        ChecksumMode.Sha256,
        ChecksumMode.Crc32,
        ChecksumMode.Crc32C,
        ChecksumMode.Sha1
    ];

    public IReadOnlyList<ProxyProtocol> ProxyProtocols { get; } = [ProxyProtocol.Http, ProxyProtocol.Socks5];

    public IReadOnlyList<BrowserViewMode> ViewModes { get; } =
    [
        BrowserViewMode.Details,
        BrowserViewMode.MediumGrid,
        BrowserViewMode.LargeGrid,
        BrowserViewMode.Gallery
    ];

    public IReadOnlyList<ExternalOpenPolicy> OpenPolicies { get; } =
    [
        ExternalOpenPolicy.SafeInAppPromptDocuments,
        ExternalOpenPolicy.InAppOnly,
        ExternalOpenPolicy.PromptAllExternal
    ];

    [ObservableProperty] private int _globalConcurrencyLimit;
    [ObservableProperty] private int _multipartThresholdMb;
    [ObservableProperty] private int _multipartPartSizeMb;
    [ObservableProperty] private int _downloadChunkSizeMb;
    [ObservableProperty] private bool _verifyIntegrity;
    [ObservableProperty] private ChecksumMode _preferredChecksum;

    [ObservableProperty] private bool _enableBandwidthLimit;
    [ObservableProperty] private int _maxBandwidthKbps;
    [ObservableProperty] private bool _enableBandwidthSchedule;
    [ObservableProperty] private int _scheduleStartHour;
    [ObservableProperty] private int _scheduleEndHour;
    [ObservableProperty] private int _scheduledBandwidthKbps;

    [ObservableProperty] private bool _proxyEnabled;
    [ObservableProperty] private ProxyProtocol _proxyProtocol;
    [ObservableProperty] private string _proxyHost = string.Empty;
    [ObservableProperty] private int _proxyPort = 8080;
    [ObservableProperty] private string _proxyUsername = string.Empty;
    [ObservableProperty] private string _proxyPassword = string.Empty;

    [ObservableProperty] private string _includePatterns = string.Empty;
    [ObservableProperty] private string _excludePatterns = string.Empty;

    // Thumbnails, Views & Click-to-Open Security
    [ObservableProperty] private BrowserViewMode _defaultViewMode;
    [ObservableProperty] private bool _enableThumbnails;
    [ObservableProperty] private bool _thumbnailsRamOnly;
    [ObservableProperty] private int _maxThumbnailSourceMb;
    [ObservableProperty] private int _thumbnailDiskCacheMaxMb;
    [ObservableProperty] private int _thumbnailDiskCacheTtlDays;
    [ObservableProperty] private bool _skipThumbnailsOnRequesterPays;
    [ObservableProperty] private bool _skipThumbnailsOnGlacierIr;

    [ObservableProperty] private ExternalOpenPolicy _fileOpenPolicy;
    [ObservableProperty] private int _maxExternalOpenFileMb;
    [ObservableProperty] private bool _writeMarkOfTheWeb;
    [ObservableProperty] private bool _requireMagicByteVerification;
    [ObservableProperty] private string _thumbnailCacheSummary = string.Empty;
    [ObservableProperty] private string _validationMessage = string.Empty;

    public TransferSettings? Result { get; private set; }
    public ViewerAndSecuritySettings? ViewerSecurityResult { get; private set; }
    public event Action<bool>? CloseRequested;

    public SettingsDialogViewModel(
        TransferSettings current,
        ViewerAndSecuritySettings currentViewerSecurity,
        ICredentialVault vault,
        ThumbnailPipelineService thumbnailPipeline)
    {
        _vault = vault;
        _thumbnailPipeline = thumbnailPipeline;

        GlobalConcurrencyLimit = current.GlobalConcurrencyLimit;
        MultipartThresholdMb = current.MultipartThresholdMb;
        MultipartPartSizeMb = current.MultipartPartSizeMb;
        DownloadChunkSizeMb = current.DownloadChunkSizeMb;
        VerifyIntegrity = current.VerifyIntegrity;
        PreferredChecksum = current.PreferredChecksum;

        EnableBandwidthLimit = current.EnableBandwidthLimit;
        MaxBandwidthKbps = current.MaxBandwidthKbps;
        EnableBandwidthSchedule = current.EnableBandwidthSchedule;
        ScheduleStartHour = current.ScheduleStartHour;
        ScheduleEndHour = current.ScheduleEndHour;
        ScheduledBandwidthKbps = current.ScheduledBandwidthKbps;

        ProxyEnabled = current.ProxyEnabled;
        ProxyProtocol = current.ProxyProtocol;
        ProxyHost = current.ProxyHost;
        ProxyPort = current.ProxyPort;
        ProxyUsername = current.ProxyUsername;
        ProxyPassword = string.IsNullOrEmpty(current.EncryptedProxyPassword)
            ? string.Empty
            : SafeUnprotect(current.EncryptedProxyPassword);

        IncludePatterns = current.IncludePatterns;
        ExcludePatterns = current.ExcludePatterns;

        DefaultViewMode = currentViewerSecurity.DefaultViewMode;
        EnableThumbnails = currentViewerSecurity.EnableThumbnails;
        ThumbnailsRamOnly = currentViewerSecurity.ThumbnailsRamOnly;
        MaxThumbnailSourceMb = currentViewerSecurity.MaxThumbnailSourceMb;
        ThumbnailDiskCacheMaxMb = currentViewerSecurity.ThumbnailDiskCacheMaxMb;
        ThumbnailDiskCacheTtlDays = currentViewerSecurity.ThumbnailDiskCacheTtlDays;
        SkipThumbnailsOnRequesterPays = currentViewerSecurity.SkipThumbnailsOnRequesterPays;
        SkipThumbnailsOnGlacierIr = currentViewerSecurity.SkipThumbnailsOnGlacierIr;

        FileOpenPolicy = currentViewerSecurity.FileOpenPolicy;
        MaxExternalOpenFileMb = currentViewerSecurity.MaxExternalOpenFileMb;
        WriteMarkOfTheWeb = currentViewerSecurity.WriteMarkOfTheWeb;
        RequireMagicByteVerification = currentViewerSecurity.RequireMagicByteVerification;
        RefreshCacheSummary();
    }

    private void RefreshCacheSummary()
    {
        var stats = _thumbnailPipeline.GetCacheStats();
        ThumbnailCacheSummary =
            $"RAM Cache: {stats.MemoryEntryCount} thumb(s) ({S3PathHelper.FormatByteSize(stats.MemoryEstimatedBytes)})  •  " +
            $"Disk Cache: {stats.DiskFileCount} file(s) ({S3PathHelper.FormatByteSize(stats.DiskTotalBytes)})";
    }

    [RelayCommand]
    private async Task ClearThumbnailCacheAsync()
    {
        await _thumbnailPipeline.ClearCacheAsync();
        RefreshCacheSummary();
    }

    [RelayCommand]
    private void Save()
    {
        ValidationMessage = string.Empty;
        var normalizedProxyHost = ProxyHost.Trim();
        if (ProxyEnabled)
        {
            if (!AwsCredentialFactory.TryBuildProxyUri(ProxyProtocol, normalizedProxyHost, ProxyPort, out var validatedUri, out var proxyErr) ||
                validatedUri is null)
            {
                ValidationMessage = proxyErr ?? "Invalid proxy host configuration.";
                return;
            }

            normalizedProxyHost = validatedUri.Host;
        }

        var partSizeMb = Math.Clamp(MultipartPartSizeMb, 5, 512);
        var thresholdMb = Math.Max(partSizeMb, Math.Clamp(MultipartThresholdMb, 5, 1024));

        Result = new TransferSettings
        {
            GlobalConcurrencyLimit = Math.Clamp(GlobalConcurrencyLimit, 1, 64),
            MultipartThresholdMb = thresholdMb,
            MultipartPartSizeMb = partSizeMb,
            DownloadChunkSizeMb = Math.Clamp(DownloadChunkSizeMb, 1, 128),
            VerifyIntegrity = VerifyIntegrity,
            PreferredChecksum = PreferredChecksum,
            EnableBandwidthLimit = EnableBandwidthLimit,
            MaxBandwidthKbps = Math.Max(64, MaxBandwidthKbps),
            EnableBandwidthSchedule = EnableBandwidthSchedule,
            ScheduleStartHour = Math.Clamp(ScheduleStartHour, 0, 23),
            ScheduleEndHour = Math.Clamp(ScheduleEndHour, 0, 23),
            ScheduledBandwidthKbps = Math.Max(64, ScheduledBandwidthKbps),
            ProxyEnabled = ProxyEnabled,
            ProxyProtocol = ProxyProtocol,
            ProxyHost = normalizedProxyHost,
            ProxyPort = Math.Clamp(ProxyPort, 1, 65535),
            ProxyUsername = ProxyUsername.Trim(),
            EncryptedProxyPassword = string.IsNullOrEmpty(ProxyPassword) ? string.Empty : _vault.Protect(ProxyPassword),
            IncludePatterns = IncludePatterns.Trim(),
            ExcludePatterns = ExcludePatterns.Trim()
        };

        ViewerSecurityResult = new ViewerAndSecuritySettings
        {
            DefaultViewMode = DefaultViewMode,
            EnableThumbnails = EnableThumbnails,
            ThumbnailsRamOnly = ThumbnailsRamOnly,
            MaxThumbnailSourceMb = Math.Clamp(MaxThumbnailSourceMb, 1, 200),
            ThumbnailDiskCacheMaxMb = Math.Clamp(ThumbnailDiskCacheMaxMb, 10, 4096),
            ThumbnailDiskCacheTtlDays = Math.Clamp(ThumbnailDiskCacheTtlDays, 1, 90),
            SkipThumbnailsOnRequesterPays = SkipThumbnailsOnRequesterPays,
            SkipThumbnailsOnGlacierIr = SkipThumbnailsOnGlacierIr,
            FileOpenPolicy = FileOpenPolicy,
            MaxExternalOpenFileMb = Math.Clamp(MaxExternalOpenFileMb, 1, 2048),
            WriteMarkOfTheWeb = WriteMarkOfTheWeb,
            RequireMagicByteVerification = RequireMagicByteVerification
        };

        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);

    private string SafeUnprotect(string encrypted)
    {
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
