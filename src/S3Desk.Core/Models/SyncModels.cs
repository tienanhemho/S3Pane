namespace S3Desk.Core.Models;

public enum SyncEndpointKind
{
    LocalDirectory = 0,
    S3BucketPrefix = 1
}

public enum SyncMode
{
    OneWayCopy = 0,
    OneWayMirror = 1,
    TwoWayBidirectional = 2
}

public enum SyncCompareMode
{
    SizeAndModifiedTime = 0,
    ETagOrMd5 = 1,
    ExistenceOnly = 2
}

public enum SyncActionKind
{
    SkipIdentical = 0,
    Upload = 1,
    Download = 2,
    SameAccountCopy = 3,
    CrossAccountStreamCopy = 4,
    DeleteDestination = 5,
    DeleteSource = 6,
    UploadToSource = 7,
    DownloadToSource = 8
}

public sealed record SyncEndpoint
{
    public SyncEndpointKind Kind { get; init; }
    public string? LocalPath { get; init; }
    public Guid? AccountId { get; init; }
    public string AccountAlias { get; init; } = "Local";
    public string? BucketName { get; init; }
    public string Prefix { get; init; } = string.Empty;
    public bool IsRequesterPays { get; init; }

    public string DisplayPath => Kind == SyncEndpointKind.LocalDirectory
        ? LocalPath ?? string.Empty
        : string.IsNullOrEmpty(Prefix)
            ? $"s3://{AccountAlias}/{BucketName}/"
            : $"s3://{AccountAlias}/{BucketName}/{Prefix}";
}

public sealed record SyncRequest
{
    public required SyncEndpoint Source { get; init; }
    public required SyncEndpoint Destination { get; init; }
    public SyncMode Mode { get; init; } = SyncMode.OneWayCopy;
    public SyncCompareMode CompareMode { get; init; } = SyncCompareMode.SizeAndModifiedTime;
    public string IncludePatterns { get; init; } = string.Empty;
    public string ExcludePatterns { get; init; } = "*.tmp;*.s3deskpart;Thumbs.db;.DS_Store";
    public TimeSpan TimestampTolerance { get; init; } = TimeSpan.FromSeconds(2);
}

public sealed record SyncActionItem
{
    public required string RelativePath { get; init; }
    public required SyncActionKind Action { get; init; }
    public long SourceSizeBytes { get; init; } = -1;
    public DateTimeOffset? SourceModifiedUtc { get; init; }
    public string? SourceETag { get; init; }
    public long DestinationSizeBytes { get; init; } = -1;
    public DateTimeOffset? DestinationModifiedUtc { get; init; }
    public string? DestinationETag { get; init; }
    public required string Reason { get; init; }
    public bool IsSelectedByDefault => Action != SyncActionKind.SkipIdentical;
}

public sealed record SyncPlan
{
    public required SyncRequest Request { get; init; }
    public required IReadOnlyList<SyncActionItem> Actions { get; init; }
    public DateTimeOffset AnalyzedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public int TransferCount => Actions.Count(a => a.Action is not SyncActionKind.SkipIdentical
                                                and not SyncActionKind.DeleteDestination
                                                and not SyncActionKind.DeleteSource);
    public int DeleteCount => Actions.Count(a => a.Action is SyncActionKind.DeleteDestination or SyncActionKind.DeleteSource);
    public int SkippedCount => Actions.Count(a => a.Action == SyncActionKind.SkipIdentical);
    public long TotalTransferBytes => Actions
        .Where(a => a.Action is SyncActionKind.Upload or SyncActionKind.SameAccountCopy or SyncActionKind.CrossAccountStreamCopy or SyncActionKind.Download)
        .Sum(a => Math.Max(0, a.SourceSizeBytes))
        + Actions
            .Where(a => a.Action is SyncActionKind.UploadToSource or SyncActionKind.DownloadToSource)
            .Sum(a => Math.Max(0, a.DestinationSizeBytes));
}
