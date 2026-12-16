using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Desk.Core.Models;

namespace S3Desk.App.ViewModels;

public sealed partial class AccountNodeViewModel : ObservableObject
{
    private readonly List<BucketNodeViewModel> _allBuckets = [];
    private IBrush _accentBrush;

    [ObservableProperty] private AccountProfile _profile;
    [ObservableProperty] private AccountConnectionState _connectionState = AccountConnectionState.Disconnected;
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private bool _isHiddenSectionExpanded;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;

    public ObservableCollection<BucketNodeViewModel> Buckets { get; } = [];
    public ObservableCollection<BucketNodeViewModel> HiddenBuckets { get; } = [];
    public IReadOnlyList<BucketNodeViewModel> AllBuckets => _allBuckets;

    public AccountNodeViewModel(AccountProfile profile)
    {
        _profile = profile;
        _accentBrush = ParseBrush(profile.AccentColorHex, "#FF9900");
    }

    private static readonly IBrush ConnectedStatusBrush = new SolidColorBrush(Color.Parse("#52C98A"));
    private static readonly IBrush ConnectingStatusBrush = new SolidColorBrush(Color.Parse("#E5B567"));
    private static readonly IBrush FaultedStatusBrush = new SolidColorBrush(Color.Parse("#E06C75"));
    private static readonly IBrush DisconnectedStatusBrush = new SolidColorBrush(Color.Parse("#7E889B"));

    public string ProviderBadge => ProviderPresets.Get(Profile.ProviderType).ShortBadge;
    public IBrush AccentBrush => _accentBrush;

    public IBrush StatusBrush => ConnectionState switch
    {
        AccountConnectionState.Connected => ConnectedStatusBrush,
        AccountConnectionState.Connecting => ConnectingStatusBrush,
        AccountConnectionState.Faulted => FaultedStatusBrush,
        _ => DisconnectedStatusBrush
    };

    public int HiddenBucketCount => _allBuckets.Count(b => b.IsHidden);
    public bool HasHiddenBuckets => HiddenBuckets.Count > 0;

    public string HiddenSectionHeader => IsHiddenSectionExpanded
        ? $"▾ 🙈 Hidden Buckets ({HiddenBuckets.Count})"
        : $"▸ 🙈 Hidden Buckets ({HiddenBuckets.Count})";

    public string StatusText => ConnectionState switch
    {
        AccountConnectionState.Connected when HiddenBucketCount > 0 =>
            $"Connected ({_allBuckets.Count - HiddenBucketCount} • {HiddenBucketCount} hidden)",
        AccountConnectionState.Connected => $"Connected ({_allBuckets.Count})",
        AccountConnectionState.Connecting => "Connecting...",
        AccountConnectionState.Faulted => "Error",
        _ => "Disconnected"
    };

    public bool IsConnected => ConnectionState == AccountConnectionState.Connected;

    [RelayCommand]
    private void ToggleHiddenSection() => IsHiddenSectionExpanded = !IsHiddenSectionExpanded;

    public void SetBuckets(IEnumerable<BucketItem> items, string? filterText = null)
    {
        var hiddenSet = Profile.HiddenBuckets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _allBuckets.Clear();
        foreach (var item in items)
        {
            var node = new BucketNodeViewModel(this, item)
            {
                IsHidden = hiddenSet.Contains(item.Name)
            };
            _allBuckets.Add(node);
        }

        ApplyFilter(filterText);
    }

    public void ClearBuckets()
    {
        _allBuckets.Clear();
        Buckets.Clear();
        HiddenBuckets.Clear();
        IsHiddenSectionExpanded = false;
        NotifyBucketsUpdated();
    }

