using S3Desk.Core.Models;

namespace S3Desk.Core.Abstractions;

public sealed class AccountSessionStateChangedEventArgs(
    Guid accountId,
    AccountConnectionState state,
    string? errorMessage = null) : EventArgs
{
    public Guid AccountId { get; } = accountId;
    public AccountConnectionState State { get; } = state;
    public string? ErrorMessage { get; } = errorMessage;
}

public interface IS3AccountSession : IAsyncDisposable
{
    AccountProfile Profile { get; }
    AccountConnectionState State { get; }

    Task TestConnectionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BucketItem>> ListBucketsAsync(CancellationToken ct = default);
    Task<bool> CanAccessBucketAsync(string bucketName, bool requesterPays = false, CancellationToken ct = default);
    Task CreateBucketAsync(string bucketName, string? region = null, CancellationToken ct = default);
    Task DeleteBucketAsync(string bucketName, CancellationToken ct = default);

    Task<ObjectListPage> ListObjectsAsync(
        string bucketName,
        string prefix,
        string? continuationToken = null,
        int maxKeys = 1000,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task CreateFolderAsync(string bucketName, string folderKey, CancellationToken ct = default);

    Task<ObjectDetailedMetadata> GetObjectMetadataAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task<ObjectDetailedMetadata> GetObjectMetadataWithSseCAsync(
        ObjectAddress address,
        string? sseCustomerKeyBase64,
        bool requesterPays = false,
        CancellationToken ct = default) =>
        GetObjectMetadataAsync(address, requesterPays, ct);

    Task<ObjectPreviewSlice> ReadObjectSliceAsync(
        ObjectAddress address,
        int maxBytes = 262_144,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task<Stream> OpenReadStreamAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task<Stream> OpenReadRangeStreamAsync(
        ObjectAddress address,
        long startByte,
        long endByteInclusive,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task<Stream> OpenReadRangeStreamWithSseCAsync(
        ObjectAddress address,
        long startByte,
        long endByteInclusive,
        string? sseCustomerKeyBase64,
        bool requesterPays = false,
        CancellationToken ct = default) =>
        OpenReadRangeStreamAsync(address, startByte, endByteInclusive, requesterPays, ct);

    Task<string> InitiateMultipartUploadAsync(
        string bucketName,
        string key,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        UploadSecurityOptions? securityOptions = null,
        CancellationToken ct = default);

    Task<UploadedPartInfo> UploadPartAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumber,
        Stream partStream,
        long partSize,
        CancellationToken ct = default);

    Task<UploadedPartInfo> UploadPartAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumber,
        Stream partStream,
        long partSize,
        UploadSecurityOptions? securityOptions,
        CancellationToken ct = default) =>
        UploadPartAsync(bucketName, key, uploadId, partNumber, partStream, partSize, ct);

    Task<string> CompleteMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        IReadOnlyList<UploadedPartInfo> parts,
        CancellationToken ct = default);

