namespace S3Desk.Core.Models;

public readonly record struct ObjectAddress(
    Guid AccountId,
    string BucketName,
    string Key,
    string? VersionId = null)
{
    public string ToDisplayUri(string accountAlias) =>
        string.IsNullOrEmpty(Key)
            ? $"s3://{accountAlias}/{BucketName}/"
            : $"s3://{accountAlias}/{BucketName}/{Key}";
}

public sealed record BucketItem(
    Guid AccountId,
    string Name,
    DateTimeOffset? CreationDateUtc,
    string? Region = null,
    bool IsExternal = false,
    string ExternalPrefix = "",
    bool IsRequesterPays = false);

public sealed record S3ObjectItem(
    Guid AccountId,
    string BucketName,
    string Key,
    string Name,
    bool IsPrefix,
    long SizeBytes,
    DateTimeOffset? LastModifiedUtc,
    string ETag,
    string StorageClass,
    string? OwnerDisplayName = null)
{
    public ObjectAddress Address => new(AccountId, BucketName, Key);
}

public sealed record ObjectListPage(
    IReadOnlyList<S3ObjectItem> Items,
    string? NextContinuationToken,
    bool IsTruncated,
    int PrefixCount,
    int ObjectCount);

public sealed record ObjectDetailedMetadata(
    ObjectAddress Address,
    string ContentType,
    long ContentLength,
    string ETag,
    DateTimeOffset? LastModifiedUtc,
    string StorageClass,
    string ServerSideEncryption,
    string? VersionId,
    string? CacheControl,
    string? ContentDisposition,
    string? ContentEncoding,
    string? Expires,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> UserMetadata,
    bool IsGlacierArchived = false,
    bool RestoreInProgress = false,
    DateTimeOffset? RestoreExpiryUtc = null);

public sealed record ObjectPreviewSlice(
    ObjectAddress Address,
    string ContentType,
    long TotalSizeBytes,
    byte[] Bytes,
    bool IsTruncated);

public sealed record BookmarkItem(
    Guid Id,
    Guid AccountId,
    string BucketName,
    string Prefix,
    string Label,
    DateTimeOffset CreatedAtUtc);

public enum DiagnosticLogLevel
{
    Debug = 0,
    Info = 1,
    Success = 2,
    Warning = 3,
    Error = 4
}

public sealed record DiagnosticLogEntry(
    DateTimeOffset TimestampUtc,
    Guid? AccountId,
    string AccountName,
    string Operation,
    string? BucketName,
    string? ObjectKey,
    int? StatusCode,
    long DurationMs,
    DiagnosticLogLevel Level,
    string Message);
