using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed record PresignedDispositionOption(PresignedResponseDisposition Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class WebUrlsDialogViewModel : ObservableObject
{
    private readonly IMultiAccountConnectionPool _pool;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IDialogService _dialogs;

    public AccountProfile Account { get; }
    public string BucketName { get; }
    public IReadOnlyList<string> Keys { get; }

    public IReadOnlyList<PresignedUrlMode> Modes { get; } =
    [
        PresignedUrlMode.PresignedGet,
        PresignedUrlMode.PresignedPut,
        PresignedUrlMode.PublicOrCustomDomain
    ];

    public IReadOnlyList<UrlOutputFormat> OutputFormats { get; } =
    [
        UrlOutputFormat.Plain,
        UrlOutputFormat.HtmlAnchor,
        UrlOutputFormat.Markdown,
        UrlOutputFormat.BBCode,
        UrlOutputFormat.Curl
    ];

    public IReadOnlyList<string> ExpiryUnits { get; } = ["Minutes", "Hours", "Days"];

    public IReadOnlyList<PresignedDispositionOption> DispositionOptions { get; } =
    [
        new(PresignedResponseDisposition.Inline, "Inline (View in Browser)"),
        new(PresignedResponseDisposition.Default, "Default (Object Headers)"),
        new(PresignedResponseDisposition.Attachment, "Attachment (Force Download)")
    ];

    [ObservableProperty] private PresignedUrlMode _selectedMode = PresignedUrlMode.PresignedGet;
    [ObservableProperty] private UrlOutputFormat _selectedFormat = UrlOutputFormat.Plain;
    [ObservableProperty] private int _expiryValue = 1;
    [ObservableProperty] private string _selectedExpiryUnit = "Hours";
    [ObservableProperty] private PresignedDispositionOption _selectedDisposition;
    [ObservableProperty] private string _customDomain = string.Empty;
    [ObservableProperty] private bool _useHttps = true;
    [ObservableProperty] private string _generatedOutput = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;

    public bool IsPresignedGetSelected => SelectedMode == PresignedUrlMode.PresignedGet;
    public int ExpiryMaximum => SelectedExpiryUnit switch
    {
        "Minutes" => 10_080, // 7 days max SigV4 presigned limit
        "Days" => 7,
        _ => 168
    };
    public string HeaderSummary => $"Generating URLs for {Keys.Count} object(s) in [{Account.Alias}] {BucketName}";
    public event Action? CloseRequested;

    public WebUrlsDialogViewModel(
        IMultiAccountConnectionPool pool,
        ISettingsRepository settingsRepository,
        IDialogService dialogs,
        AccountProfile account,
        string bucketName,
        IReadOnlyList<string> keys)
    {
        _pool = pool;
        _settingsRepository = settingsRepository;
        _dialogs = dialogs;
        Account = account;
        BucketName = bucketName;
        Keys = keys;
        _selectedDisposition = DispositionOptions[0];
    }

    public async Task InitializeAsync()
    {
        var rules = await _settingsRepository.LoadHeaderRulesAsync();
        var domainKey = HeaderRulesConfig.MakeBucketDomainKey(Account.Id, BucketName);
        if (rules.BucketCustomDomains.TryGetValue(domainKey, out var savedDomain))
        {
            CustomDomain = savedDomain;
        }

        Regenerate();
    }

    partial void OnSelectedModeChanged(PresignedUrlMode value)
    {
        OnPropertyChanged(nameof(IsPresignedGetSelected));
        Regenerate();
    }

    partial void OnSelectedFormatChanged(UrlOutputFormat value) => Regenerate();
    partial void OnExpiryValueChanged(int value) => Regenerate();
    partial void OnSelectedExpiryUnitChanged(string value)
    {
        OnPropertyChanged(nameof(ExpiryMaximum));
        if (ExpiryValue > ExpiryMaximum)
        {
            ExpiryValue = ExpiryMaximum;
            return;
        }

        Regenerate();
    }
    partial void OnSelectedDispositionChanged(PresignedDispositionOption value) => Regenerate();
    partial void OnCustomDomainChanged(string value) => Regenerate();
    partial void OnUseHttpsChanged(bool value) => Regenerate();

    [RelayCommand]
    public void Regenerate()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            GeneratedOutput = string.Empty;
            StatusText = $"Account '{Account.DisplayName}' is disconnected.";
            return;
        }

        var expiry = SelectedExpiryUnit switch
        {
            "Minutes" => TimeSpan.FromMinutes(Math.Clamp(ExpiryValue, 1, 10_080)),
            "Days" => TimeSpan.FromDays(Math.Clamp(ExpiryValue, 1, 7)),
            _ => TimeSpan.FromHours(Math.Clamp(ExpiryValue, 1, 168))
        };

        try
        {
            var lines = new List<string>(Keys.Count);
            var disposition = SelectedDisposition?.Value ?? PresignedResponseDisposition.Inline;
            foreach (var key in Keys)
            {
                var url = session.GeneratePresignedUrl(
                    BucketName,
                    key,
                    SelectedMode,
                    expiry,
                    customDomain: SelectedMode == PresignedUrlMode.PublicOrCustomDomain && !string.IsNullOrWhiteSpace(CustomDomain)
                        ? CustomDomain
                        : null,
                    useHttps: UseHttps,
                    responseDisposition: disposition);
                lines.Add(WebUrlFormatter.Format(key, url, SelectedFormat, SelectedMode));
            }

            GeneratedOutput = string.Join(Environment.NewLine, lines);
            var domainNote = SelectedMode != PresignedUrlMode.PublicOrCustomDomain && !string.IsNullOrWhiteSpace(CustomDomain)
                ? " (Custom Domain ignored in Presigned mode to preserve valid SigV4 Host signature.)"
                : string.Empty;
            StatusText = SelectedMode == PresignedUrlMode.PublicOrCustomDomain
                ? $"Generated {lines.Count} direct URL(s)."
                : $"Generated {lines.Count} signed URL(s) expiring at {DateTimeOffset.Now.Add(expiry):yyyy-MM-dd HH:mm}.{domainNote}";
        }
        catch (Exception ex)
        {
            StatusText = $"URL generation error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveCustomDomainAsync()
    {
        var rules = await _settingsRepository.LoadHeaderRulesAsync();
        var updatedDomains = new Dictionary<string, string>(rules.BucketCustomDomains);
        var key = HeaderRulesConfig.MakeBucketDomainKey(Account.Id, BucketName);
        if (string.IsNullOrWhiteSpace(CustomDomain))
        {
            updatedDomains.Remove(key);
        }
        else
        {
            updatedDomains[key] = CustomDomain.Trim();
        }

        await _settingsRepository.SaveHeaderRulesAsync(rules with { BucketCustomDomains = updatedDomains });
        StatusText = $"Remembered custom domain for [{Account.Alias}] {BucketName}.";
    }

    [RelayCommand]
    private async Task CopyAllAsync()
    {
        if (!string.IsNullOrEmpty(GeneratedOutput))
        {
            await _dialogs.CopyTextToClipboardAsync(GeneratedOutput);
            StatusText = $"Copied {Keys.Count} URL(s) to clipboard!";
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();
}

public sealed partial class StorageClassAndGlacierViewModel : ObservableObject
{
    private readonly IMultiAccountConnectionPool _pool;

    public AccountProfile Account { get; }
    public string BucketName { get; }
    public IReadOnlyList<string> Keys { get; }
    public IReadOnlyList<string> StorageClasses => S3StorageClasses.All;
    public IReadOnlyList<GlacierRestoreTier> RestoreTiers { get; } =
    [
        GlacierRestoreTier.Standard,
        GlacierRestoreTier.Bulk,
        GlacierRestoreTier.Expedited
    ];

    public string HeaderSummary => $"Selected {Keys.Count} object(s) in [{Account.Alias}] {BucketName}";

    [ObservableProperty] private string _targetStorageClass = "STANDARD_IA";
    [ObservableProperty] private GlacierRestoreTier _selectedTier = GlacierRestoreTier.Standard;
    [ObservableProperty] private int _restoreDays = 7;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Choose a Storage Class to transition objects or initiate a Glacier / Deep Archive Restore.";

    public event Action? CloseRequested;

    public StorageClassAndGlacierViewModel(
        IMultiAccountConnectionPool pool,
        AccountProfile account,
        string bucketName,
        IReadOnlyList<string> keys)
    {
        _pool = pool;
        Account = account;
        BucketName = bucketName;
        Keys = keys;
    }

    [RelayCommand]
    private async Task ApplyStorageClassAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            StatusText = "Account is disconnected.";
            return;
        }

        IsBusy = true;
        var updated = 0;
        try
        {
            foreach (var key in Keys)
            {
                var head = await session.GetObjectMetadataAsync(new ObjectAddress(Account.Id, BucketName, key));
                await session.UpdateObjectHeadersAndStorageClassAsync(new ObjectHeadersUpdateRequest
                {
                    BucketName = BucketName,
                    Key = key,
                    StorageClass = TargetStorageClass,
                    ContentType = head.ContentType,
                    CacheControl = head.CacheControl,
                    ContentDisposition = head.ContentDisposition,
                    ContentEncoding = head.ContentEncoding,
                    UserMetadata = head.UserMetadata
                });
                updated++;
                StatusText = $"Updated Storage Class ({updated}/{Keys.Count}) -> {TargetStorageClass}...";
            }

            StatusText = $"Changed Storage Class of {updated} object(s) to {TargetStorageClass}.";
        }
        catch (Exception ex)
        {
            StatusText = $"Updated {updated}, then failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InitiateGlacierRestoreAsync()
    {
        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            StatusText = "Account is disconnected.";
            return;
        }

        IsBusy = true;
        var initiated = 0;
        try
        {
            foreach (var key in Keys)
            {
                await session.RestoreGlacierObjectAsync(new GlacierRestoreRequest(
                    BucketName,
                    key,
                    VersionId: null,
                    Days: Math.Clamp(RestoreDays, 1, 365),
                    Tier: SelectedTier));
                initiated++;
                StatusText = $"Initiated Glacier restore ({initiated}/{Keys.Count})...";
            }

            StatusText = $"Initiated Glacier/Deep Archive restore for {initiated} object(s) ({SelectedTier}, {RestoreDays} day(s)).";
        }
        catch (Exception ex)
        {
            StatusText = $"Initiated {initiated}, then failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();
}

public sealed partial class EditableHeaderRuleRow : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    [ObservableProperty] private string _pattern = "*";
    [ObservableProperty] private string _bucketFilter = string.Empty;
    [ObservableProperty] private string _headerName = "Cache-Control";
    [ObservableProperty] private string _headerValue = "public, max-age=86400";
    [ObservableProperty] private bool _isEnabled = true;

    public static EditableHeaderRuleRow FromModel(DefaultHeaderRule m) => new()
    {
        Id = m.Id,
        Pattern = m.Pattern,
        BucketFilter = m.BucketFilter,
        HeaderName = m.HeaderName,
        HeaderValue = m.HeaderValue,
        IsEnabled = m.IsEnabled
    };

    public DefaultHeaderRule ToModel() => new()
    {
        Id = Id,
        Pattern = Pattern.Trim(),
        BucketFilter = BucketFilter.Trim(),
        HeaderName = HeaderName.Trim(),
        HeaderValue = HeaderValue.Trim(),
        IsEnabled = IsEnabled
    };
}

public sealed partial class EditableMimeRow : ObservableObject
{
    [ObservableProperty] private string _extension = ".avif";
    [ObservableProperty] private string _contentType = "image/avif";
}

public sealed partial class DefaultHeadersDialogViewModel : ObservableObject
{
    private readonly HeaderRulesConfig _original;

    public ObservableCollection<EditableHeaderRuleRow> HeaderRules { get; } = [];
    public ObservableCollection<EditableMimeRow> CustomMimes { get; } = [];

    public HeaderRulesConfig? Result { get; private set; }
    public event Action<bool>? CloseRequested;

    public DefaultHeadersDialogViewModel(HeaderRulesConfig current)
    {
        _original = current;
        foreach (var r in current.DefaultHeaders)
        {
            HeaderRules.Add(EditableHeaderRuleRow.FromModel(r));
        }

        foreach (var m in current.CustomMimeTypes)
        {
            CustomMimes.Add(new EditableMimeRow { Extension = m.Extension, ContentType = m.ContentType });
        }
    }

    [RelayCommand]
    private void AddHeaderRule() => HeaderRules.Add(new EditableHeaderRuleRow());

    [RelayCommand]
    private void RemoveHeaderRule(EditableHeaderRuleRow? row)
    {
        if (row is not null) HeaderRules.Remove(row);
    }

    [RelayCommand]
    private void AddMimeMapping() => CustomMimes.Add(new EditableMimeRow());

    [RelayCommand]
    private void RemoveMimeMapping(EditableMimeRow? row)
    {
        if (row is not null) CustomMimes.Remove(row);
    }

    [RelayCommand]
    private void Save()
    {
        Result = _original with
        {
            DefaultHeaders = HeaderRules
                .Where(r => !string.IsNullOrWhiteSpace(r.HeaderName))
                .Select(r => r.ToModel())
                .ToList(),
            CustomMimeTypes = CustomMimes
                .Where(m => !string.IsNullOrWhiteSpace(m.Extension) && !string.IsNullOrWhiteSpace(m.ContentType))
                .Select(m => new CustomMimeMapping(m.Extension.Trim(), m.ContentType.Trim()))
                .ToList()
        };
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);
}
