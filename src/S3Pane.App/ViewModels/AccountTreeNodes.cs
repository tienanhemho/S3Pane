using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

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
    [ObservableProperty] private int _openTabCount;
    [ObservableProperty] private bool _hasActiveFocusTab;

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
    private static readonly IBrush BackgroundOpenBadgeBrush = new SolidColorBrush(Color.Parse("#3A4C6B"));
    private static readonly IBrush BrightBadgeForegroundBrush = new SolidColorBrush(Color.Parse("#EEF2F8"));
    private static readonly IBrush MutedBadgeForegroundBrush = new SolidColorBrush(Color.Parse("#DCE6F7"));

    public string ProviderBadge => ProviderPresets.Get(Profile.ProviderType).ShortBadge;
    public bool IsLocalAccount => Profile.IsLocalFileSystem;
    public bool IsCloudAccount => !Profile.IsLocalFileSystem;
    public IBrush AccentBrush => _accentBrush;

    public bool HasOpenTabs => OpenTabCount > 0;

    public string OpenTabsBadgeText => OpenTabCount <= 0
        ? string.Empty
        : HasActiveFocusTab
            ? (OpenTabCount == 1 ? "● 1 tab" : $"● {OpenTabCount} tabs")
            : (OpenTabCount == 1 ? "1 tab" : $"{OpenTabCount} tabs");

    public IBrush OpenTabsBadgeBackground => HasActiveFocusTab ? AccentBrush : BackgroundOpenBadgeBrush;
    public IBrush OpenTabsBadgeForeground => HasActiveFocusTab ? BrightBadgeForegroundBrush : MutedBadgeForegroundBrush;
    public double AccountFocusStripeOpacity => HasActiveFocusTab ? 1.0 : HasOpenTabs ? 0.45 : 0.0;

    public string OpenTabsBadgeToolTip => HasActiveFocusTab
        ? $"Active bucket tab belongs to this account ({OpenTabCount} open tab(s))"
        : $"{OpenTabCount} open bucket tab(s) in background";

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

    public string StatusText => IsLocalAccount
        ? (ConnectionState == AccountConnectionState.Connected
            ? $"Local Drives ({_allBuckets.Count})"
            : "Local File System")
        : ConnectionState switch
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
        OnPropertyChanged(nameof(IsLocalAccount));
        OnPropertyChanged(nameof(IsCloudAccount));
        OnPropertyChanged(nameof(AccentBrush));
        OnPropertyChanged(nameof(OpenTabsBadgeBackground));
        foreach (var bucket in _allBuckets)
        {
            bucket.NotifyAccountAccentChanged();
        }
    }

    partial void OnOpenTabCountChanged(int value) => NotifyOpenTabsChanged();
    partial void OnHasActiveFocusTabChanged(bool value) => NotifyOpenTabsChanged();

    private void NotifyOpenTabsChanged()
    {
        OnPropertyChanged(nameof(HasOpenTabs));
        OnPropertyChanged(nameof(OpenTabsBadgeText));
        OnPropertyChanged(nameof(OpenTabsBadgeBackground));
        OnPropertyChanged(nameof(OpenTabsBadgeForeground));
        OnPropertyChanged(nameof(AccountFocusStripeOpacity));
        OnPropertyChanged(nameof(OpenTabsBadgeToolTip));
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
    private static readonly IBrush OpenBackgroundBrush = new SolidColorBrush(Color.Parse("#155B8DEF"));
    private static readonly IBrush OpenBorderBrush = new SolidColorBrush(Color.Parse("#4D74ABF7"));
    private static readonly IBrush BackgroundOpenBadgeBrush = new SolidColorBrush(Color.Parse("#3A4C6B"));
    private static readonly IBrush BrightBadgeForegroundBrush = new SolidColorBrush(Color.Parse("#EEF2F8"));
    private static readonly IBrush MutedBadgeForegroundBrush = new SolidColorBrush(Color.Parse("#DCE6F7"));

    public AccountNodeViewModel Account { get; }
    public BucketItem Bucket { get; }

    [ObservableProperty] private bool _isHidden;
    [ObservableProperty] private bool _isActiveFocus;
    [ObservableProperty] private bool _isOpenInLeftPane;
    [ObservableProperty] private bool _isOpenInRightPane;
    [ObservableProperty] private int _openTabCount;

    public BucketNodeViewModel(AccountNodeViewModel account, BucketItem bucket)
    {
        Account = account;
        Bucket = bucket;
    }

    public bool IsLocalDrive => Account.IsLocalAccount;
    public bool IsCloudBucket => !Account.IsLocalAccount;

    public string DisplayName
    {
        get
        {
            if (IsLocalDrive)
            {
                var rootLabel = LocalFileSystemPathHelper.GetRootDirectoryPath(Bucket.Name);
                return string.IsNullOrWhiteSpace(Bucket.Region)
                    ? rootLabel
                    : $"{rootLabel}  ({Bucket.Region})";
            }

            return Bucket.IsExternal
                ? string.IsNullOrEmpty(Bucket.ExternalPrefix)
                    ? $"{Bucket.Name} [External]"
                    : $"{Bucket.Name}/{Bucket.ExternalPrefix.TrimEnd('/')} [External]"
                : Bucket.Name;
        }
    }

    public string Subtitle => Bucket.IsRequesterPays ? "Requester Pays" : (Bucket.Region ?? string.Empty);
    public string IconGlyph => IsLocalDrive ? "💽" : IsHidden ? "🙈" : Bucket.IsExternal ? "🔗" : "🪣";

    public double RowOpacity => IsHidden ? 0.72 : 1.0;

    public bool HasOpenTab => IsOpenInLeftPane || IsOpenInRightPane || OpenTabCount > 0;

    public IBrush RowBackground => IsActiveFocus
        ? ActiveBackgroundBrush
        : HasOpenTab
            ? OpenBackgroundBrush
            : Brushes.Transparent;

    public IBrush RowBorderBrush => IsActiveFocus
        ? Account.AccentBrush
        : HasOpenTab
            ? OpenBorderBrush
            : Brushes.Transparent;

    public double FocusIndicatorOpacity => IsActiveFocus
        ? 1.0
        : HasOpenTab
            ? 0.5
            : 0.0;

    public FontWeight NameFontWeight => IsActiveFocus
        ? FontWeight.Bold
        : HasOpenTab
            ? FontWeight.SemiBold
            : FontWeight.Normal;

    public bool HasActivePaneBadge => HasOpenTab;

    public IBrush ActivePaneBadgeBackground => IsActiveFocus
        ? Account.AccentBrush
        : BackgroundOpenBadgeBrush;

    public IBrush ActivePaneBadgeForeground => IsActiveFocus
        ? BrightBadgeForegroundBrush
        : MutedBadgeForegroundBrush;

    public string ActivePaneBadgeText
    {
        get
        {
            var paneLabel = (IsOpenInLeftPane, IsOpenInRightPane) switch
            {
                (true, true) => "L•R",
                (true, false) => "L",
                (false, true) => "R",
                _ => OpenTabCount > 0 ? "TAB" : string.Empty
            };

            if (string.IsNullOrEmpty(paneLabel))
            {
                return string.Empty;
            }

            return IsActiveFocus ? $"● {paneLabel}" : paneLabel;
        }
    }

    public string RowToolTip => IsLocalDrive
        ? (IsActiveFocus
            ? $"Active local drive ({DisplayName}) — Click to focus, Ctrl+Click or Middle-Click to open in Right Split Pane"
            : $"Local drive ({DisplayName}) — Click to open, Ctrl+Click or Middle-Click to open in Right Split Pane")
        : IsActiveFocus
            ? "Active tab — Click to focus, Ctrl+Click or Middle-Click to open in Right Split Pane"
            : HasOpenTab
                ? "Open in tab — Click to switch to tab, Ctrl+Click or Middle-Click to open in Right Split Pane"
                : "Click to open bucket — Ctrl+Click or Middle-Click to open in Right Split Pane";

    partial void OnIsHiddenChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(IconGlyph));
        OnPropertyChanged(nameof(RowOpacity));
    }

    partial void OnIsActiveFocusChanged(bool value) => NotifyVisualStateChanged();
    partial void OnIsOpenInLeftPaneChanged(bool value) => NotifyVisualStateChanged();
    partial void OnIsOpenInRightPaneChanged(bool value) => NotifyVisualStateChanged();
    partial void OnOpenTabCountChanged(int value) => NotifyVisualStateChanged();

    public void NotifyAccountAccentChanged()
    {
        OnPropertyChanged(nameof(RowBorderBrush));
        OnPropertyChanged(nameof(ActivePaneBadgeBackground));
    }

    private void NotifyVisualStateChanged()
    {
        OnPropertyChanged(nameof(HasOpenTab));
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(RowBorderBrush));
        OnPropertyChanged(nameof(FocusIndicatorOpacity));
        OnPropertyChanged(nameof(NameFontWeight));
        OnPropertyChanged(nameof(HasActivePaneBadge));
        OnPropertyChanged(nameof(ActivePaneBadgeText));
        OnPropertyChanged(nameof(ActivePaneBadgeBackground));
        OnPropertyChanged(nameof(ActivePaneBadgeForeground));
        OnPropertyChanged(nameof(RowToolTip));
    }
}