    Task AbortMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        CancellationToken ct = default);

    Task<IReadOnlyList<IncompleteMultipartUploadInfo>> ListIncompleteMultipartUploadsAsync(
        string bucketName,
        CancellationToken ct = default);

    Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(
        string bucketName,
        string prefix,
        bool requesterPays = false,
        CancellationToken ct = default);

    Task UploadStreamAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default);

    Task ServerSideCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        CancellationToken ct = default);

    Task<int> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<string> keys,
        CancellationToken ct = default);

    // Phase 3: Full Bucket Administration
    Task<string> GetBucketPolicyAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketPolicyAsync(string bucketName, string policyJson, CancellationToken ct = default);
    Task DeleteBucketPolicyAsync(string bucketName, CancellationToken ct = default);

    Task<BucketPublicAccessBlockConfig> GetPublicAccessBlockAsync(string bucketName, CancellationToken ct = default);
    Task PutPublicAccessBlockAsync(string bucketName, BucketPublicAccessBlockConfig config, CancellationToken ct = default);

    Task<IReadOnlyList<BucketCorsRuleItem>> GetBucketCorsAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketCorsAsync(string bucketName, IReadOnlyList<BucketCorsRuleItem> rules, CancellationToken ct = default);
    Task DeleteBucketCorsAsync(string bucketName, CancellationToken ct = default);

    Task<IReadOnlyList<BucketLifecycleRuleItem>> GetBucketLifecycleAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketLifecycleAsync(string bucketName, IReadOnlyList<BucketLifecycleRuleItem> rules, CancellationToken ct = default);
    Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken ct = default);

    Task<BucketWebsiteConfig> GetBucketWebsiteAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketWebsiteAsync(string bucketName, BucketWebsiteConfig config, CancellationToken ct = default);
    Task DeleteBucketWebsiteAsync(string bucketName, CancellationToken ct = default);

    Task<BucketLoggingConfig> GetBucketLoggingAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketLoggingAsync(string bucketName, BucketLoggingConfig config, CancellationToken ct = default);

    Task<IReadOnlyList<BucketTagEntry>> GetBucketTagsAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketTagsAsync(string bucketName, IReadOnlyList<BucketTagEntry> tags, CancellationToken ct = default);

    Task<bool> GetBucketAccelerationAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketAccelerationAsync(string bucketName, bool enabled, CancellationToken ct = default);

    // Phase 3: Versioning, Storage Classes, Glacier Restore, Metrics & Presigned URLs
    Task<BucketVersioningConfig> GetBucketVersioningAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketVersioningAsync(string bucketName, BucketVersioningConfig config, CancellationToken ct = default);

    Task<IReadOnlyList<ObjectVersionItem>> ListObjectVersionsAsync(
        string bucketName,
        string prefix,
        int maxKeys = 1000,
        CancellationToken ct = default);

    Task DeleteObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default);
    Task RestoreObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default);

    Task UpdateObjectHeadersAndStorageClassAsync(ObjectHeadersUpdateRequest request, CancellationToken ct = default);
    Task RestoreGlacierObjectAsync(GlacierRestoreRequest request, CancellationToken ct = default);
    Task<BucketMetricsSummary> CalculatePrefixMetricsAsync(string bucketName, string prefix = "", bool requesterPays = false, CancellationToken ct = default);

    string GeneratePresignedUrl(
        string bucketName,
        string key,
        PresignedUrlMode mode,
        TimeSpan expiresIn,
        string? versionId = null,
        string? customDomain = null,
        bool useHttps = true,
        PresignedResponseDisposition responseDisposition = PresignedResponseDisposition.Default);

    // Phase 4: Permissions (ACL), Object Lock (WORM) & SSE/CSE Upload Options
    Task<ObjectAclInfo> GetObjectAclAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default);
    Task PutObjectCannedAclAsync(string bucketName, string key, string cannedAcl, string? versionId = null, CancellationToken ct = default);
    Task PutObjectAclGrantsAsync(string bucketName, string key, ObjectAclInfo acl, string? versionId = null, CancellationToken ct = default);
    Task<ObjectAclInfo> GetBucketAclAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketCannedAclAsync(string bucketName, string cannedAcl, CancellationToken ct = default);

    Task<BucketObjectLockDefaultConfig> GetBucketObjectLockConfigAsync(string bucketName, CancellationToken ct = default);
    Task PutBucketObjectLockConfigAsync(string bucketName, BucketObjectLockDefaultConfig config, CancellationToken ct = default);
    Task<ObjectLockStatus> GetObjectLockStatusAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default);
    Task PutObjectRetentionAsync(string bucketName, string key, ObjectLockRetentionMode mode, DateTimeOffset retainUntilUtc, string? versionId = null, bool bypassGovernance = false, CancellationToken ct = default);
    Task PutObjectLegalHoldAsync(string bucketName, string key, bool enabled, string? versionId = null, CancellationToken ct = default);

    Task UploadStreamWithSecurityAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        UploadSecurityOptions? securityOptions = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default);
}

public interface IMfaCodeProvider
{
    string? RequestMfaTokenCode(AccountProfile profile, string mfaSerialNumber);
}

public interface IMultiAccountConnectionPool : IAsyncDisposable
{
    event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged;

    Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default);
    Task DisconnectAsync(Guid accountId, CancellationToken ct = default);
    Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default);
    IS3AccountSession? GetSession(Guid accountId);
    AccountConnectionState GetState(Guid accountId);
    IReadOnlyCollection<IS3AccountSession> GetActiveSessions();
}

public interface ICredentialVault
{
    string Protect(string plaintext);
    string Unprotect(string protectedPayload);
}

