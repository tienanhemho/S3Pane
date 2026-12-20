namespace S3Pane.Core.Models;

public enum TransferDirection
{
    Upload = 0,
    Download = 1,
    SameAccountCopy = 2,
    CrossAccountStreamCopy = 3,
    SameAccountMove = 4,
    CrossAccountStreamMove = 5
}

public enum TransferStatus
{
    Queued = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5
}

public sealed record TransferJobRequest
{
    public TransferDirection Direction { get; init; }
    public Guid? SourceAccountId { get; init; }
    public string SourceAccountName { get; init; } = "Local";
    public string? SourceBucket { get; init; }
    public string? SourceKey { get; init; }
    public string? SourceLocalPath { get; init; }

    public Guid? DestinationAccountId { get; init; }
    public string DestinationAccountName { get; init; } = "Local";
    public string? DestinationBucket { get; init; }
    public string? DestinationKey { get; init; }
    public string? DestinationLocalPath { get; init; }

    public long TotalBytes { get; init; }
    public bool DeleteSourceOnSuccess { get; init; }
    public string? ContentType { get; init; }

    public string SourceDisplay =>
        !string.IsNullOrEmpty(SourceLocalPath)
            ? SourceLocalPath
            : $"[{SourceAccountName}] {SourceBucket}/{SourceKey}";

    public string DestinationDisplay =>
        !string.IsNullOrEmpty(DestinationLocalPath)
            ? DestinationLocalPath
            : $"[{DestinationAccountName}] {DestinationBucket}/{DestinationKey}";
}

public sealed record TransferJobSnapshot
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required TransferJobRequest Request { get; init; }
    public TransferStatus Status { get; init; } = TransferStatus.Queued;
    public long BytesTransferred { get; init; }
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public string? ErrorMessage { get; init; }
    public string? UploadId { get; init; }
    public IReadOnlyList<UploadedPartInfo> CompletedParts { get; init; } = [];
    public string? SourceETag { get; init; }
    public string? IntegrityStatus { get; init; }

    public double ProgressPercent =>
        Status == TransferStatus.Completed
            ? 100.0
            : TotalBytes > 0
                ? Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0.0, 100.0)
                : 0.0;
}
