namespace S3Pane.Core.Models;

public enum StorageProviderType
{
    AwsS3 = 0,
    CloudflareR2 = 1,
    MinIO = 2,
    Wasabi = 3,
    BackblazeB2 = 4,
    DigitalOceanSpaces = 5,
    GoogleCloudInterop = 6,
    Ceph = 7,
    CustomS3 = 8,
    LocalFileSystem = 9
}

public enum AccountAuthMode
{
    AccessKey = 0,
    AwsProfile = 1,
    AssumeRole = 2,
    Anonymous = 3,
    AwsSso = 4,
    Ec2InstanceMetadata = 5
}

public enum AccountConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Faulted = 3
}

public sealed record ExternalBucketEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid AccountId { get; init; }
    public required string BucketName { get; init; }
    public string Prefix { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
    public bool IsRequesterPays { get; init; }
}

public sealed record AccountProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string DisplayName { get; init; }
    public required string Alias { get; init; }
    public StorageProviderType ProviderType { get; init; } = StorageProviderType.AwsS3;
    public AccountAuthMode AuthMode { get; init; } = AccountAuthMode.AccessKey;
    public string AccentColorHex { get; init; } = "#FF9900";
    public string ServiceUrl { get; init; } = string.Empty;
    public string Region { get; init; } = "us-east-1";
    public bool ForcePathStyle { get; init; }
    public bool UseHttps { get; init; } = true;
    public string AccessKeyId { get; init; } = string.Empty;
    public string EncryptedSecretKey { get; init; } = string.Empty;
    public string EncryptedSessionToken { get; init; } = string.Empty;
    public string AwsProfileName { get; init; } = string.Empty;
    public string RoleArn { get; init; } = string.Empty;
    public string ExternalId { get; init; } = string.Empty;
    public string SessionName { get; init; } = "S3PaneSession";
    public string MfaSerialNumber { get; init; } = string.Empty;
    public int MaxConcurrentTransfers { get; init; } = 4;
    public bool AutoConnectOnStartup { get; init; } = true;
    public bool DefaultRequesterPays { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<ExternalBucketEntry> ExternalBuckets { get; init; } = [];
    public IReadOnlyList<string> HiddenBuckets { get; init; } = [];

    public bool IsLocalFileSystem => ProviderType == StorageProviderType.LocalFileSystem;
}

public sealed record AccountSecrets(
    string AccessKeyId,
    string SecretAccessKey,
    string? SessionToken = null);

public sealed record ProviderPreset(
    StorageProviderType ProviderType,
    string DisplayName,
    string ShortBadge,
    string DefaultAccentHex,
    string DefaultRegion,
    string EndpointPlaceholder,
    bool DefaultForcePathStyle,
    bool RequiresCustomEndpoint);

public static class ProviderPresets
{
    public static readonly IReadOnlyList<ProviderPreset> All =
    [
        new(StorageProviderType.AwsS3, "Amazon S3", "AWS", "#FF9900", "us-east-1", "(Default AWS Endpoint)", false, false),
        new(StorageProviderType.CloudflareR2, "Cloudflare R2", "R2", "#F38020", "auto", "https://<account-id>.r2.cloudflarestorage.com", true, true),
        new(StorageProviderType.MinIO, "MinIO", "MinIO", "#C72E49", "us-east-1", "http://127.0.0.1:9000", true, true),
        new(StorageProviderType.Wasabi, "Wasabi Hot Cloud", "Wasabi", "#00B65E", "us-east-1", "https://s3.us-east-1.wasabisys.com", false, true),
        new(StorageProviderType.BackblazeB2, "Backblaze B2", "B2", "#E21E26", "us-west-004", "https://s3.us-west-004.backblazeb2.com", false, true),
        new(StorageProviderType.DigitalOceanSpaces, "DigitalOcean Spaces", "DO", "#0080FF", "nyc3", "https://nyc3.digitaloceanspaces.com", false, true),
        new(StorageProviderType.GoogleCloudInterop, "Google Cloud Storage (Interop)", "GCS", "#4285F4", "auto", "https://storage.googleapis.com", true, true),
        new(StorageProviderType.Ceph, "Ceph Object Gateway", "Ceph", "#EF5C55", "default", "https://ceph-rgw.example.com", true, true),
        new(StorageProviderType.CustomS3, "Custom S3-Compatible", "S3", "#6366F1", "us-east-1", "https://s3.example.com", true, true),
    ];

    public static readonly ProviderPreset LocalFileSystemPreset = new(
        StorageProviderType.LocalFileSystem,
        "This PC (Local Files)",
        "PC",
        "#14B8A6",
        "local",
        "(Local File System)",
        false,
        false);

    public static ProviderPreset Get(StorageProviderType providerType) =>
        providerType == StorageProviderType.LocalFileSystem
            ? LocalFileSystemPreset
            : All.FirstOrDefault(p => p.ProviderType == providerType) ?? All[^1];
}
