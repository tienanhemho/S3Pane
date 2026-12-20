namespace S3Pane.Core.Models;

public enum ChecksumMode
{
    Md5 = 0,
    Sha256 = 1,
    Crc32 = 2,
    Crc32C = 3,
    Sha1 = 4
}

public enum ProxyProtocol
{
    Http = 0,
    Socks5 = 1
}

public sealed record TransferSettings
{
    public int GlobalConcurrencyLimit { get; init; } = 6;
    public int MultipartThresholdMb { get; init; } = 16;
    public int MultipartPartSizeMb { get; init; } = 16;
    public int DownloadChunkSizeMb { get; init; } = 8;
    public bool VerifyIntegrity { get; init; } = true;
    public ChecksumMode PreferredChecksum { get; init; } = ChecksumMode.Md5;

    // Bandwidth throttling (0 = unlimited)
    public bool EnableBandwidthLimit { get; init; }
    public int MaxBandwidthKbps { get; init; } = 10_240; // 10 MB/s default when toggled on
    public bool EnableBandwidthSchedule { get; init; }
    public int ScheduleStartHour { get; init; } = 9;
    public int ScheduleEndHour { get; init; } = 18;
    public int ScheduledBandwidthKbps { get; init; } = 2_048;

    // Network proxy
    public bool ProxyEnabled { get; init; }
    public ProxyProtocol ProxyProtocol { get; init; } = ProxyProtocol.Http;
    public string ProxyHost { get; init; } = string.Empty;
    public int ProxyPort { get; init; } = 8080;
    public string ProxyUsername { get; init; } = string.Empty;
    public string EncryptedProxyPassword { get; init; } = string.Empty;

    // Global transfer inclusion/exclusion filters (newline or semicolon separated)
    public string IncludePatterns { get; init; } = string.Empty;
    public string ExcludePatterns { get; init; } = "*.tmp;*.s3panepart;Thumbs.db;.DS_Store";

    public long MultipartThresholdBytes => Math.Max(5L, MultipartThresholdMb) * 1024L * 1024L;
    public int MultipartPartSizeBytes => Math.Clamp(MultipartPartSizeMb, 5, 512) * 1024 * 1024;
    public int DownloadChunkSizeBytes => Math.Clamp(DownloadChunkSizeMb, 1, 128) * 1024 * 1024;

    public long GetActiveBandwidthLimitBytesPerSecond(DateTime localNow)
    {
        if (EnableBandwidthSchedule)
        {
            var hour = localNow.Hour;
            var inWindow = ScheduleStartHour <= ScheduleEndHour
                ? hour >= ScheduleStartHour && hour < ScheduleEndHour
                : hour >= ScheduleStartHour || hour < ScheduleEndHour;

            if (inWindow && ScheduledBandwidthKbps > 0)
            {
                return ScheduledBandwidthKbps * 1024L;
            }
        }

        if (EnableBandwidthLimit && MaxBandwidthKbps > 0)
        {
            return MaxBandwidthKbps * 1024L;
        }

        return 0; // Unlimited
    }
}

public sealed record UploadedPartInfo(
    int PartNumber,
    string ETag,
    long SizeBytes,
    string? Md5Hex = null);

public sealed record IncompleteMultipartUploadInfo(
    Guid AccountId,
    string BucketName,
    string Key,
    string UploadId,
    DateTimeOffset? InitiatedUtc,
    string StorageClass,
    string? InitiatorDisplayName = null);
