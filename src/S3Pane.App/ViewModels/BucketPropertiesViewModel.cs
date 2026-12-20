using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class EditableCorsRule : ObservableObject
{
    [ObservableProperty] private string _id = string.Empty;
    [ObservableProperty] private string _allowedOrigins = "*";
    [ObservableProperty] private string _allowedMethods = "GET, HEAD";
    [ObservableProperty] private string _allowedHeaders = "*";
    [ObservableProperty] private string _exposeHeaders = "ETag";
    [ObservableProperty] private int _maxAgeSeconds = 3600;

    public static EditableCorsRule FromModel(BucketCorsRuleItem m) => new()
    {
        Id = m.Id,
        AllowedOrigins = string.Join(", ", m.AllowedOrigins),
        AllowedMethods = string.Join(", ", m.AllowedMethods),
        AllowedHeaders = string.Join(", ", m.AllowedHeaders),
        ExposeHeaders = string.Join(", ", m.ExposeHeaders),
        MaxAgeSeconds = m.MaxAgeSeconds
    };

    public BucketCorsRuleItem ToModel() => new()
    {
        Id = Id.Trim(),
        // Never silently default empty AllowedOrigins to ["*"] (security hazard!)
        AllowedOrigins = SplitList(AllowedOrigins, []),
        // Uppercase HTTP methods for S3 compliance
        AllowedMethods = SplitList(AllowedMethods, []).Select(m => m.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList(),
        AllowedHeaders = SplitList(AllowedHeaders, []),
        ExposeHeaders = SplitList(ExposeHeaders, []),
        MaxAgeSeconds = Math.Max(0, MaxAgeSeconds)
    };

    private static IReadOnlyList<string> SplitList(string raw, string[] fallback)
    {
        var items = raw.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length > 0 ? items : fallback;
    }
}

public sealed partial class EditableLifecycleRule : ObservableObject
{
    public IReadOnlyList<string> AvailableStorageClasses => S3StorageClasses.All;

    [ObservableProperty] private string _id = "archive-rule";
    [ObservableProperty] private string _prefix = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private int _transitionDays;

    private string _transitionStorageClass = "GLACIER";
    public string TransitionStorageClass
    {
        get => _transitionStorageClass;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            SetProperty(ref _transitionStorageClass, value);
        }
    }

    [ObservableProperty] private int _expirationDays;
    [ObservableProperty] private int _noncurrentExpirationDays;
    [ObservableProperty] private int _abortMultipartDays = 7;
    [ObservableProperty] private bool _hasAdvancedFiltersOrActions;
    [ObservableProperty] private string _advancedSummary = string.Empty;

    public static EditableLifecycleRule FromModel(BucketLifecycleRuleItem m) => new()
    {
        Id = m.Id,
        Prefix = m.Prefix,
        IsEnabled = m.IsEnabled,
        TransitionDays = m.TransitionDays ?? 0,
        TransitionStorageClass = m.TransitionStorageClass,
        ExpirationDays = m.ExpirationDays ?? 0,
        NoncurrentExpirationDays = m.NoncurrentVersionExpirationDays ?? 0,
        AbortMultipartDays = m.AbortIncompleteMultipartDays ?? 0,
        HasAdvancedFiltersOrActions = m.HasAdvancedFiltersOrActions,
        AdvancedSummary = m.AdvancedSummary
    };

    public BucketLifecycleRuleItem ToModel() => new()
    {
        Id = Id.Trim(),
        Prefix = Prefix.Trim(),
        IsEnabled = IsEnabled,
        TransitionDays = TransitionDays > 0 ? TransitionDays : null,
        TransitionStorageClass = TransitionStorageClass,
        ExpirationDays = ExpirationDays > 0 ? ExpirationDays : null,
        NoncurrentVersionExpirationDays = NoncurrentExpirationDays > 0 ? NoncurrentExpirationDays : null,
        AbortIncompleteMultipartDays = AbortMultipartDays > 0 ? AbortMultipartDays : null,
        HasAdvancedFiltersOrActions = HasAdvancedFiltersOrActions,
        AdvancedSummary = AdvancedSummary
    };
}

public sealed partial class EditableTagRow : ObservableObject
{
    [ObservableProperty] private string _key = string.Empty;
    [ObservableProperty] private string _value = string.Empty;
}

public sealed record StorageClassMetricRow(string StorageClass, long ObjectCount, string TotalSizeDisplay);

