namespace S3Pane.Core.Models;

public static class S3StorageClasses
{
    public static readonly IReadOnlyList<string> All =
    [
        "STANDARD",
        "INTELLIGENT_TIERING",
        "STANDARD_IA",
        "ONEZONE_IA",
        "GLACIER_IR",
        "GLACIER",
        "DEEP_ARCHIVE",
        "EXPRESS_ONEZONE",
        "REDUCED_REDUNDANCY"
    ];
}

public sealed record BucketPublicAccessBlockConfig(
    bool BlockPublicAcls,
    bool IgnorePublicAcls,
    bool BlockPublicPolicy,
    bool RestrictPublicBuckets);

public enum BucketVersioningStatus
{
    Off = 0,
    Enabled = 1,
    Suspended = 2
}

public sealed record BucketVersioningConfig(
    BucketVersioningStatus Status,
    bool MfaDeleteEnabled = false);

public sealed record BucketWebsiteConfig(
    bool IsEnabled,
    string IndexDocumentSuffix = "index.html",
    string ErrorDocumentKey = "error.html",
    string RedirectAllRequestsToHostName = "",
    string RedirectAllProtocol = "https",
    string WebsiteEndpointUrl = "");

public sealed record BucketLoggingConfig(
    bool IsEnabled,
    string TargetBucket = "",
    string TargetPrefix = "logs/");

public sealed record BucketTagEntry(string Key, string Value);

public sealed record BucketCorsRuleItem
{
    public string Id { get; init; } = string.Empty;
    public IReadOnlyList<string> AllowedOrigins { get; init; } = ["*"];
    public IReadOnlyList<string> AllowedMethods { get; init; } = ["GET", "HEAD"];
    public IReadOnlyList<string> AllowedHeaders { get; init; } = ["*"];
    public IReadOnlyList<string> ExposeHeaders { get; init; } = ["ETag"];
    public int MaxAgeSeconds { get; init; } = 3600;
}

public sealed record BucketLifecycleRuleItem
{
    public string Id { get; init; } = string.Empty;
    public string Prefix { get; init; } = string.Empty;
    public bool IsEnabled { get; init; } = true;
    public int? TransitionDays { get; init; }
    public string TransitionStorageClass { get; init; } = "GLACIER";
    public int? ExpirationDays { get; init; }
    public int? NoncurrentVersionExpirationDays { get; init; }
    public int? AbortIncompleteMultipartDays { get; init; }

    /// <summary>
    /// True when the rule on S3 uses advanced filters/actions (tags, And-operators, size bounds,
    /// multiple transitions, noncurrent transitions, or date-based expirations) that must be
    /// preserved verbatim instead of being flattened to a simple prefix rule.
    /// </summary>
    public bool HasAdvancedFiltersOrActions { get; init; }
    public string AdvancedSummary { get; init; } = string.Empty;
}

public sealed record BucketMetricsSummary(
    string BucketName,
    string Prefix,
    long TotalObjects,
    long TotalSizeBytes,
    IReadOnlyDictionary<string, long> SizeByStorageClass,
    IReadOnlyDictionary<string, long> CountByStorageClass);

public sealed record ObjectVersionItem(
    Guid AccountId,
    string BucketName,
    string Key,
    string VersionId,
    bool IsLatest,
    bool IsDeleteMarker,
    long SizeBytes,
    DateTimeOffset? LastModifiedUtc,
    string ETag,
    string StorageClass,
    string? OwnerDisplayName = null);

public enum GlacierRestoreTier
{
    Bulk = 0,
    Standard = 1,
    Expedited = 2
}

public sealed record GlacierRestoreRequest(
    string BucketName,
    string Key,
    string? VersionId,
    int Days,
    GlacierRestoreTier Tier);

public sealed record ObjectHeadersUpdateRequest
{
    public required string BucketName { get; init; }
    public required string Key { get; init; }
    public string? StorageClass { get; init; }
    public string? ContentType { get; init; }
    public string? CacheControl { get; init; }
    public string? ContentDisposition { get; init; }
    public string? ContentEncoding { get; init; }
    public string? Expires { get; init; }
    public IReadOnlyDictionary<string, string>? UserMetadata { get; init; }
}

public enum PresignedUrlMode
{
    PresignedGet = 0,
    PresignedPut = 1,
    PublicOrCustomDomain = 2
}

public enum PresignedResponseDisposition
{
    Inline = 0,
    Default = 1,
    Attachment = 2
}

public enum UrlOutputFormat
{
    Plain = 0,
    HtmlAnchor = 1,
    Markdown = 2,
    BBCode = 3,
    Curl = 4
}

public sealed record GeneratedUrlEntry(
    string Key,
    string Url,
    string FormattedOutput,
    DateTimeOffset? ExpiresAtUtc);

public sealed record DefaultHeaderRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Pattern { get; init; } = "*";
    public string BucketFilter { get; init; } = string.Empty;
    public required string HeaderName { get; init; }
    public required string HeaderValue { get; init; }
    public bool IsEnabled { get; init; } = true;
}

public sealed record CustomMimeMapping(string Extension, string ContentType);

public sealed record HeaderRulesConfig
{
    public IReadOnlyList<DefaultHeaderRule> DefaultHeaders { get; init; } =
    [
        new DefaultHeaderRule { Pattern = "*.js;*.css;*.woff2", HeaderName = "Cache-Control", HeaderValue = "public, max-age=31536000, immutable", IsEnabled = false },
        new DefaultHeaderRule { Pattern = "*.html", HeaderName = "Cache-Control", HeaderValue = "no-cache", IsEnabled = false }
    ];

    public IReadOnlyList<CustomMimeMapping> CustomMimeTypes { get; init; } = [];
    public Dictionary<string, string> BucketCustomDomains { get; init; } = [];

    public static string MakeBucketDomainKey(Guid accountId, string bucketName) => $"{accountId:D}:{bucketName}";
}