public interface IAccountRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AccountProfile>> GetAllAccountsAsync(CancellationToken ct = default);
    Task<AccountProfile?> GetAccountByIdAsync(Guid id, CancellationToken ct = default);
    Task<AccountProfile?> GetAccountByAliasAsync(string alias, CancellationToken ct = default);
    Task<string> EnsureUniqueAliasAsync(string preferredAlias, Guid? excludeAccountId = null, CancellationToken ct = default);
    Task SaveAccountAsync(AccountProfile profile, CancellationToken ct = default);
    Task DeleteAccountAsync(Guid id, CancellationToken ct = default);

    Task AddExternalBucketAsync(ExternalBucketEntry entry, CancellationToken ct = default);
    Task DeleteExternalBucketAsync(Guid externalBucketId, CancellationToken ct = default);

    Task HideBucketAsync(Guid accountId, string bucketName, CancellationToken ct = default);
    Task UnhideBucketAsync(Guid accountId, string bucketName, CancellationToken ct = default);

    Task<IReadOnlyList<BookmarkItem>> GetBookmarksAsync(CancellationToken ct = default);
    Task SaveBookmarkAsync(BookmarkItem bookmark, CancellationToken ct = default);
    Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken ct = default);
}

public interface IActivityLogger
{
    event EventHandler<DiagnosticLogEntry>? EntryLogged;

    void Log(DiagnosticLogEntry entry);
    void LogInfo(Guid? accountId, string accountName, string operation, string message, string? bucket = null, string? key = null, long durationMs = 0);
    void LogSuccess(Guid? accountId, string accountName, string operation, string message, string? bucket = null, string? key = null, int? statusCode = 200, long durationMs = 0);
    void LogWarning(Guid? accountId, string accountName, string operation, string message, string? bucket = null, string? key = null);
    void LogError(Guid? accountId, string accountName, string operation, string message, string? bucket = null, string? key = null, int? statusCode = null, long durationMs = 0);
    IReadOnlyList<DiagnosticLogEntry> GetRecentEntries();
    void Clear();
}

public interface ICrossAccountStreamCopier
{
    Task CopyDirectAsync(
        IS3AccountSession sourceSession,
        ObjectAddress source,
        IS3AccountSession destinationSession,
        ObjectAddress destination,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken ct = default);
}

public interface ITransferQueueService : IAsyncDisposable
{
    event EventHandler<TransferJobSnapshot>? JobUpdated;

    int GlobalConcurrencyLimit { get; set; }
    double CurrentTotalBytesPerSecond { get; }

    Task RestorePersistedJobsAsync(CancellationToken ct = default);
    TransferJobSnapshot Enqueue(TransferJobRequest request);
    void Pause(Guid jobId);
    void Resume(Guid jobId);
    void Cancel(Guid jobId);
    void Retry(Guid jobId);
    void PauseAll();
    void ResumeAll();
    void RetryAllFailed();
    void ClearFinished();
    void InvalidateCachedConfigs();
    IReadOnlyList<TransferJobSnapshot> GetAllJobs();
}