public sealed partial class BucketPropertiesViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService? _dialogs;
    private CancellationTokenSource? _metricsCts;

    private bool _policyLoadFailed;
    private bool _pabLoadFailed;
    private bool _corsLoadFailed;
    private bool _lifecycleLoadFailed;
    private bool _tagsLoadFailed;

    public AccountProfile Account { get; }
    public string BucketName { get; }
    public string WindowTitle => $"Bucket Properties — [{Account.Alias}] {BucketName}";
    public IReadOnlyList<string> StorageClasses => S3StorageClasses.All;

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = "Loading bucket configuration...";

    // Tab 0: Policy
    [ObservableProperty] private TextDocument _policyDocument = new();

    // Tab 1: Block Public Access
    [ObservableProperty] private bool _blockPublicAcls;
    [ObservableProperty] private bool _ignorePublicAcls;
    [ObservableProperty] private bool _blockPublicPolicy;
    [ObservableProperty] private bool _restrictPublicBuckets;

    // Tab 2: CORS
    public ObservableCollection<EditableCorsRule> CorsRules { get; } = [];

    // Tab 3: Lifecycle
    public ObservableCollection<EditableLifecycleRule> LifecycleRules { get; } = [];

    // Tab 4: Static Website Hosting
    [ObservableProperty] private bool _websiteEnabled;
    [ObservableProperty] private string _websiteIndexDoc = "index.html";
    [ObservableProperty] private string _websiteErrorDoc = "error.html";
    [ObservableProperty] private string _websiteRedirectHost = string.Empty;
    [ObservableProperty] private string _websiteRedirectProtocol = "https";
    [ObservableProperty] private string _websiteEndpointUrl = string.Empty;

    // Tab 5: Logging, Acceleration & Versioning
    [ObservableProperty] private bool _loggingEnabled;
    [ObservableProperty] private string _loggingTargetBucket = string.Empty;
    [ObservableProperty] private string _loggingTargetPrefix = "logs/";
    [ObservableProperty] private bool _accelerationEnabled;
    [ObservableProperty] private bool _versioningEnabled;
    [ObservableProperty] private string _versioningStatusText = "Off";

    // Tab 6: Cost Tags
    public ObservableCollection<EditableTagRow> Tags { get; } = [];

    // Tab 7: Metrics & Cross-Account Config Clone
    [ObservableProperty] private string _metricsSummary = "Click 'Calculate Metrics' to scan all objects and storage classes in this bucket.";
    public ObservableCollection<StorageClassMetricRow> MetricsBreakdown { get; } = [];
    public ObservableCollection<AccountProfile> ConnectedAccounts { get; } = [];
    public ObservableCollection<string> CloneTargetBuckets { get; } = [];
    [ObservableProperty] private AccountProfile? _cloneTargetAccount;
    [ObservableProperty] private string? _cloneTargetBucket;
    [ObservableProperty] private bool _cloneCors = true;
    [ObservableProperty] private bool _cloneLifecycle = true;
    [ObservableProperty] private bool _cloneTags = true;
    [ObservableProperty] private bool _clonePublicAccessBlock = true;

    public event Action? CloseRequested;

    public BucketPropertiesViewModel(
        IMultiAccountConnectionPool pool,
        AccountProfile account,
        string bucketName,
        int initialTabIndex = 0,
        IDialogService? dialogs = null)
    {
        _pool = pool;
        _dialogs = dialogs;
        Account = account;
        BucketName = bucketName;
        _selectedTabIndex = Math.Clamp(initialTabIndex, 0, 7);

        foreach (var session in _pool.GetActiveSessions().Where(s => !s.Profile.IsLocalFileSystem).OrderBy(s => s.Profile.DisplayName))
        {
            ConnectedAccounts.Add(session.Profile);
        }

        CloneTargetAccount = ConnectedAccounts.FirstOrDefault(a => a.Id != account.Id) ?? ConnectedAccounts.FirstOrDefault();
    }

    partial void OnCloneTargetAccountChanged(AccountProfile? value) => _ = LoadCloneTargetBucketsAsync(value);

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            StatusMessage = $"Account '{Account.DisplayName}' is not connected.";
            return;
        }

        IsBusy = true;
        StatusMessage = $"Loading all settings for [{Account.Alias}] {BucketName}...";

        try
        {
            var policyTask = SafeCallWithStatusAsync(() => session.GetBucketPolicyAsync(BucketName), string.Empty);
            var pabTask = SafeCallWithStatusAsync(() => session.GetPublicAccessBlockAsync(BucketName), new BucketPublicAccessBlockConfig(false, false, false, false));
            var corsTask = SafeCallWithStatusAsync(() => session.GetBucketCorsAsync(BucketName), (IReadOnlyList<BucketCorsRuleItem>)[]);
            var lcTask = SafeCallWithStatusAsync(() => session.GetBucketLifecycleAsync(BucketName), (IReadOnlyList<BucketLifecycleRuleItem>)[]);
            var wsTask = SafeCallWithStatusAsync(() => session.GetBucketWebsiteAsync(BucketName), new BucketWebsiteConfig(false));
            var logTask = SafeCallWithStatusAsync(() => session.GetBucketLoggingAsync(BucketName), new BucketLoggingConfig(false));
            var tagsTask = SafeCallWithStatusAsync(() => session.GetBucketTagsAsync(BucketName), (IReadOnlyList<BucketTagEntry>)[]);
            var accTask = SafeCallWithStatusAsync(() => session.GetBucketAccelerationAsync(BucketName), false);
            var verTask = SafeCallWithStatusAsync(() => session.GetBucketVersioningAsync(BucketName), new BucketVersioningConfig(BucketVersioningStatus.Off));

            await Task.WhenAll(policyTask, pabTask, corsTask, lcTask, wsTask, logTask, tagsTask, accTask, verTask);

            var failedSections = new List<string>();

            var (rawPolicy, policyErr) = policyTask.Result;
            _policyLoadFailed = policyErr is not null;
            if (_policyLoadFailed) failedSections.Add("Policy");
            PolicyDocument = new TextDocument(PrettyFormatJsonOrRaw(rawPolicy));

            var (pab, pabErr) = pabTask.Result;
            _pabLoadFailed = pabErr is not null;
            if (_pabLoadFailed) failedSections.Add("Public Access Block");
            BlockPublicAcls = pab.BlockPublicAcls;
            IgnorePublicAcls = pab.IgnorePublicAcls;
            BlockPublicPolicy = pab.BlockPublicPolicy;
            RestrictPublicBuckets = pab.RestrictPublicBuckets;

            var (cors, corsErr) = corsTask.Result;
            _corsLoadFailed = corsErr is not null;
            if (_corsLoadFailed) failedSections.Add("CORS");
            CorsRules.Clear();
            foreach (var r in cors)
            {
                CorsRules.Add(EditableCorsRule.FromModel(r));
            }

            var (lc, lcErr) = lcTask.Result;
            _lifecycleLoadFailed = lcErr is not null;
            if (_lifecycleLoadFailed) failedSections.Add("Lifecycle");
            LifecycleRules.Clear();
            foreach (var r in lc)
            {
                LifecycleRules.Add(EditableLifecycleRule.FromModel(r));
            }

            var (ws, wsErr) = wsTask.Result;
            if (wsErr is not null) failedSections.Add("Website");
            WebsiteEnabled = ws.IsEnabled;
            WebsiteIndexDoc = ws.IndexDocumentSuffix;
            WebsiteErrorDoc = ws.ErrorDocumentKey;
            WebsiteRedirectHost = ws.RedirectAllRequestsToHostName;
            WebsiteRedirectProtocol = ws.RedirectAllProtocol;
            WebsiteEndpointUrl = ws.WebsiteEndpointUrl;

            var (log, logErr) = logTask.Result;
            if (logErr is not null) failedSections.Add("Logging");
            LoggingEnabled = log.IsEnabled;
            LoggingTargetBucket = log.TargetBucket;
            LoggingTargetPrefix = log.TargetPrefix;

            var (acc, accErr) = accTask.Result;
            if (accErr is not null) failedSections.Add("Acceleration");
            AccelerationEnabled = acc;

            var (ver, verErr) = verTask.Result;
            if (verErr is not null) failedSections.Add("Versioning");
            VersioningEnabled = ver.Status == BucketVersioningStatus.Enabled;
            VersioningStatusText = verErr is not null ? "Unavailable" : ver.Status.ToString();

            var (tags, tagsErr) = tagsTask.Result;
            _tagsLoadFailed = tagsErr is not null;
            if (_tagsLoadFailed) failedSections.Add("Tags");
            Tags.Clear();
            foreach (var t in tags)
            {
                Tags.Add(new EditableTagRow { Key = t.Key, Value = t.Value });
            }

            StatusMessage = failedSections.Count == 0
                ? $"Loaded properties for [{Account.Alias}] {BucketName}."
                : $"Loaded [{Account.Alias}] {BucketName} with warnings — failed to read: {string.Join(", ", failedSections)} (check IAM permissions or provider support before saving).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Policy Commands ---
    [RelayCommand]
    private void InsertPublicReadTemplate() => PolicyDocument = new TextDocument(BucketPolicyTemplates.PublicReadOnly(BucketName));

    [RelayCommand]
    private void InsertHttpsOnlyTemplate() => PolicyDocument = new TextDocument(BucketPolicyTemplates.EnforceHttpsOnly(BucketName));

    [RelayCommand]
    private void InsertCrossAccountTemplate() => PolicyDocument = new TextDocument(BucketPolicyTemplates.CrossAccountReadAccess(BucketName));

    [RelayCommand]
    private void FormatPolicyJson()
    {
        try
        {
            var text = PolicyDocument.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            using var doc = JsonDocument.Parse(text);
            PolicyDocument = new TextDocument(JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
            StatusMessage = "Policy JSON is valid and formatted.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Invalid JSON: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SavePolicyAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        var json = PolicyDocument.Text.Trim();
        if (string.IsNullOrEmpty(json))
        {
            await DeletePolicyAsync();
            return;
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Cannot save invalid JSON policy: {ex.Message}";
            return;
        }

        IsBusy = true;
        try
        {
            await session.PutBucketPolicyAsync(BucketName, json);
            StatusMessage = "Saved Bucket Policy successfully.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Bucket Policy failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeletePolicyAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        IsBusy = true;
        try
        {
            await session.DeleteBucketPolicyAsync(BucketName);
            PolicyDocument = new TextDocument(string.Empty);
            StatusMessage = "Deleted Bucket Policy.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Delete Bucket Policy failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Public Access Block ---
    [RelayCommand]
    private async Task SavePublicAccessBlockAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        if (_pabLoadFailed)
        {
            if (_dialogs is null)
            {
                StatusMessage = "Refused to overwrite Block Public Access because the current configuration failed to load.";
                return;
            }

            var confirmed = await _dialogs.ShowConfirmAsync(
                "Overwrite Unloaded Public Access Block?",
                $"Current Block Public Access settings for '{BucketName}' failed to load (possibly 403 or network error). Saving now could disable existing public access protections! Continue anyway?");
            if (!confirmed) return;
        }

        IsBusy = true;
        try
        {
            await session.PutPublicAccessBlockAsync(
                BucketName,
                new BucketPublicAccessBlockConfig(BlockPublicAcls, IgnorePublicAcls, BlockPublicPolicy, RestrictPublicBuckets));
            _pabLoadFailed = false;
            StatusMessage = "Saved Block Public Access settings.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Public Access Block failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- CORS ---
    [RelayCommand]
    private void AddCorsRule() => CorsRules.Add(new EditableCorsRule { Id = $"cors-{CorsRules.Count + 1}" });

    [RelayCommand]
    private void RemoveCorsRule(EditableCorsRule? rule)
    {
        if (rule is not null) CorsRules.Remove(rule);
    }

    [RelayCommand]
    private async Task SaveCorsAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        var models = CorsRules.Select(r => r.ToModel()).ToList();
        foreach (var rule in models)
        {
            if (rule.AllowedOrigins.Count == 0)
            {
                StatusMessage = $"CORS rule '{(string.IsNullOrEmpty(rule.Id) ? "(unnamed)" : rule.Id)}' must specify at least one Allowed Origin (e.g. https://app.example.com or *).";
                return;
            }

            if (rule.AllowedMethods.Count == 0)
            {
                StatusMessage = $"CORS rule '{(string.IsNullOrEmpty(rule.Id) ? "(unnamed)" : rule.Id)}' must specify at least one HTTP method (GET, PUT, POST, DELETE, HEAD).";
                return;
            }
        }

        if (_corsLoadFailed && models.Count == 0)
        {
            StatusMessage = "Refused to clear CORS configuration because existing CORS rules failed to load.";
            return;
        }

        IsBusy = true;
        try
        {
            await session.PutBucketCorsAsync(BucketName, models);
            _corsLoadFailed = false;
            StatusMessage = $"Saved {models.Count} CORS rule(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save CORS failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Lifecycle ---
    [RelayCommand]
    private void AddLifecycleRule() => LifecycleRules.Add(new EditableLifecycleRule { Id = $"lifecycle-{LifecycleRules.Count + 1}" });

    [RelayCommand]
    private void RemoveLifecycleRule(EditableLifecycleRule? rule)
    {
        if (rule is not null) LifecycleRules.Remove(rule);
    }

    [RelayCommand]
    private async Task SaveLifecycleAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        if (_lifecycleLoadFailed && LifecycleRules.Count == 0)
        {
            StatusMessage = "Refused to delete Lifecycle rules because existing rules failed to load.";
            return;
        }

        IsBusy = true;
        try
        {
            await session.PutBucketLifecycleAsync(BucketName, LifecycleRules.Select(r => r.ToModel()).ToList());
            _lifecycleLoadFailed = false;
            StatusMessage = $"Saved {LifecycleRules.Count} Lifecycle rule(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Lifecycle failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Static Website Hosting ---
    [RelayCommand]
    private async Task SaveWebsiteAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        IsBusy = true;
        try
        {
            await session.PutBucketWebsiteAsync(BucketName, new BucketWebsiteConfig(
                WebsiteEnabled, WebsiteIndexDoc, WebsiteErrorDoc, WebsiteRedirectHost, WebsiteRedirectProtocol, WebsiteEndpointUrl));
            if (WebsiteEnabled)
            {
                var refreshed = await session.GetBucketWebsiteAsync(BucketName);
                WebsiteEndpointUrl = refreshed.WebsiteEndpointUrl;
                StatusMessage = "Saved Static Website Hosting settings.";
            }
            else
            {
                WebsiteEndpointUrl = string.Empty;
                StatusMessage = "Disabled Static Website Hosting.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Website Hosting failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Logging / Acceleration / Versioning ---
    [RelayCommand]
    private async Task SaveLoggingAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        IsBusy = true;
        try
        {
            await session.PutBucketLoggingAsync(BucketName, new BucketLoggingConfig(LoggingEnabled, LoggingTargetBucket, LoggingTargetPrefix));
            StatusMessage = "Saved Server Access Logging configuration.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Logging failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAccelerationAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        IsBusy = true;
        try
        {
            await session.PutBucketAccelerationAsync(BucketName, AccelerationEnabled);
            StatusMessage = AccelerationEnabled ? "Enabled Transfer Acceleration." : "Suspended Transfer Acceleration.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Transfer Acceleration failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveVersioningAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        IsBusy = true;
        try
        {
            var status = VersioningEnabled ? BucketVersioningStatus.Enabled : BucketVersioningStatus.Suspended;
            await session.PutBucketVersioningAsync(BucketName, new BucketVersioningConfig(status));
            VersioningStatusText = status.ToString();
            StatusMessage = $"Updated Bucket Versioning to {status}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Versioning failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Tags ---
    [RelayCommand]
    private void AddTag() => Tags.Add(new EditableTagRow { Key = "Environment", Value = "Production" });

    [RelayCommand]
    private void RemoveTag(EditableTagRow? row)
    {
        if (row is not null) Tags.Remove(row);
    }

    [RelayCommand]
    private async Task SaveTagsAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        if (_tagsLoadFailed && Tags.Count == 0)
        {
            StatusMessage = "Refused to clear bucket tags because existing tags failed to load.";
            return;
        }

        IsBusy = true;
        try
        {
            var valid = Tags
                .Where(t => !string.IsNullOrWhiteSpace(t.Key))
                .Select(t => new BucketTagEntry(t.Key.Trim(), t.Value.Trim()))
                .ToList();
            await session.PutBucketTagsAsync(BucketName, valid);
            _tagsLoadFailed = false;
            StatusMessage = $"Saved {valid.Count} Cost Allocation Tag(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save Tags failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- Metrics & Cross-Account Config Clone ---
    [RelayCommand]
    private async Task CalculateMetricsAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null) return;

        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _metricsCts = currentCts;

        IsBusy = true;
        MetricsBreakdown.Clear();
        MetricsSummary = "Scanning bucket objects...";
        try
        {
            var summary = await session.CalculatePrefixMetricsAsync(BucketName, ct: currentCts.Token);
            if (!ReferenceEquals(_metricsCts, currentCts)) return;

            MetricsSummary = $"Total Objects: {summary.TotalObjects:N0}   |   Total Size: {S3PathHelper.FormatByteSize(summary.TotalSizeBytes)} ({summary.TotalSizeBytes:N0} bytes)";
            foreach (var (sc, size) in summary.SizeByStorageClass.OrderByDescending(kv => kv.Value))
            {
                MetricsBreakdown.Add(new StorageClassMetricRow(sc, summary.CountByStorageClass[sc], S3PathHelper.FormatByteSize(size)));
            }

            StatusMessage = "Bucket size & storage class metrics calculated.";
        }
        catch (OperationCanceledException)
        {
            MetricsSummary = "Bucket metrics scan cancelled.";
        }
        catch (Exception ex)
        {
            MetricsSummary = $"Metrics calculation failed: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_metricsCts, currentCts))
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task CloneConfigToTargetBucketAsync()
    {
        if (CloneTargetAccount is null || string.IsNullOrWhiteSpace(CloneTargetBucket))
        {
            StatusMessage = "Select a connected target account and bucket to clone configuration.";
            return;
        }

        var targetSession = _pool.GetSession(CloneTargetAccount.Id);
        if (targetSession is null)
        {
            StatusMessage = $"Target account '{CloneTargetAccount.DisplayName}' is disconnected.";
            return;
        }

        IsBusy = true;
        var clonedItems = new List<string>();
        var skippedItems = new List<string>();
        try
        {
            var dstBucket = CloneTargetBucket.Trim();
            if (CloneCors && !_corsLoadFailed && CorsRules.Count > 0)
            {
                var corsModels = CorsRules.Select(r => r.ToModel()).ToList();
                if (corsModels.All(r => r.AllowedOrigins.Count > 0 && r.AllowedMethods.Count > 0))
                {
                    await targetSession.PutBucketCorsAsync(dstBucket, corsModels);
                    clonedItems.Add("CORS");
                }
                else
                {
                    skippedItems.Add("CORS (invalid empty origins/methods)");
                }
            }

            if (CloneLifecycle && !_lifecycleLoadFailed && LifecycleRules.Count > 0)
            {
                await targetSession.PutBucketLifecycleAsync(dstBucket, LifecycleRules.Select(r => r.ToModel()).ToList());
                clonedItems.Add("Lifecycle");
            }

            if (CloneTags && !_tagsLoadFailed && Tags.Count > 0)
            {
                var valid = Tags.Where(t => !string.IsNullOrWhiteSpace(t.Key)).Select(t => new BucketTagEntry(t.Key.Trim(), t.Value.Trim())).ToList();
                if (valid.Count > 0)
                {
                    await targetSession.PutBucketTagsAsync(dstBucket, valid);
                    clonedItems.Add("Tags");
                }
            }

            if (ClonePublicAccessBlock)
            {
                if (_pabLoadFailed)
                {
                    // NEVER clone unloaded default all-false Public Access Block onto another bucket!
                    skippedItems.Add("Public Access Block (source failed to load)");
                }
                else
                {
                    await targetSession.PutPublicAccessBlockAsync(
                        dstBucket,
                        new BucketPublicAccessBlockConfig(BlockPublicAcls, IgnorePublicAcls, BlockPublicPolicy, RestrictPublicBuckets));
                    clonedItems.Add("Public Access Block");
                }
            }

            var skippedNote = skippedItems.Count > 0 ? $" (Skipped: {string.Join(", ", skippedItems)})" : string.Empty;
            StatusMessage = clonedItems.Count > 0
                ? $"Cloned [{string.Join(", ", clonedItems)}] -> [{CloneTargetAccount.Alias}] {dstBucket}!{skippedNote}"
                : $"Nothing cloned.{skippedNote}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Cross-account clone failed: {ex.Message}";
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
        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        _metricsCts = null;
    }

    private async Task LoadCloneTargetBucketsAsync(AccountProfile? account)
    {
        CloneTargetBuckets.Clear();
        if (account is null) return;
        var session = _pool.GetSession(account.Id);
        if (session is null) return;

        try
        {
            var buckets = await session.ListBucketsAsync();
            foreach (var b in buckets)
            {
                CloneTargetBuckets.Add(b.Name);
            }

            if (CloneTargetBuckets.Count > 0)
            {
                CloneTargetBucket = CloneTargetBuckets[0];
            }
        }
        catch
        {
            // Ignore
        }
    }

    private static async Task<(T Value, string? Error)> SafeCallWithStatusAsync<T>(Func<Task<T>> call, T fallback)
    {
        try
        {
            return (await call(), null);
        }
        catch (Exception ex)
        {
            return (fallback, ex.Message);
        }
    }

    private static string PrettyFormatJsonOrRaw(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                doc.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return raw;
        }
    }
}
