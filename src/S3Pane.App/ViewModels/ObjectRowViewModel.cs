using System.Diagnostics.CodeAnalysis;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed partial class ObjectRowViewModel : ObservableObject
{
    private static readonly IBrush SelectedCardBg = new SolidColorBrush(Color.Parse("#2D3B54"));
    private static readonly IBrush NormalCardBg = new SolidColorBrush(Color.Parse("#242A35"));
    private static readonly IBrush SelectedCardBorder = new SolidColorBrush(Color.Parse("#5B8DEF"));
    private static readonly IBrush NormalCardBorder = new SolidColorBrush(Color.Parse("#343C4B"));

    private static readonly IBrush DangerBadgeBrush = new SolidColorBrush(Color.Parse("#C94A54"));
    private static readonly IBrush WarningBadgeBrush = new SolidColorBrush(Color.Parse("#B8863B"));
    private static readonly IBrush GlacierBadgeBrush = new SolidColorBrush(Color.Parse("#4A78B5"));

    private static readonly IBrush FolderAccentBrush = new SolidColorBrush(Color.Parse("#E5B567"));
    private static readonly IBrush ImageAccentBrush = new SolidColorBrush(Color.Parse("#52C98A"));
    private static readonly IBrush PdfAccentBrush = new SolidColorBrush(Color.Parse("#E06C75"));
    private static readonly IBrush MediaAccentBrush = new SolidColorBrush(Color.Parse("#C678DD"));
    private static readonly IBrush ArchiveAccentBrush = new SolidColorBrush(Color.Parse("#D19A66"));
    private static readonly IBrush CodeAccentBrush = new SolidColorBrush(Color.Parse("#74ABF7"));
    private static readonly IBrush DefaultAccentBrush = new SolidColorBrush(Color.Parse("#909CB0"));

    private FileSecurityAssessment? _securityInfo;

    public S3ObjectItem Item { get; }

    [ObservableProperty] private Bitmap? _thumbnail;
    [ObservableProperty] private bool _isThumbnailLoading;
    [ObservableProperty] private bool _isSelected;

    public ObjectRowViewModel(S3ObjectItem item)
    {
        Item = item;
    }

    public FileSecurityAssessment SecurityInfo =>
        _securityInfo ??= Item.IsPrefix
            ? new FileSecurityAssessment(FileRiskTier.SafeInApp, string.Empty, false, false, false, false, true, false, [])
            : FileSecurityGuard.AssessObject(Item.Key, Item.SizeBytes);

    public string Name => Item.Name;
    public bool IsPrefix => Item.IsPrefix;
    public long SizeBytes => Item.SizeBytes;
    public string DisplaySize => Item.IsPrefix ? "<DIR>" : S3PathHelper.FormatByteSize(Item.SizeBytes);
    public string StorageClass => Item.StorageClass;
    public string ETag => Item.ETag;

    public bool HasThumbnail => Thumbnail is not null;
    public bool ShowFallbackIcon => Thumbnail is null;

    public IBrush CardBackground => IsSelected ? SelectedCardBg : NormalCardBg;
    public IBrush CardBorderBrush => IsSelected ? SelectedCardBorder : NormalCardBorder;

    public string TypeLabel => Item.IsPrefix
        ? "Folder"
        : string.IsNullOrEmpty(Path.GetExtension(Item.Name))
            ? "File"
            : Path.GetExtension(Item.Name).TrimStart('.').ToUpperInvariant();

    public string LastModifiedDisplay => Item.LastModifiedUtc is DateTimeOffset dt
        ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : string.Empty;

    public string DisplayName
    {
        get
        {
            if (Item.IsPrefix) return $"📁  {Item.Name}";
            if (SecurityInfo.HasBidiSpoofing || SecurityInfo.HasDoubleExtensionSpoofing) return $"⚠  {Item.Name}";
            if (SecurityInfo.Tier == FileRiskTier.ExecutableBlocked) return $"⛔  {Item.Name}";
            if (SecurityInfo.Tier == FileRiskTier.ActiveContentRestricted) return $"⚠  {Item.Name}";
            if (SecurityInfo.IsRasterImage) return $"🖼  {Item.Name}";
            return $"📄  {Item.Name}";
        }
    }

    public string CardIconGlyph
    {
        get
        {
            if (Item.IsPrefix) return "📁";
            if (FileSecurityGuard.IsGlacierArchivedStorageClass(Item.StorageClass, skipGlacierIr: false)) return "❄";
            if (SecurityInfo.HasBidiSpoofing || SecurityInfo.HasDoubleExtensionSpoofing || SecurityInfo.Tier == FileRiskTier.ExecutableBlocked) return "⛔";
            if (SecurityInfo.Tier == FileRiskTier.ActiveContentRestricted) return "⚠";
            if (SecurityInfo.IsRasterImage) return "🖼";

            var ext = SecurityInfo.EffectiveExtension.ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "📕",
                ".doc" or ".docx" or ".odt" or ".rtf" => "📘",
                ".xls" or ".xlsx" or ".ods" or ".csv" or ".parquet" => "📊",
                ".ppt" or ".pptx" => "📙",
                ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" => "🎬",
                ".mp3" or ".m4a" or ".wav" or ".ogg" or ".flac" => "🎵",
                ".zip" or ".7z" or ".tar" or ".gz" or ".tgz" or ".rar" or ".bz2" or ".xz" => "📦",
                _ when SecurityInfo.IsReadableText => "📝",
                _ => "📄"
            };
        }
    }

    public IBrush CategoryAccentBrush
    {
        get
        {
            if (Item.IsPrefix) return FolderAccentBrush;
            if (SecurityInfo.IsRasterImage) return ImageAccentBrush;
            if (SecurityInfo.EffectiveExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PdfAccentBrush;
            var ext = SecurityInfo.EffectiveExtension.ToLowerInvariant();
            if (ext is ".mp4" or ".mov" or ".mkv" or ".webm" or ".mp3" or ".wav" or ".m4a") return MediaAccentBrush;
            if (ext is ".zip" or ".7z" or ".tar" or ".gz" or ".rar") return ArchiveAccentBrush;
            if (SecurityInfo.IsReadableText) return CodeAccentBrush;
            return DefaultAccentBrush;
        }
    }

    public string? SecurityBadgeText
    {
        get
        {
            if (Item.IsPrefix) return null;
            if (SecurityInfo.HasBidiSpoofing) return "⚠ RLO";
            if (SecurityInfo.HasDoubleExtensionSpoofing) return "⚠ SPOOF";
            if (SecurityInfo.Tier == FileRiskTier.ExecutableBlocked) return "⛔ EXEC";
            if (SecurityInfo.Tier == FileRiskTier.ActiveContentRestricted) return "⚠ ACTIVE";
            if (FileSecurityGuard.IsGlacierArchivedStorageClass(Item.StorageClass, skipGlacierIr: false)) return "❄ GLACIER";
            return null;
        }
    }

    public bool HasSecurityBadge => !string.IsNullOrEmpty(SecurityBadgeText);

    public IBrush SecurityBadgeBrush =>
        SecurityBadgeText switch
        {
            "⚠ RLO" or "⚠ SPOOF" or "⛔ EXEC" => DangerBadgeBrush,
            "⚠ ACTIVE" => WarningBadgeBrush,
            "❄ GLACIER" => GlacierBadgeBrush,
            _ => DefaultAccentBrush
        };

    public string SecurityTooltip =>
        SecurityInfo.Warnings.Count > 0
            ? string.Join(Environment.NewLine, SecurityInfo.Warnings)
            : $"{Item.Name} ({DisplaySize})";

    public void SetThumbnailOwned(Bitmap? newBitmap)
    {
        var previous = Thumbnail;
        if (ReferenceEquals(previous, newBitmap))
        {
            return;
        }

        Thumbnail = newBitmap;
        if (previous is not null)
        {
            try { previous.Dispose(); } catch { /* ignore */ }
        }
    }

    public void ReleaseThumbnail()
    {
        IsThumbnailLoading = false;
        SetThumbnailOwned(null);
    }

    partial void OnThumbnailChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ShowFallbackIcon));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CardBackground));
        OnPropertyChanged(nameof(CardBorderBrush));
    }
}