public interface ITransferRepository
{
    Task SaveJobAsync(TransferJobSnapshot snapshot, CancellationToken ct = default);
    Task<IReadOnlyList<TransferJobSnapshot>> GetActiveOrPausedJobsAsync(CancellationToken ct = default);
    Task DeleteJobAsync(Guid jobId, CancellationToken ct = default);
    Task DeleteFinishedJobsAsync(CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<TransferSettings> LoadTransferSettingsAsync(CancellationToken ct = default);
    Task SaveTransferSettingsAsync(TransferSettings settings, CancellationToken ct = default);
    Task<HeaderRulesConfig> LoadHeaderRulesAsync(CancellationToken ct = default);
    Task SaveHeaderRulesAsync(HeaderRulesConfig config, CancellationToken ct = default);
    Task<SecurityAndEncryptionConfig> LoadSecurityConfigAsync(CancellationToken ct = default);
    Task SaveSecurityConfigAsync(SecurityAndEncryptionConfig config, CancellationToken ct = default);
    Task<ViewerAndSecuritySettings> LoadViewerSecuritySettingsAsync(CancellationToken ct = default);
    Task SaveViewerSecuritySettingsAsync(ViewerAndSecuritySettings settings, CancellationToken ct = default);
}

public interface IBandwidthThrottler
{
    TransferSettings CurrentSettings { get; }
    void UpdateSettings(TransferSettings settings);
    ValueTask WaitForBudgetAsync(int bytesRequested, CancellationToken ct = default);
}

public interface ISyncEngine
{
    Task<SyncPlan> AnalyzeAsync(
        SyncRequest request,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<int> ExecutePlanAsync(
        SyncPlan plan,
        IReadOnlyList<SyncActionItem> selectedActions,
        CancellationToken ct = default);
}

public interface ICloudFrontService
{
    Task<IReadOnlyList<CloudFrontDistributionSummary>> ListDistributionsAsync(AccountProfile account, CancellationToken ct = default);
    Task<CloudFrontDistributionSummary> CreateS3DistributionAsync(AccountProfile account, CreateCloudFrontDistributionRequest request, CancellationToken ct = default);
    Task SetDistributionEnabledAsync(AccountProfile account, string distributionId, bool enabled, CancellationToken ct = default);
    Task DeleteDistributionAsync(AccountProfile account, string distributionId, CancellationToken ct = default);
    Task<IReadOnlyList<CloudFrontInvalidationSummary>> ListInvalidationsAsync(AccountProfile account, string distributionId, CancellationToken ct = default);
    Task<CloudFrontInvalidationSummary> CreateInvalidationAsync(AccountProfile account, string distributionId, IReadOnlyList<string> paths, CancellationToken ct = default);
}

public interface IIamService
{
    Task<IReadOnlyList<IamUserSummary>> ListUsersAsync(AccountProfile account, CancellationToken ct = default);
    Task<IamUserSummary> CreateUserAsync(AccountProfile account, string userName, string path = "/", CancellationToken ct = default);
    Task DeleteUserAsync(AccountProfile account, string userName, CancellationToken ct = default);

    Task<IReadOnlyList<IamAccessKeySummary>> ListAccessKeysAsync(AccountProfile account, string userName, CancellationToken ct = default);
    Task<IamCreatedAccessKey> CreateAccessKeyAsync(AccountProfile account, string userName, CancellationToken ct = default);
    Task SetAccessKeyStatusAsync(AccountProfile account, string userName, string accessKeyId, bool active, CancellationToken ct = default);
    Task DeleteAccessKeyAsync(AccountProfile account, string userName, string accessKeyId, CancellationToken ct = default);

    Task<IReadOnlyList<IamGroupSummary>> ListGroupsAsync(AccountProfile account, CancellationToken ct = default);
    Task<IamGroupSummary> CreateGroupAsync(AccountProfile account, string groupName, string path = "/", CancellationToken ct = default);
    Task DeleteGroupAsync(AccountProfile account, string groupName, CancellationToken ct = default);
    Task AddUserToGroupAsync(AccountProfile account, string userName, string groupName, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListUserInlinePolicyNamesAsync(AccountProfile account, string userName, CancellationToken ct = default);
    Task<string> GetUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, CancellationToken ct = default);
    Task PutUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, string policyJson, CancellationToken ct = default);
    Task DeleteUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, CancellationToken ct = default);

    Task<BucketShareResult> ShareBucketWithNewSubUserAsync(AccountProfile account, BucketShareRequest request, CancellationToken ct = default);
}

public interface ISecureTempFileManager : IAsyncDisposable
{
    string SessionDirectory { get; }

    Task<string> StageObjectForExternalOpenAsync(
        IS3AccountSession session,
        ObjectAddress address,
        ViewerAndSecuritySettings settings,
        bool requesterPays = false,
        IProgress<long>? progress = null,
        CancellationToken ct = default,
        bool allowSafeInAppExternal = false);

    void CleanupStaleSessions();
}

public interface IThumbnailDiskStore
{
    string ComputeCacheKey(Guid accountId, string bucketName, string key, string? etag, int targetWidth);
    byte[]? TryRead(string cacheKey, TimeSpan ttl);
    void WriteAtomic(string cacheKey, byte[] cleanImageBytes);
    Task EnforceBudgetAsync(long maxBytes, TimeSpan ttl, CancellationToken ct = default);
    Task ClearAllAsync(CancellationToken ct = default);
    (int FileCount, long TotalBytes) GetDiskStats();
}
