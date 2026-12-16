namespace S3Desk.Core.Models;

public enum BrowserViewMode
{
    Details = 0,
    MediumGrid = 1,
    LargeGrid = 2,
    Gallery = 3
}

public enum FileRiskTier
{
    SafeInApp = 0,
    DocumentExternalWithGuard = 1,
    ActiveContentRestricted = 2,
    ExecutableBlocked = 3
}

public enum ExternalOpenPolicy
{
    InAppOnly = 0,
    SafeInAppPromptDocuments = 1,
    PromptAllExternal = 2
}

public enum DetectedPayloadKind
{
    Unknown = 0,
    RasterImage = 1,
    Pdf = 2,
    ZipOrOfficeOpenXml = 3,
    OleCompound = 4,
    Media = 5,
    PlainText = 6,
    HtmlOrSvg = 7,
    PeExecutable = 8,
    ElfExecutable = 9,
    MachOExecutable = 10,
    ScriptShebang = 11,
    WindowsShortcutLnk = 12
}

public sealed record FileSecurityAssessment(
    FileRiskTier Tier,
    string EffectiveExtension,
    bool HasBidiSpoofing,
    bool HasDoubleExtensionSpoofing,
    bool IsRasterImage,
    bool IsReadableText,
    bool CanOpenInApp,
    bool CanOpenExternally,
    IReadOnlyList<string> Warnings);

public sealed record PayloadValidationResult(
    bool IsAllowed,
    DetectedPayloadKind DetectedKind,
    string? RejectionReason);

public sealed record ImageHeaderInfo(
    string Format,
    int Width,
    int Height,
    long PixelCount,
    bool IsSafeDimensions,
    string? RejectionReason);

public sealed record ThumbnailCacheStats(
    int MemoryEntryCount,
    long MemoryEstimatedBytes,
    int DiskFileCount,
    long DiskTotalBytes);

public sealed record ViewerAndSecuritySettings
{
    public BrowserViewMode DefaultViewMode { get; init; } = BrowserViewMode.Details;

    // Thumbnail pipeline controls
    public bool EnableThumbnails { get; init; } = true;
    public bool ThumbnailsRamOnly { get; init; }
    public int MaxThumbnailSourceMb { get; init; } = 8;
    public int ThumbnailDiskCacheMaxMb { get; init; } = 250;
    public int ThumbnailDiskCacheTtlDays { get; init; } = 7;
    public bool SkipThumbnailsOnRequesterPays { get; init; } = true;
    public bool SkipThumbnailsOnGlacierIr { get; init; } = true;

    // Click-to-open security policy
    public ExternalOpenPolicy FileOpenPolicy { get; init; } = ExternalOpenPolicy.SafeInAppPromptDocuments;
    public int MaxExternalOpenFileMb { get; init; } = 100;
    public bool WriteMarkOfTheWeb { get; init; } = true;
    public bool RequireMagicByteVerification { get; init; } = true;

    public long MaxThumbnailSourceBytes => Math.Clamp(MaxThumbnailSourceMb, 1, 200) * 1024L * 1024L;
    public long ThumbnailDiskCacheMaxBytes => Math.Clamp(ThumbnailDiskCacheMaxMb, 10, 4096) * 1024L * 1024L;
    public TimeSpan ThumbnailDiskCacheTtl => TimeSpan.FromDays(Math.Clamp(ThumbnailDiskCacheTtlDays, 1, 90));
    public long MaxExternalOpenFileBytes => Math.Clamp(MaxExternalOpenFileMb, 1, 2048) * 1024L * 1024L;
}