    public void ApplyFilter(string? filterText)
    {
        var hiddenSet = Profile.HiddenBuckets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var query = (filterText ?? string.Empty).Trim();

        Buckets.Clear();
        HiddenBuckets.Clear();
        foreach (var bucket in _allBuckets)
        {
            bucket.IsHidden = hiddenSet.Contains(bucket.Bucket.Name);

            if (!string.IsNullOrEmpty(query) &&
                !bucket.Bucket.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !Profile.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (bucket.IsHidden)
            {
                HiddenBuckets.Add(bucket);
            }
            else
            {
                Buckets.Add(bucket);
            }
        }

        if (HiddenBuckets.Count == 0)
        {
            IsHiddenSectionExpanded = false;
        }
        else if (!string.IsNullOrEmpty(query) && Buckets.Count == 0)
        {
            IsHiddenSectionExpanded = true;
        }

        NotifyBucketsUpdated();
    }

    partial void OnProfileChanged(AccountProfile value)
    {
        _accentBrush = ParseBrush(value.AccentColorHex, "#FF9900");
        OnPropertyChanged(nameof(ProviderBadge));
        OnPropertyChanged(nameof(AccentBrush));
    }

    partial void OnConnectionStateChanged(AccountConnectionState value)
    {
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsConnected));
    }

    partial void OnIsHiddenSectionExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(HiddenSectionHeader));
    }

    public void NotifyBucketsUpdated()
    {
        OnPropertyChanged(nameof(HiddenBucketCount));
        OnPropertyChanged(nameof(HasHiddenBuckets));
        OnPropertyChanged(nameof(HiddenSectionHeader));
        OnPropertyChanged(nameof(StatusText));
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

public sealed partial class BucketNodeViewModel : ObservableObject
{
    private static readonly IBrush ActiveBackgroundBrush = new SolidColorBrush(Color.Parse("#2B5B8DEF"));
    private static readonly IBrush OpenBackgroundBrush = new SolidColorBrush(Color.Parse("#185B8DEF"));
    private static readonly IBrush OpenBorderBrush = new SolidColorBrush(Color.Parse("#4D74ABF7"));

    public AccountNodeViewModel Account { get; }
    public BucketItem Bucket { get; }

    [ObservableProperty] private bool _isHidden;
    [ObservableProperty] private bool _isActiveFocus;
    [ObservableProperty] private bool _isOpenInLeftPane;
    [ObservableProperty] private bool _isOpenInRightPane;

    public BucketNodeViewModel(AccountNodeViewModel account, BucketItem bucket)
    {
        Account = account;
        Bucket = bucket;
    }

    public string DisplayName => Bucket.IsExternal
        ? string.IsNullOrEmpty(Bucket.ExternalPrefix)
            ? $"{Bucket.Name} [External]"
            : $"{Bucket.Name}/{Bucket.ExternalPrefix.TrimEnd('/')} [External]"
        : Bucket.Name;

    public string Subtitle => Bucket.IsRequesterPays ? "Requester Pays" : (Bucket.Region ?? string.Empty);
    public string IconGlyph => IsHidden ? "🙈" : Bucket.IsExternal ? "🔗" : "🪣";

    public double RowOpacity => IsHidden ? 0.72 : 1.0;

    public IBrush RowBackground => IsActiveFocus
        ? ActiveBackgroundBrush
        : (IsOpenInLeftPane || IsOpenInRightPane)
            ? OpenBackgroundBrush
            : Brushes.Transparent;

    public IBrush RowBorderBrush => IsActiveFocus
        ? Account.AccentBrush
        : (IsOpenInLeftPane || IsOpenInRightPane)
            ? OpenBorderBrush
            : Brushes.Transparent;

    public double FocusIndicatorOpacity => IsActiveFocus
        ? 1.0
        : (IsOpenInLeftPane || IsOpenInRightPane)
            ? 0.4
            : 0.0;

    public FontWeight NameFontWeight => IsActiveFocus
        ? FontWeight.Bold
        : (IsOpenInLeftPane || IsOpenInRightPane)
            ? FontWeight.SemiBold
            : FontWeight.Normal;

    public bool HasActivePaneBadge => IsOpenInLeftPane || IsOpenInRightPane;

    public string ActivePaneBadgeText => (IsOpenInLeftPane, IsOpenInRightPane) switch
    {
        (true, true) => "L•R",
        (true, false) => "L",
        (false, true) => "R",
        _ => string.Empty
    };

    partial void OnIsHiddenChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(IconGlyph));
        OnPropertyChanged(nameof(RowOpacity));
    }

    partial void OnIsActiveFocusChanged(bool value) => NotifyVisualStateChanged();
    partial void OnIsOpenInLeftPaneChanged(bool value) => NotifyVisualStateChanged();
    partial void OnIsOpenInRightPaneChanged(bool value) => NotifyVisualStateChanged();

    private void NotifyVisualStateChanged()
    {
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(RowBorderBrush));
        OnPropertyChanged(nameof(FocusIndicatorOpacity));
        OnPropertyChanged(nameof(NameFontWeight));
        OnPropertyChanged(nameof(HasActivePaneBadge));
        OnPropertyChanged(nameof(ActivePaneBadgeText));
    }
}
