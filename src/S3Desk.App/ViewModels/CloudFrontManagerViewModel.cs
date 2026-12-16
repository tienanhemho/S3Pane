using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Desk.App.Services;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;

namespace S3Desk.App.ViewModels;

public sealed class CloudFrontDistributionRow(CloudFrontDistributionSummary summary)
{
    public CloudFrontDistributionSummary Summary { get; } = summary;
    public string Id => Summary.Id;
    public string DomainName => Summary.DomainName;
    public string Status => Summary.Status;
    public string EnabledText => Summary.Enabled ? "Enabled" : "Disabled";
    public string OriginsDisplay => string.Join(", ", Summary.Origins);
    public string AliasesDisplay => Summary.Aliases.Count > 0 ? string.Join(", ", Summary.Aliases) : "—";
    public string Comment => Summary.Comment;
}

public sealed class CloudFrontInvalidationRow(CloudFrontInvalidationSummary summary)
{
    public CloudFrontInvalidationSummary Summary { get; } = summary;
    public string Id => Summary.Id;
    public string Status => Summary.Status;
    public string CreatedDisplay => Summary.CreateTimeUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
}

public sealed partial class CloudFrontManagerViewModel : ObservableObject, IDisposable
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ICloudFrontService _cloudFront;
    private readonly IDialogService _dialogs;

    private bool _isInitialized;
    private CancellationTokenSource? _loadDistCts;
    private CancellationTokenSource? _loadInvCts;

    public ObservableCollection<AccountProfile> AwsAccounts { get; } = [];
    public ObservableCollection<CloudFrontDistributionRow> Distributions { get; } = [];
    public ObservableCollection<CloudFrontInvalidationRow> Invalidations { get; } = [];

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private AccountProfile? _selectedAccount;
    [ObservableProperty] private CloudFrontDistributionRow? _selectedDistribution;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Select an AWS account to manage CloudFront distributions and batch cache invalidations.";

    // Create Distribution form
    [ObservableProperty] private string _newOriginDomain = string.Empty;
    [ObservableProperty] private string _newComment = string.Empty;
    [ObservableProperty] private string _newDefaultRootObject = "index.html";
    [ObservableProperty] private string _newAliases = string.Empty;
    [ObservableProperty] private string _newAcmCertificateArn = string.Empty;
    [ObservableProperty] private string _newOacId = string.Empty;
    [ObservableProperty] private bool _newRedirectHttps = true;

    // Batch Cache Invalidation form
    [ObservableProperty] private string _invalidationPathsText = "/*";

    public event Action? CloseRequested;

    public CloudFrontManagerViewModel(
        IMultiAccountConnectionPool pool,
        ICloudFrontService cloudFront,
        IDialogService dialogs,
        AccountProfile? preferredAccount = null,
        string? preferredBucket = null,
        IReadOnlyList<string>? initialInvalidationPaths = null,
        int initialTabIndex = 0)
    {
        _pool = pool;
        _cloudFront = cloudFront;
        _dialogs = dialogs;
        _selectedTabIndex = Math.Clamp(initialTabIndex, 0, 1);

        // Strictly filter to authenticated native AWS S3 accounts so non-AWS credentials are never sent to AWS CloudFront
        var active = _pool.GetActiveSessions()
            .Select(s => s.Profile)
            .Where(a => a.ProviderType == StorageProviderType.AwsS3 && a.AuthMode != AccountAuthMode.Anonymous)
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var acc in active)
        {
            AwsAccounts.Add(acc);
        }

        SelectedAccount = preferredAccount is not null
            ? AwsAccounts.FirstOrDefault(a => a.Id == preferredAccount.Id) ?? AwsAccounts.FirstOrDefault()
            : AwsAccounts.FirstOrDefault();

        if (SelectedAccount is null)
        {
            StatusText = "No authenticated Amazon AWS S3 accounts are connected. CloudFront only supports native AWS accounts.";
        }

        if (!string.IsNullOrWhiteSpace(preferredBucket) && SelectedAccount is not null)
        {
            NewOriginDomain = CloudFrontPathHelper.BuildS3OriginDomain(preferredBucket, SelectedAccount.Region);
            NewComment = $"CDN for {preferredBucket}";
        }

        if (initialInvalidationPaths is { Count: > 0 })
        {
            var normalized = CloudFrontPathHelper.NormalizeInvalidationPaths(initialInvalidationPaths);
            InvalidationPathsText = string.Join(Environment.NewLine, normalized);
        }

        _isInitialized = true;
    }

    partial void OnSelectedAccountChanged(AccountProfile? value)
    {
        if (_isInitialized)
        {
            _ = LoadDistributionsAsync();
        }
    }

    partial void OnSelectedDistributionChanged(CloudFrontDistributionRow? value)
    {
        if (_isInitialized)
        {
            _ = LoadInvalidationsAsync();
        }
    }

    [RelayCommand]
    public async Task LoadDistributionsAsync()
    {
        _loadDistCts?.Cancel();
        _loadDistCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _loadDistCts = currentCts;

        _loadInvCts?.Cancel();
        Distributions.Clear();
        Invalidations.Clear();

        var account = SelectedAccount;
        if (account is null)
        {
            StatusText = "Connect an authenticated Amazon AWS S3 account first to manage CloudFront.";
            return;
        }

        IsBusy = true;
        StatusText = $"Loading CloudFront distributions for [{account.Alias}]...";
        try
        {
            var items = await _cloudFront.ListDistributionsAsync(account, currentCts.Token);
            if (!ReferenceEquals(_loadDistCts, currentCts) || SelectedAccount?.Id != account.Id)
            {
                return;
            }

            foreach (var d in items)
            {
                Distributions.Add(new CloudFrontDistributionRow(d));
            }

            SelectedDistribution = Distributions.FirstOrDefault();
            StatusText = $"Loaded {Distributions.Count} CloudFront distribution(s).";
        }
        catch (OperationCanceledException)
        {
            // Superseded by account switch or window close
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadDistCts, currentCts))
            {
                StatusText = $"CloudFront error: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadDistCts, currentCts))
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task CreateDistributionAsync()
    {
        var account = SelectedAccount;
        if (account is null) return;
        if (string.IsNullOrWhiteSpace(NewOriginDomain))
        {
            StatusText = "Origin domain name is required (e.g. my-bucket.s3.us-east-1.amazonaws.com).";
            return;
        }

        var aliases = NewAliases
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var acmArn = string.IsNullOrWhiteSpace(NewAcmCertificateArn) ? null : NewAcmCertificateArn.Trim();
        if (aliases.Count > 0 && string.IsNullOrEmpty(acmArn))
        {
            StatusText = "An ACM Certificate ARN (in us-east-1) is required when configuring custom CNAME aliases.";
            return;
        }

        IsBusy = true;
        try
        {
            var created = await _cloudFront.CreateS3DistributionAsync(account, new CreateCloudFrontDistributionRequest
            {
                OriginDomainName = NewOriginDomain.Trim(),
                Comment = NewComment.Trim(),
                DefaultRootObject = NewDefaultRootObject.Trim(),
                Aliases = aliases,
                AcmCertificateArn = acmArn,
                RedirectHttpToHttps = NewRedirectHttps,
                OriginAccessControlId = string.IsNullOrWhiteSpace(NewOacId) ? null : NewOacId.Trim()
            });

            Distributions.Insert(0, new CloudFrontDistributionRow(created));
            SelectedDistribution = Distributions[0];
            StatusText = $"Created CloudFront distribution '{created.Id}' ({created.DomainName}). Deployment in progress...";
        }
        catch (Exception ex)
        {
            StatusText = $"Create distribution failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedEnabledAsync()
    {
        var account = SelectedAccount;
        var dist = SelectedDistribution;
        if (account is null || dist is null) return;

        IsBusy = true;
        try
        {
            var targetState = !dist.Summary.Enabled;
            await _cloudFront.SetDistributionEnabledAsync(account, dist.Id, targetState);
            StatusText = $"{(targetState ? "Enabled" : "Disabled")} distribution '{dist.Id}'.";
            await LoadDistributionsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Toggle enabled failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedDistributionAsync()
    {
        var account = SelectedAccount;
        var dist = SelectedDistribution;
        if (account is null || dist is null) return;

        var confirmed = await _dialogs.ShowConfirmAsync(
            "Delete CloudFront Distribution",
            $"Delete distribution '{dist.Id}' ({dist.DomainName})? Distribution must already be disabled and deployed.");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await _cloudFront.DeleteDistributionAsync(account, dist.Id);
            StatusText = $"Deleted distribution '{dist.Id}'.";
            await LoadDistributionsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Delete distribution failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyDistributionDomainAsync()
    {
        if (SelectedDistribution is not null)
        {
            await _dialogs.CopyTextToClipboardAsync($"https://{SelectedDistribution.DomainName}");
            StatusText = $"Copied https://{SelectedDistribution.DomainName}";
        }
    }

    [RelayCommand]
    private async Task LoadInvalidationsAsync()
    {
        _loadInvCts?.Cancel();
        _loadInvCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _loadInvCts = currentCts;

        Invalidations.Clear();
        var account = SelectedAccount;
        var dist = SelectedDistribution;
        if (account is null || dist is null) return;

        try
        {
            var list = await _cloudFront.ListInvalidationsAsync(account, dist.Id, currentCts.Token);
            if (!ReferenceEquals(_loadInvCts, currentCts) || SelectedDistribution?.Id != dist.Id)
            {
                return;
            }

            foreach (var inv in list)
            {
                Invalidations.Add(new CloudFrontInvalidationRow(inv));
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by distribution switch or close
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadInvCts, currentCts))
            {
                StatusText = $"Failed to list invalidations for '{dist.Id}': {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private async Task CreateBatchInvalidationAsync()
    {
        var account = SelectedAccount;
        var dist = SelectedDistribution;
        if (account is null || dist is null)
        {
            StatusText = "Select a distribution first.";
            return;
        }

        var rawLines = InvalidationPathsText
            .Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var normalized = CloudFrontPathHelper.NormalizeInvalidationPaths(rawLines);
        if (normalized.Count == 0)
        {
            StatusText = "Enter one or more paths to invalidate (e.g. /* or /assets/*).";
            return;
        }

        IsBusy = true;
        try
        {
            // NormalizeInvalidationPaths is idempotent; AWS service auto-splits >3000 paths or >15 wildcards
            var created = await _cloudFront.CreateInvalidationAsync(account, dist.Id, normalized);
            Invalidations.Insert(0, new CloudFrontInvalidationRow(created));
            StatusText = $"Created Invalidation '{created.Id}' for {normalized.Count} path(s) on '{dist.Id}'!";
        }
        catch (Exception ex)
        {
            StatusText = $"Invalidation failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SetInvalidateAllWildcard() => InvalidationPathsText = "/*";

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    public void Dispose()
    {
        _loadDistCts?.Cancel();
        _loadDistCts?.Dispose();
        _loadDistCts = null;
        _loadInvCts?.Cancel();
        _loadInvCts?.Dispose();
        _loadInvCts = null;
    }
}
