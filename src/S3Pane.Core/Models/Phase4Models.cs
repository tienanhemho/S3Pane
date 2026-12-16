namespace S3Pane.Core.Models;

public enum ObjectLockRetentionMode
{
    None = 0,
    Governance = 1,
    Compliance = 2
}

public sealed record BucketObjectLockDefaultConfig(
    bool ObjectLockEnabled,
    ObjectLockRetentionMode DefaultMode = ObjectLockRetentionMode.None,
    int? DefaultDays = null,
    int? DefaultYears = null);

public sealed record ObjectLockStatus(
    ObjectLockRetentionMode Mode,
    DateTimeOffset? RetainUntilDateUtc,
    bool LegalHoldEnabled);

public sealed record ObjectLockAutoRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Pattern { get; init; } = "*";
    public string BucketFilter { get; init; } = string.Empty;
    public ObjectLockRetentionMode Mode { get; init; } = ObjectLockRetentionMode.Governance;
    public int RetentionDays { get; init; } = 30;
    public bool ApplyLegalHold { get; init; }
    public bool IsEnabled { get; init; } = true;
}

public enum ServerSideEncryptionMode
{
    None = 0,
    SseS3 = 1,
    SseKms = 2,
    SseC = 3
}

public enum ClientSideCompressionMode
{
    None = 0,
    GZip = 1,
    Brotli = 2
}

public enum ClientCompressionStrength
{
    Fastest = 0,
    Optimal = 1,
    SmallestSize = 2
}

public sealed record SecurityAndEncryptionConfig
{
    // Server-Side Encryption (SSE)
    public ServerSideEncryptionMode DefaultSseMode { get; init; } = ServerSideEncryptionMode.None;
    public string DefaultKmsKeyId { get; init; } = string.Empty;
    public bool UseS3BucketKey { get; init; } = true;
    public string EncryptedSseCustomerKeyBase64 { get; init; } = string.Empty;

    // Client-Side Encryption (AES-256-GCM) & On-the-Fly Compression
    public bool EnableClientSideEncryption { get; init; }
    public string EncryptedClientSideKeyBase64 { get; init; } = string.Empty;
    public ClientSideCompressionMode CompressionMode { get; init; } = ClientSideCompressionMode.None;
    public ClientCompressionStrength CompressionStrength { get; init; } = ClientCompressionStrength.Optimal;

    // Automated Local Object Lock Retention Rules on Upload (S3 Browser Pro parity)
    public IReadOnlyList<ObjectLockAutoRule> ObjectLockAutoRules { get; init; } = [];

    // Master Password Application Lock
    public bool MasterPasswordEnabled { get; init; }
    public string MasterPasswordSaltBase64 { get; init; } = string.Empty;
    public string MasterPasswordHashBase64 { get; init; } = string.Empty;
}

public sealed record UploadSecurityOptions
{
    public ServerSideEncryptionMode SseMode { get; init; } = ServerSideEncryptionMode.None;
    public string? KmsKeyId { get; init; }
    public bool UseBucketKey { get; init; } = true;
    public string? SseCustomerKeyBase64 { get; init; }
    public ObjectLockRetentionMode ObjectLockMode { get; init; } = ObjectLockRetentionMode.None;
    public DateTimeOffset? ObjectLockRetainUntilUtc { get; init; }
    public bool ObjectLockLegalHold { get; init; }

    // Standard HTTP response headers resolved from Default HTTP Header Rules
    public string? CacheControl { get; init; }
    public string? ContentDisposition { get; init; }
    public string? ContentEncoding { get; init; }

    public bool HasCustomHeaders =>
        !string.IsNullOrWhiteSpace(CacheControl) ||
        !string.IsNullOrWhiteSpace(ContentDisposition) ||
        !string.IsNullOrWhiteSpace(ContentEncoding);

    public bool HasSecurityOrHeaders =>
        SseMode != ServerSideEncryptionMode.None ||
        ObjectLockMode != ObjectLockRetentionMode.None ||
        ObjectLockLegalHold ||
        HasCustomHeaders;
}

public static class S3CannedAclNames
{
    public static readonly IReadOnlyList<string> All =
    [
        "private",
        "public-read",
        "public-read-write",
        "authenticated-read",
        "aws-exec-read",
        "bucket-owner-read",
        "bucket-owner-full-control"
    ];
}

public static class S3AclPermissions
{
    public static readonly IReadOnlyList<string> All =
    [
        "READ",
        "WRITE",
        "READ_ACP",
        "WRITE_ACP",
        "FULL_CONTROL"
    ];
}

public sealed record AclGrantItem(
    string GranteeType,
    string GranteeDisplay,
    string GranteeIdOrUri,
    string Permission);

public sealed record ObjectAclInfo(
    string OwnerDisplayName,
    string OwnerId,
    IReadOnlyList<AclGrantItem> Grants);
