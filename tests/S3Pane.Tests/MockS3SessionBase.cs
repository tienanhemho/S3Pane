using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;

namespace S3Pane.Tests;

internal abstract class MockS3SessionBase(AccountProfile profile) : IS3AccountSession
{
    public AccountProfile Profile { get; } = profile;
    public virtual AccountConnectionState State => AccountConnectionState.Connected;

    public virtual Task TestConnectionAsync(CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<BucketItem>> ListBucketsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BucketItem>>([]);
    public virtual Task<bool> CanAccessBucketAsync(string bucketName, bool requesterPays = false, CancellationToken ct = default) => Task.FromResult(true);
    public virtual Task CreateBucketAsync(string bucketName, string? region = null, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task DeleteBucketAsync(string bucketName, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<ObjectListPage> ListObjectsAsync(string bucketName, string prefix, string? continuationToken = null, int maxKeys = 1000, bool requesterPays = false, CancellationToken ct = default) => Task.FromResult(new ObjectListPage([], null, false, 0, 0));
    public virtual Task CreateFolderAsync(string bucketName, string folderKey, CancellationToken ct = default) => Task.CompletedTask;
    public abstract Task<ObjectDetailedMetadata> GetObjectMetadataAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default);
    public abstract Task<ObjectPreviewSlice> ReadObjectSliceAsync(ObjectAddress address, int maxBytes = 262144, bool requesterPays = false, CancellationToken ct = default);
    public abstract Task<Stream> OpenReadStreamAsync(ObjectAddress address, bool requesterPays = false, CancellationToken ct = default);
    public virtual Task<Stream> OpenReadRangeStreamAsync(ObjectAddress address, long startByte, long endByteInclusive, bool requesterPays = false, CancellationToken ct = default) => OpenReadStreamAsync(address, requesterPays, ct);
    public virtual Task<string> InitiateMultipartUploadAsync(string bucketName, string key, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null, CancellationToken ct = default) => Task.FromResult(Guid.NewGuid().ToString("N"));
    public virtual Task<UploadedPartInfo> UploadPartAsync(string bucketName, string key, string uploadId, int partNumber, Stream partStream, long partSize, CancellationToken ct = default) => Task.FromResult(new UploadedPartInfo(partNumber, "etag", partSize));
    public virtual Task<string> CompleteMultipartUploadAsync(string bucketName, string key, string uploadId, IReadOnlyList<UploadedPartInfo> parts, CancellationToken ct = default) => Task.FromResult("etag-1");
    public virtual Task AbortMultipartUploadAsync(string bucketName, string key, string uploadId, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<IncompleteMultipartUploadInfo>> ListIncompleteMultipartUploadsAsync(string bucketName, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IncompleteMultipartUploadInfo>>([]);
    public virtual Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(string bucketName, string prefix, bool requesterPays = false, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<S3ObjectItem>>([]);
    public abstract Task UploadStreamAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, IProgress<long>? progress = null, CancellationToken ct = default);
    public abstract Task ServerSideCopyAsync(string sourceBucket, string sourceKey, string destinationBucket, string destinationKey, CancellationToken ct = default);
    public abstract Task<int> DeleteObjectsAsync(string bucketName, IReadOnlyList<string> keys, CancellationToken ct = default);

    // Phase 3 defaults
    public virtual Task<string> GetBucketPolicyAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(string.Empty);
    public virtual Task PutBucketPolicyAsync(string bucketName, string policyJson, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task DeleteBucketPolicyAsync(string bucketName, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketPublicAccessBlockConfig> GetPublicAccessBlockAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new BucketPublicAccessBlockConfig(false, false, false, false));
    public virtual Task PutPublicAccessBlockAsync(string bucketName, BucketPublicAccessBlockConfig config, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<BucketCorsRuleItem>> GetBucketCorsAsync(string bucketName, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BucketCorsRuleItem>>([]);
    public virtual Task PutBucketCorsAsync(string bucketName, IReadOnlyList<BucketCorsRuleItem> rules, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task DeleteBucketCorsAsync(string bucketName, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<BucketLifecycleRuleItem>> GetBucketLifecycleAsync(string bucketName, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BucketLifecycleRuleItem>>([]);
    public virtual Task PutBucketLifecycleAsync(string bucketName, IReadOnlyList<BucketLifecycleRuleItem> rules, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketWebsiteConfig> GetBucketWebsiteAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new BucketWebsiteConfig(false));
    public virtual Task PutBucketWebsiteAsync(string bucketName, BucketWebsiteConfig config, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task DeleteBucketWebsiteAsync(string bucketName, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketLoggingConfig> GetBucketLoggingAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new BucketLoggingConfig(false));
    public virtual Task PutBucketLoggingAsync(string bucketName, BucketLoggingConfig config, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<BucketTagEntry>> GetBucketTagsAsync(string bucketName, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BucketTagEntry>>([]);
    public virtual Task PutBucketTagsAsync(string bucketName, IReadOnlyList<BucketTagEntry> tags, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<bool> GetBucketAccelerationAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(false);
    public virtual Task PutBucketAccelerationAsync(string bucketName, bool enabled, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketVersioningConfig> GetBucketVersioningAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new BucketVersioningConfig(BucketVersioningStatus.Off));
    public virtual Task PutBucketVersioningAsync(string bucketName, BucketVersioningConfig config, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<ObjectVersionItem>> ListObjectVersionsAsync(string bucketName, string prefix, int maxKeys = 1000, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ObjectVersionItem>>([]);
    public virtual Task DeleteObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task RestoreObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task UpdateObjectHeadersAndStorageClassAsync(ObjectHeadersUpdateRequest request, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task RestoreGlacierObjectAsync(GlacierRestoreRequest request, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketMetricsSummary> CalculatePrefixMetricsAsync(string bucketName, string prefix = "", bool requesterPays = false, CancellationToken ct = default) =>
        Task.FromResult(new BucketMetricsSummary(bucketName, prefix, 0, 0, new Dictionary<string, long>(), new Dictionary<string, long>()));
    public virtual string GeneratePresignedUrl(string bucketName, string key, PresignedUrlMode mode, TimeSpan expiresIn, string? versionId = null, string? customDomain = null, bool useHttps = true, PresignedResponseDisposition responseDisposition = PresignedResponseDisposition.Default) =>
        $"https://{bucketName}.s3.amazonaws.com/{key}";

    // Phase 4 defaults
    public virtual Task<ObjectAclInfo> GetObjectAclAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default) => Task.FromResult(new ObjectAclInfo("owner", "owner-id", []));
    public virtual Task PutObjectCannedAclAsync(string bucketName, string key, string cannedAcl, string? versionId = null, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task PutObjectAclGrantsAsync(string bucketName, string key, ObjectAclInfo acl, string? versionId = null, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<ObjectAclInfo> GetBucketAclAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new ObjectAclInfo("owner", "owner-id", []));
    public virtual Task PutBucketCannedAclAsync(string bucketName, string cannedAcl, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<BucketObjectLockDefaultConfig> GetBucketObjectLockConfigAsync(string bucketName, CancellationToken ct = default) => Task.FromResult(new BucketObjectLockDefaultConfig(false));
    public virtual Task PutBucketObjectLockConfigAsync(string bucketName, BucketObjectLockDefaultConfig config, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task<ObjectLockStatus> GetObjectLockStatusAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default) => Task.FromResult(new ObjectLockStatus(ObjectLockRetentionMode.None, null, false));
    public virtual Task PutObjectRetentionAsync(string bucketName, string key, ObjectLockRetentionMode mode, DateTimeOffset retainUntilUtc, string? versionId = null, bool bypassGovernance = false, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task PutObjectLegalHoldAsync(string bucketName, string key, bool enabled, string? versionId = null, CancellationToken ct = default) => Task.CompletedTask;
    public virtual Task UploadStreamWithSecurityAsync(string bucketName, string key, Stream content, long? contentLength = null, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null, IProgress<long>? progress = null, CancellationToken ct = default) =>
        UploadStreamAsync(bucketName, key, content, contentLength, contentType, userMetadata, progress, ct);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
