using System.Diagnostics;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.Infrastructure.S3;

public sealed partial class AwsS3AccountSession : IS3AccountSession
{
    private const int MultipartThresholdBytes = 16 * 1024 * 1024; // 16 MB
    private const int MultipartPartSizeBytes = 16 * 1024 * 1024;  // 16 MB
    private const long SingleCopyLimitBytes = 5L * 1000 * 1000 * 1000; // Safe 5 GB threshold for single CopyObject
    private const long MultipartCopyChunkBytes = 128L * 1024 * 1024;   // 128 MB per CopyPart chunk

    private readonly AmazonS3Client _client;
    private readonly IActivityLogger _logger;
    private bool _disposed;
    private volatile bool _skipRangeRequests;
    private volatile bool _objectAclNotImplemented;
    private volatile bool _objectVersionsNotImplemented;

    public AccountProfile Profile { get; }
    public AccountConnectionState State { get; private set; } = AccountConnectionState.Disconnected;

    public AwsS3AccountSession(
        AccountProfile profile,
        AccountSecrets secrets,
        IActivityLogger logger,
        IWebProxy? webProxy = null,
        IMfaCodeProvider? mfaCodeProvider = null)
    {
        Profile = profile;
        _logger = logger;
        _client = CreateClient(profile, secrets, webProxy, mfaCodeProvider);
    }

    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        State = AccountConnectionState.Connecting;
        try
        {
            if (Profile.AuthMode == AccountAuthMode.Anonymous && Profile.ExternalBuckets.Count > 0)
            {
                var first = Profile.ExternalBuckets[0];
                await _client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = first.BucketName,
                    Prefix = S3PathHelper.NormalizePrefix(first.Prefix),
                    MaxKeys = 1,
                    RequestPayer = first.IsRequesterPays ? RequestPayer.Requester : null
                }, ct);
            }
            else
            {
                var response = await _client.ListBucketsAsync(new ListBucketsRequest(), ct);
                _ = response.Buckets;
            }

            State = AccountConnectionState.Connected;
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "Connect", "Connection verified.", durationMs: sw.ElapsedMilliseconds);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden && Profile.ExternalBuckets.Count > 0)
        {
            // Account lacks s3:ListAllMyBuckets but has mounted External Buckets (S3 Browser behavior)
            State = AccountConnectionState.Connected;
            _logger.LogWarning(
                Profile.Id,
                Profile.DisplayName,
                "Connect",
                $"ListBuckets denied (403); connected using {Profile.ExternalBuckets.Count} configured External Bucket(s).");
        }
        catch (Exception ex)
        {
            State = AccountConnectionState.Faulted;
            _logger.LogError(
                Profile.Id,
                Profile.DisplayName,
                "Connect",
                ex.Message,
                statusCode: (ex as AmazonS3Exception)?.StatusCode is HttpStatusCode code ? (int)code : null,
                durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<BucketItem>> ListBucketsAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<BucketItem>();
        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Profile.AuthMode != AccountAuthMode.Anonymous)
        {
            try
            {
                var response = await _client.ListBucketsAsync(new ListBucketsRequest(), ct);
                foreach (var b in response.Buckets ?? [])
                {
                    if (string.IsNullOrWhiteSpace(b.BucketName))
                    {
                        continue;
                    }

                    knownNames.Add(b.BucketName);
                    results.Add(new BucketItem(
                        Profile.Id,
                        b.BucketName,
                        b.CreationDate is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                        Profile.Region,
                        IsExternal: false,
                        ExternalPrefix: string.Empty,
                        IsRequesterPays: Profile.DefaultRequesterPays));
                }

                _logger.LogSuccess(
                    Profile.Id,
                    Profile.DisplayName,
                    "ListBuckets",
                    $"Loaded {results.Count} bucket(s).",
                    statusCode: (int)response.HttpStatusCode,
                    durationMs: sw.ElapsedMilliseconds);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden && Profile.ExternalBuckets.Count > 0)
            {
                _logger.LogWarning(
                    Profile.Id,
                    Profile.DisplayName,
                    "ListBuckets",
                    "ListAllMyBuckets denied (403); displaying External Buckets only.");
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    Profile.Id,
                    Profile.DisplayName,
                    "ListBuckets",
                    ex.Message,
                    statusCode: (ex as AmazonS3Exception)?.StatusCode is HttpStatusCode code ? (int)code : null,
                    durationMs: sw.ElapsedMilliseconds);
                throw;
            }
        }

        foreach (var ext in Profile.ExternalBuckets)
        {
            if (knownNames.Contains(ext.BucketName) && string.IsNullOrEmpty(ext.Prefix))
            {
                continue;
            }

            results.Add(new BucketItem(
                Profile.Id,
                ext.BucketName,
                CreationDateUtc: null,
                Region: Profile.Region,
                IsExternal: true,
                ExternalPrefix: S3PathHelper.NormalizePrefix(ext.Prefix),
                IsRequesterPays: ext.IsRequesterPays || Profile.DefaultRequesterPays));
        }

        return results;
    }

    public async Task<bool> CanAccessBucketAsync(
        string bucketName,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        try
        {
            await _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucketName,
                MaxKeys = 1,
                RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
            }, ct);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound
                                           || string.Equals(ex.ErrorCode, "AccessDenied", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    public async Task CreateBucketAsync(string bucketName, string? region = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var req = new PutBucketRequest
            {
                BucketName = bucketName,
                UseClientRegion = string.IsNullOrWhiteSpace(region)
            };

            if (!string.IsNullOrWhiteSpace(region) && !region.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                req.BucketRegionName = region;
            }

            var response = await _client.PutBucketAsync(req, ct);
            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "CreateBucket",
                $"Created bucket '{bucketName}'.",
                bucket: bucketName,
                statusCode: (int)response.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "CreateBucket", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task DeleteBucketAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await _client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = bucketName }, ct);
            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "DeleteBucket",
                $"Deleted bucket '{bucketName}'.",
                bucket: bucketName,
                statusCode: (int)response.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "DeleteBucket", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<ObjectListPage> ListObjectsAsync(
        string bucketName,
        string prefix,
        string? continuationToken = null,
        int maxKeys = 1000,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
        try
        {
            var request = new ListObjectsV2Request
            {
                BucketName = bucketName,
                Prefix = normalizedPrefix,
                Delimiter = "/",
                MaxKeys = Math.Clamp(maxKeys, 1, 1000),
                ContinuationToken = continuationToken,
                RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
            };

            var response = await _client.ListObjectsV2Async(request, ct);
            var items = new List<S3ObjectItem>();

            var prefixes = response.CommonPrefixes ?? [];
            foreach (var commonPrefix in prefixes)
            {
                var display = S3PathHelper.GetDisplayName(commonPrefix, normalizedPrefix);
                if (string.IsNullOrEmpty(display))
                {
                    continue;
                }

                items.Add(new S3ObjectItem(
                    Profile.Id,
                    bucketName,
                    commonPrefix,
                    display,
                    IsPrefix: true,
                    SizeBytes: -1,
                    LastModifiedUtc: null,
                    ETag: string.Empty,
                    StorageClass: "FOLDER"));
            }

            var objects = response.S3Objects ?? [];
            var objectCount = 0;
            foreach (var obj in objects)
            {
                if (string.IsNullOrEmpty(obj.Key) || obj.Key == normalizedPrefix)
                {
                    continue;
                }

                var display = S3PathHelper.GetDisplayName(obj.Key, normalizedPrefix);
                if (string.IsNullOrEmpty(display))
                {
                    continue;
                }

                objectCount++;
                items.Add(new S3ObjectItem(
                    Profile.Id,
                    bucketName,
                    obj.Key,
                    display,
                    IsPrefix: false,
                    SizeBytes: obj.Size ?? 0L,
                    LastModifiedUtc: obj.LastModified is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                    ETag: (obj.ETag ?? string.Empty).Trim('"'),
                    StorageClass: obj.StorageClass?.Value ?? "STANDARD",
                    OwnerDisplayName: obj.Owner?.DisplayName));
            }

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "ListObjectsV2",
                $"Listed {prefixes.Count} folder(s), {objectCount} object(s).",
                bucket: bucketName,
                key: normalizedPrefix,
                statusCode: (int)response.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);

            return new ObjectListPage(
                items,
                response.NextContinuationToken,
                response.IsTruncated ?? false,
                prefixes.Count,
                objectCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                Profile.Id,
                Profile.DisplayName,
                "ListObjectsV2",
                ex.Message,
                bucket: bucketName,
                key: normalizedPrefix,
                statusCode: (ex as AmazonS3Exception)?.StatusCode is HttpStatusCode code ? (int)code : null,
                durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task CreateFolderAsync(string bucketName, string folderKey, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var normalizedKey = S3PathHelper.NormalizePrefix(folderKey);
        try
        {
            var req = new PutObjectRequest
            {
                BucketName = bucketName,
                Key = normalizedKey,
                ContentBody = string.Empty,
                ContentType = "application/x-directory"
            };

            if (Profile.ProviderType != StorageProviderType.AwsS3)
            {
                req.DisablePayloadSigning = true;
            }

            var response = await _client.PutObjectAsync(req, ct);
            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "CreateFolder",
                $"Created folder '{normalizedKey}'.",
                bucket: bucketName,
                key: normalizedKey,
                statusCode: (int)response.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "CreateFolder", ex.Message, bucket: bucketName, key: normalizedKey, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public Task<ObjectDetailedMetadata> GetObjectMetadataAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default) =>
        GetObjectMetadataWithSseCAsync(address, sseCustomerKeyBase64: null, requesterPays, ct);

    public async Task<ObjectDetailedMetadata> GetObjectMetadataWithSseCAsync(
        ObjectAddress address,
        string? sseCustomerKeyBase64,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var req = new GetObjectMetadataRequest
            {
                BucketName = address.BucketName,
                Key = address.Key,
                VersionId = address.VersionId,
                RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
            };

            ApplySseCustomerKey(req, sseCustomerKeyBase64);

            var res = await _client.GetObjectMetadataAsync(req, ct);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (res.Headers is not null)
            {
                foreach (var k in res.Headers.Keys)
                {
                    headers[k] = res.Headers[k];
                }
            }

            var userMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (res.Metadata is not null)
            {
                const string metaPrefix = "x-amz-meta-";
                foreach (var k in res.Metadata.Keys)
                {
                    var normalizedKey = k.StartsWith(metaPrefix, StringComparison.OrdinalIgnoreCase)
                        ? k[metaPrefix.Length..]
                        : k;
                    userMeta[normalizedKey] = res.Metadata[k];
                }
            }

            var storageClass = res.StorageClass?.Value ?? "STANDARD";
            var isGlacier = storageClass.Contains("GLACIER", StringComparison.OrdinalIgnoreCase) ||
                            storageClass.Contains("DEEP_ARCHIVE", StringComparison.OrdinalIgnoreCase);

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "HeadObject",
                $"Loaded metadata ({S3PathHelper.FormatByteSize(res.ContentLength)}).",
                bucket: address.BucketName,
                key: address.Key,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);

            return new ObjectDetailedMetadata(
                address,
                res.Headers?.ContentType ?? S3PathHelper.GuessContentType(address.Key),
                res.ContentLength,
                (res.ETag ?? string.Empty).Trim('"'),
                res.LastModified is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                storageClass,
                res.ServerSideEncryptionMethod?.Value ?? "None",
                res.VersionId,
                res.Headers?.CacheControl,
                res.Headers?.ContentDisposition,
                res.Headers?.ContentEncoding,
                res.ExpiresString,
                headers,
                userMeta,
                isGlacier,
                res.RestoreInProgress ?? false,
                res.RestoreExpiration is DateTime rdt ? new DateTimeOffset(DateTime.SpecifyKind(rdt, DateTimeKind.Utc)) : null);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "HeadObject", ex.Message, bucket: address.BucketName, key: address.Key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<ObjectPreviewSlice> ReadObjectSliceAsync(
        ObjectAddress address,
        int maxBytes = 262_144,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var clampedMax = Math.Max(1, maxBytes);

        try
        {
            if (_skipRangeRequests)
            {
                return await ReadObjectSliceInternalAsync(address, clampedMax, requesterPays, useByteRange: false, sw, ct);
            }

            try
            {
                return await ReadObjectSliceInternalAsync(address, clampedMax, requesterPays, useByteRange: true, sw, ct);
            }
            catch (AmazonS3Exception ex) when (IsRangeRequestRejectedError(ex))
            {
                // Strict SigV4 backends (e.g. Garage) behind proxies/gateways that strip or alter the Range header
                // reject Range GETs with HTTP 400 "signed header `range` is not present". Fall back to a bounded
                // streaming GET without ByteRange so image/text/binary previews and Quick Look still work zero-disk.
                _skipRangeRequests = true;
                _logger.LogWarning(
                    Profile.Id,
                    Profile.DisplayName,
                    "PreviewSlice",
                    $"Range GET rejected (HTTP {(int)ex.StatusCode}: {ex.Message}); falling back to bounded streaming GET without Range header for this session.",
                    bucket: address.BucketName,
                    key: address.Key);

                return await ReadObjectSliceInternalAsync(address, clampedMax, requesterPays, useByteRange: false, sw, ct);
            }
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 0-byte objects legitimately return HTTP 416 for Range: bytes=0-...
            return new ObjectPreviewSlice(address, S3PathHelper.GuessContentType(address.Key), 0, [], false);
        }
        catch (AmazonS3Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "PreviewSlice", ex.Message, bucket: address.BucketName, key: address.Key, statusCode: (int)ex.StatusCode, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "PreviewSlice", ex.Message, bucket: address.BucketName, key: address.Key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task<ObjectPreviewSlice> ReadObjectSliceInternalAsync(
        ObjectAddress address,
        int clampedMax,
        bool requesterPays,
        bool useByteRange,
        Stopwatch sw,
        CancellationToken ct)
    {
        // Single HTTP GET request (with Range when supported, or bounded streaming GET when Range is rejected)
        var req = new GetObjectRequest
        {
            BucketName = address.BucketName,
            Key = address.Key,
            VersionId = address.VersionId,
            ByteRange = useByteRange ? new ByteRange(0, clampedMax - 1) : null,
            RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
        };

        using var res = await _client.GetObjectAsync(req, ct);
        var contentType = res.Headers?.ContentType ?? S3PathHelper.GuessContentType(address.Key);

        using var ms = new MemoryStream(Math.Min(clampedMax, 262_144));
        var buffer = new byte[32_768];
        var totalRead = 0;
        while (totalRead < clampedMax)
        {
            var toRead = Math.Min(buffer.Length, clampedMax - totalRead);
            var read = await res.ResponseStream.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        var data = ms.ToArray();
        var totalSize = (useByteRange ? ParseTotalLengthFromContentRange(res.ContentRange) : null)
                        ?? Math.Max(res.ContentLength, data.Length);

        _logger.LogSuccess(
            Profile.Id,
            Profile.DisplayName,
            "PreviewSlice",
            useByteRange
                ? $"Fetched preview slice ({S3PathHelper.FormatByteSize(data.Length)} of {S3PathHelper.FormatByteSize(totalSize)})."
                : $"Fetched preview stream ({S3PathHelper.FormatByteSize(data.Length)} of {S3PathHelper.FormatByteSize(totalSize)}, without Range header).",
            bucket: address.BucketName,
            key: address.Key,
            statusCode: (int)res.HttpStatusCode,
            durationMs: sw.ElapsedMilliseconds);

        return new ObjectPreviewSlice(
            address,
            contentType,
            totalSize,
            data,
            IsTruncated: totalSize > data.Length);
    }

    public static bool IsRangeRequestRejectedError(AmazonS3Exception ex)
    {
        if (ex.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented))
        {
            return false;
        }

        var msg = ex.Message ?? string.Empty;
        return msg.Contains("range", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ex.ErrorCode, "InvalidRange", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ex.ErrorCode, "NotImplemented", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNotImplementedError(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotImplemented ||
        string.Equals(ex.ErrorCode, "NotImplemented", StringComparison.OrdinalIgnoreCase);

    private static long? ParseTotalLengthFromContentRange(string? contentRange)
    {
        // Standard RFC 9110 format: "bytes 0-262143/1048576"
        if (string.IsNullOrWhiteSpace(contentRange))
        {
            return null;
        }

        var slashIdx = contentRange.LastIndexOf('/');
        if (slashIdx < 0 || slashIdx + 1 >= contentRange.Length)
        {
            return null;
        }

        return long.TryParse(contentRange[(slashIdx + 1)..].Trim(), out var total) && total >= 0
            ? total
            : null;
    }

    public async Task<Stream> OpenReadStreamAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var req = new GetObjectRequest
        {
            BucketName = address.BucketName,
            Key = address.Key,
            VersionId = address.VersionId,
            RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
        };

        var response = await _client.GetObjectAsync(req, ct);
        return new ResponseOwningStream(response);
    }

    public Task<Stream> OpenReadRangeStreamAsync(
        ObjectAddress address,
        long startByte,
        long endByteInclusive,
        bool requesterPays = false,
        CancellationToken ct = default) =>
        OpenReadRangeStreamWithSseCAsync(address, startByte, endByteInclusive, sseCustomerKeyBase64: null, requesterPays, ct);

    public async Task<Stream> OpenReadRangeStreamWithSseCAsync(
        ObjectAddress address,
        long startByte,
        long endByteInclusive,
        string? sseCustomerKeyBase64,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        if (_skipRangeRequests && startByte == 0)
        {
            return await OpenReadStreamWithoutRangeAsync(address, sseCustomerKeyBase64, requesterPays, ct);
        }

        var req = new GetObjectRequest
        {
            BucketName = address.BucketName,
            Key = address.Key,
            VersionId = address.VersionId,
            ByteRange = new ByteRange(startByte, endByteInclusive),
            RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
        };

        ApplySseCustomerKey(req, sseCustomerKeyBase64);

        try
        {
            var response = await _client.GetObjectAsync(req, ct);
            return new ResponseOwningStream(response);
        }
        catch (AmazonS3Exception ex) when (IsRangeRequestRejectedError(ex))
        {
            _skipRangeRequests = true;
            _logger.LogWarning(
                Profile.Id,
                Profile.DisplayName,
                "DownloadRange",
                $"Range GET rejected (HTTP {(int)ex.StatusCode}: {ex.Message}); falling back to streaming GET without Range header for this session.",
                bucket: address.BucketName,
                key: address.Key);

            if (startByte == 0)
            {
                return await OpenReadStreamWithoutRangeAsync(address, sseCustomerKeyBase64, requesterPays, ct);
            }

            throw;
        }
    }

    private async Task<Stream> OpenReadStreamWithoutRangeAsync(
        ObjectAddress address,
        string? sseCustomerKeyBase64,
        bool requesterPays,
        CancellationToken ct)
    {
        var req = new GetObjectRequest
        {
            BucketName = address.BucketName,
            Key = address.Key,
            VersionId = address.VersionId,
            RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
        };

        ApplySseCustomerKey(req, sseCustomerKeyBase64);
        var response = await _client.GetObjectAsync(req, ct);
        return new ResponseOwningStream(response);
    }

    public async Task<string> InitiateMultipartUploadAsync(
        string bucketName,
        string key,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        UploadSecurityOptions? securityOptions = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var req = new InitiateMultipartUploadRequest
            {
                BucketName = bucketName,
                Key = key,
                ContentType = string.IsNullOrWhiteSpace(contentType) ? S3PathHelper.GuessContentType(key) : contentType
            };

            if (userMetadata is not null)
            {
                foreach (var (mk, mv) in userMetadata)
                {
                    req.Metadata[mk] = mv;
                }
            }

            ApplyUploadSecurityAndHeaders(req, securityOptions);

            var res = await _client.InitiateMultipartUploadAsync(req, ct);
            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "InitiateMultipart",
                $"Initiated multipart upload '{key}' (UploadId: {res.UploadId[..Math.Min(12, res.UploadId.Length)]}...).",
                bucket: bucketName,
                key: key,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);

            return res.UploadId;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "InitiateMultipart", ex.Message, bucket: bucketName, key: key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public Task<UploadedPartInfo> UploadPartAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumber,
        Stream partStream,
        long partSize,
        CancellationToken ct = default) =>
        UploadPartAsync(bucketName, key, uploadId, partNumber, partStream, partSize, securityOptions: null, ct);

    public async Task<UploadedPartInfo> UploadPartAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumber,
        Stream partStream,
        long partSize,
        UploadSecurityOptions? securityOptions,
        CancellationToken ct = default)
    {
        var req = new UploadPartRequest
        {
            BucketName = bucketName,
            Key = key,
            UploadId = uploadId,
            PartNumber = partNumber,
            PartSize = partSize,
            InputStream = partStream
        };

        if (Profile.ProviderType != StorageProviderType.AwsS3)
        {
            req.DisablePayloadSigning = true;
        }

        ApplySseCustomerKey(req, securityOptions);

        var res = await _client.UploadPartAsync(req, ct);
        return new UploadedPartInfo(partNumber, (res.ETag ?? string.Empty).Trim('"'), partSize);
    }

    public async Task<string> CompleteMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        IReadOnlyList<UploadedPartInfo> parts,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = bucketName,
                Key = key,
                UploadId = uploadId,
                PartETags = parts
                    .OrderBy(p => p.PartNumber)
                    .Select(p => new PartETag(p.PartNumber, p.ETag))
                    .ToList()
            }, ct);

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "CompleteMultipart",
                $"Completed multipart upload '{key}' ({parts.Count} part(s)).",
                bucket: bucketName,
                key: key,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);

            return (res.ETag ?? string.Empty).Trim('"');
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "CompleteMultipart", ex.Message, bucket: bucketName, key: key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task AbortMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = bucketName,
                Key = key,
                UploadId = uploadId
            }, ct);

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "AbortMultipart",
                $"Aborted incomplete multipart upload for '{key}'.",
                bucket: bucketName,
                key: key,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "AbortMultipart", ex.Message, bucket: bucketName, key: key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<IncompleteMultipartUploadInfo>> ListIncompleteMultipartUploadsAsync(
        string bucketName,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<IncompleteMultipartUploadInfo>();
        string? keyMarker = null;
        string? uploadIdMarker = null;

        try
        {
            do
            {
                var res = await _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
                {
                    BucketName = bucketName,
                    KeyMarker = keyMarker,
                    UploadIdMarker = uploadIdMarker,
                    MaxUploads = 1000
                }, ct);

                foreach (var u in res.MultipartUploads ?? [])
                {
                    if (string.IsNullOrEmpty(u.Key) || string.IsNullOrEmpty(u.UploadId))
                    {
                        continue;
                    }

                    results.Add(new IncompleteMultipartUploadInfo(
                        Profile.Id,
                        bucketName,
                        u.Key,
                        u.UploadId,
                        u.Initiated is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                        u.StorageClass?.Value ?? "STANDARD",
                        u.Initiator?.DisplayName));
                }

                if (res.IsTruncated == true)
                {
                    keyMarker = res.NextKeyMarker;
                    uploadIdMarker = res.NextUploadIdMarker;
                }
                else
                {
                    keyMarker = null;
                    uploadIdMarker = null;
                }
            }
            while (!string.IsNullOrEmpty(keyMarker) || !string.IsNullOrEmpty(uploadIdMarker));

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "ListMultipartUploads",
                $"Found {results.Count} incomplete multipart upload(s).",
                bucket: bucketName,
                durationMs: sw.ElapsedMilliseconds);

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "ListMultipartUploads", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(
        string bucketName,
        string prefix,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
        var items = new List<S3ObjectItem>();
        string? token = null;

        try
        {
            do
            {
                var res = await _client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = bucketName,
                    Prefix = normalizedPrefix,
                    MaxKeys = 1000,
                    ContinuationToken = token,
                    RequestPayer = (requesterPays || Profile.DefaultRequesterPays) ? RequestPayer.Requester : null
                }, ct);

                foreach (var obj in res.S3Objects ?? [])
                {
                    if (string.IsNullOrEmpty(obj.Key) || obj.Key.EndsWith('/'))
                    {
                        continue;
                    }

                    var relName = !string.IsNullOrEmpty(normalizedPrefix) && obj.Key.StartsWith(normalizedPrefix, StringComparison.Ordinal)
                        ? obj.Key[normalizedPrefix.Length..]
                        : obj.Key;

                    items.Add(new S3ObjectItem(
                        Profile.Id,
                        bucketName,
                        obj.Key,
                        relName,
                        IsPrefix: false,
                        SizeBytes: obj.Size ?? 0L,
                        LastModifiedUtc: obj.LastModified is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                        ETag: (obj.ETag ?? string.Empty).Trim('"'),
                        StorageClass: obj.StorageClass?.Value ?? "STANDARD",
                        OwnerDisplayName: obj.Owner?.DisplayName));
                }

                token = res.IsTruncated == true ? res.NextContinuationToken : null;
            }
            while (!string.IsNullOrEmpty(token));

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "ListRecursive",
                $"Enumerated {items.Count} object(s) under '{normalizedPrefix}'.",
                bucket: bucketName,
                key: normalizedPrefix,
                durationMs: sw.ElapsedMilliseconds);

            return items;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "ListRecursive", ex.Message, bucket: bucketName, key: normalizedPrefix, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task UploadStreamAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var effectiveContentType = string.IsNullOrWhiteSpace(contentType)
            ? S3PathHelper.GuessContentType(key)
            : contentType;

        try
        {
            var effectiveLength = contentLength ?? (content.CanSeek ? content.Length - content.Position : (long?)null);

            // Use multipart upload for large or non-seekable streams (> 16 MB or unknown length)
            if (effectiveLength is null || effectiveLength > MultipartThresholdBytes || !content.CanSeek)
            {
                await UploadViaMultipartOrBufferedSingleAsync(
                    bucketName,
                    key,
                    content,
                    effectiveContentType,
                    userMetadata,
                    progress,
                    ct,
                    securityOptions: null,
                    expectedTotalBytes: effectiveLength);
            }
            else
            {
                await using var tracked = new ProgressReportingStream(content, progress, leaveOpen: true);
                var req = new PutObjectRequest
                {
                    BucketName = bucketName,
                    Key = key,
                    InputStream = tracked,
                    AutoCloseStream = false,
                    ContentType = effectiveContentType
                };

                if (Profile.ProviderType != StorageProviderType.AwsS3)
                {
                    req.DisablePayloadSigning = true;
                }

                if (userMetadata is not null)
                {
                    foreach (var (mk, mv) in userMetadata)
                    {
                        req.Metadata[mk] = mv;
                    }
                }

                var res = await _client.PutObjectAsync(req, ct);
                _logger.LogSuccess(
                    Profile.Id,
                    Profile.DisplayName,
                    "PutObject",
                    $"Uploaded '{key}' ({S3PathHelper.FormatByteSize(effectiveLength.Value)}).",
                    bucket: bucketName,
                    key: key,
                    statusCode: (int)res.HttpStatusCode,
                    durationMs: sw.ElapsedMilliseconds);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "Upload", ex.Message, bucket: bucketName, key: key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task ServerSideCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            GetObjectMetadataResponse? sourceMeta = null;
            try
            {
                sourceMeta = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = sourceBucket,
                    Key = sourceKey,
                    RequestPayer = Profile.DefaultRequesterPays ? RequestPayer.Requester : null
                }, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode != HttpStatusCode.NotFound)
            {
                // Some restricted policies allow CopyObject without HeadObject; fall back to single CopyObject
            }

            if (sourceMeta is not null && sourceMeta.ContentLength > SingleCopyLimitBytes)
            {
                var initReq = new InitiateMultipartUploadRequest
                {
                    BucketName = destinationBucket,
                    Key = destinationKey,
                    ContentType = sourceMeta.Headers?.ContentType ?? S3PathHelper.GuessContentType(destinationKey)
                };

                if (!string.IsNullOrWhiteSpace(sourceMeta.Headers?.CacheControl))
                {
                    initReq.Headers.CacheControl = sourceMeta.Headers.CacheControl;
                }

                if (!string.IsNullOrWhiteSpace(sourceMeta.Headers?.ContentDisposition))
                {
                    initReq.Headers.ContentDisposition = sourceMeta.Headers.ContentDisposition;
                }

                if (!string.IsNullOrWhiteSpace(sourceMeta.Headers?.ContentEncoding))
                {
                    initReq.Headers.ContentEncoding = sourceMeta.Headers.ContentEncoding;
                }

                if (!string.IsNullOrWhiteSpace(sourceMeta.ExpiresString))
                {
                    initReq.Headers["Expires"] = sourceMeta.ExpiresString;
                }

                if (sourceMeta.Metadata is not null)
                {
                    foreach (var mk in sourceMeta.Metadata.Keys)
                    {
                        initReq.Metadata[mk] = sourceMeta.Metadata[mk];
                    }
                }

                ApplyPreservedEncryption(initReq, sourceMeta);

                var partCount = await ExecuteMultipartCopyPartsAsync(
                    sourceBucket,
                    sourceKey,
                    destinationBucket,
                    destinationKey,
                    sourceMeta.ContentLength,
                    initReq,
                    ct);

                _logger.LogSuccess(
                    Profile.Id,
                    Profile.DisplayName,
                    "MultipartCopyObject",
                    $"Multipart server-side copied '{sourceBucket}/{sourceKey}' -> '{destinationBucket}/{destinationKey}' ({S3PathHelper.FormatByteSize(sourceMeta.ContentLength)}, {partCount} part(s)).",
                    bucket: destinationBucket,
                    key: destinationKey,
                    durationMs: sw.ElapsedMilliseconds);
                return;
            }

            var req = new CopyObjectRequest
            {
                SourceBucket = sourceBucket,
                SourceKey = sourceKey,
                DestinationBucket = destinationBucket,
                DestinationKey = destinationKey
            };

            var appliedEncryption = false;
            if (sourceMeta is not null)
            {
                ApplyPreservedEncryption(req, sourceMeta);
                appliedEncryption = req.ServerSideEncryptionMethod is not null &&
                                    req.ServerSideEncryptionMethod != ServerSideEncryptionMethod.None;
            }

            CopyObjectResponse res;
            try
            {
                res = await _client.CopyObjectAsync(req, ct);
            }
            catch (AmazonS3Exception ex) when (appliedEncryption && ex.StatusCode == HttpStatusCode.BadRequest)
            {
                // Some S3-compatible providers (Ceph RGW, vStorage, R2, MinIO) reject explicit x-amz-server-side-encryption
                // headers on CopyObject with 400 InvalidArgument even when HeadObject reported SSE; retry bare CopyObject.
                var bareReq = new CopyObjectRequest
                {
                    SourceBucket = sourceBucket,
                    SourceKey = sourceKey,
                    DestinationBucket = destinationBucket,
                    DestinationKey = destinationKey
                };
                res = await _client.CopyObjectAsync(bareReq, ct);
            }

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "CopyObject",
                $"Server-side copied '{sourceBucket}/{sourceKey}' -> '{destinationBucket}/{destinationKey}'.",
                bucket: destinationBucket,
                key: destinationKey,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                Profile.Id,
                Profile.DisplayName,
                "CopyObject",
                ex.Message,
                bucket: destinationBucket,
                key: destinationKey,
                statusCode: (ex as AmazonS3Exception)?.StatusCode is HttpStatusCode errCode ? (int)errCode : null,
                durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task<int> ExecuteMultipartCopyPartsAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        long totalLength,
        InitiateMultipartUploadRequest initReq,
        CancellationToken ct)
    {
        var initRes = await _client.InitiateMultipartUploadAsync(initReq, ct);
        var uploadId = initRes.UploadId;
        var partETags = new List<PartETag>();

        try
        {
            long firstByte = 0;
            var partNumber = 1;
            while (firstByte < totalLength)
            {
                var lastByte = Math.Min(firstByte + MultipartCopyChunkBytes - 1, totalLength - 1);
                var copyPartRes = await _client.CopyPartAsync(new CopyPartRequest
                {
                    SourceBucket = sourceBucket,
                    SourceKey = sourceKey,
                    DestinationBucket = destinationBucket,
                    DestinationKey = destinationKey,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    FirstByte = firstByte,
                    LastByte = lastByte
                }, ct);

                partETags.Add(new PartETag(partNumber, copyPartRes.ETag));
                firstByte = lastByte + 1;
                partNumber++;
            }

            await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = destinationBucket,
                Key = destinationKey,
                UploadId = uploadId,
                PartETags = partETags
            }, ct);

            return partETags.Count;
        }
        catch
        {
            try
            {
                await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                {
                    BucketName = destinationBucket,
                    Key = destinationKey,
                    UploadId = uploadId
                }, CancellationToken.None);
            }
            catch
            {
                // Best-effort abort on failure
            }

            throw;
        }
    }

    public async Task<int> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<string> keys,
        CancellationToken ct = default)
    {
        if (keys.Count == 0)
        {
            return 0;
        }

        var sw = Stopwatch.StartNew();
        var totalDeleted = 0;

        try
        {
            foreach (var chunk in keys.Chunk(1000))
            {
                var req = new DeleteObjectsRequest
                {
                    BucketName = bucketName,
                    Objects = chunk.Select(k => new KeyVersion { Key = k }).ToList(),
                    Quiet = true
                };

                var res = await _client.DeleteObjectsAsync(req, ct);
                totalDeleted += chunk.Length - (res.DeleteErrors?.Count ?? 0);
            }

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "DeleteObjects",
                $"Deleted {totalDeleted} object(s).",
                bucket: bucketName,
                durationMs: sw.ElapsedMilliseconds);

            return totalDeleted;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "DeleteObjects", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task UploadViaMultipartOrBufferedSingleAsync(
        string bucketName,
        string key,
        Stream content,
        string contentType,
        IReadOnlyDictionary<string, string>? userMetadata,
        IProgress<long>? progress,
        CancellationToken ct,
        UploadSecurityOptions? securityOptions = null,
        long? expectedTotalBytes = null)
    {
        var sw = Stopwatch.StartNew();
        // Dynamically widen part size above 160 GB so 10,000-part S3 limit supports streaming up to 5 TB
        var dynamicPartSize = MultipartPartSizeBytes;
        if (expectedTotalBytes is long totalLen && totalLen > (long)MultipartPartSizeBytes * 10_000L)
        {
            dynamicPartSize = (int)Math.Min(512L * 1024 * 1024, Math.Ceiling((double)totalLen / 10_000.0));
        }

        var partBuffer = new byte[dynamicPartSize];
        var firstRead = await ReadExactOrEofAsync(content, partBuffer, ct);

        // Entire payload fit into one chunk -> single PutObject call (100% compatible with all S3 providers)
        if (firstRead < dynamicPartSize)
        {
            using var ms = new MemoryStream(partBuffer, 0, firstRead, writable: false);
            var req = new PutObjectRequest
            {
                BucketName = bucketName,
                Key = key,
                InputStream = ms,
                ContentType = contentType
            };

            if (Profile.ProviderType != StorageProviderType.AwsS3)
            {
                req.DisablePayloadSigning = true;
            }

            if (userMetadata is not null)
            {
                foreach (var (mk, mv) in userMetadata)
                {
                    req.Metadata[mk] = mv;
                }
            }

            ApplyUploadSecurityAndHeaders(req, securityOptions);

            var res = await _client.PutObjectAsync(req, ct);
            progress?.Report(firstRead);

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "PutObject",
                $"Uploaded '{key}' ({S3PathHelper.FormatByteSize(firstRead)}).",
                bucket: bucketName,
                key: key,
                statusCode: (int)res.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
            return;
        }

        // Multipart stream upload (zero temporary disk usage)
        var initReq = new InitiateMultipartUploadRequest
        {
            BucketName = bucketName,
            Key = key,
            ContentType = contentType
        };

        if (userMetadata is not null)
        {
            foreach (var (mk, mv) in userMetadata)
            {
                initReq.Metadata[mk] = mv;
            }
        }

        ApplyUploadSecurityAndHeaders(initReq, securityOptions);

        var initRes = await _client.InitiateMultipartUploadAsync(initReq, ct);
        var uploadId = initRes.UploadId;
        var partETags = new List<PartETag>();
        long totalSent = 0;
        var partNumber = 1;

        try
        {
            var currentBytes = firstRead;
            while (currentBytes > 0)
            {
                using var partStream = new MemoryStream(partBuffer, 0, currentBytes, writable: false);
                var uploadPartReq = new UploadPartRequest
                {
                    BucketName = bucketName,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    PartSize = currentBytes,
                    InputStream = partStream
                };

                if (Profile.ProviderType != StorageProviderType.AwsS3)
                {
                    uploadPartReq.DisablePayloadSigning = true;
                }

                ApplySseCustomerKey(uploadPartReq, securityOptions);

                var uploadPartRes = await _client.UploadPartAsync(uploadPartReq, ct);
                partETags.Add(new PartETag(partNumber, uploadPartRes.ETag));

                totalSent += currentBytes;
                progress?.Report(totalSent);

                partNumber++;
                currentBytes = await ReadExactOrEofAsync(content, partBuffer, ct);
            }

            var completeRes = await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = bucketName,
                Key = key,
                UploadId = uploadId,
                PartETags = partETags
            }, ct);

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "MultipartUpload",
                $"Uploaded '{key}' in {partETags.Count} part(s) ({S3PathHelper.FormatByteSize(totalSent)}).",
                bucket: bucketName,
                key: key,
                statusCode: (int)completeRes.HttpStatusCode,
                durationMs: sw.ElapsedMilliseconds);
        }
        catch
        {
            try
            {
                await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                {
                    BucketName = bucketName,
                    Key = key,
                    UploadId = uploadId
                }, CancellationToken.None);
            }
            catch
            {
                // Best-effort abort of incomplete multipart upload
            }

            throw;
        }
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static AmazonS3Client CreateClient(
        AccountProfile profile,
        AccountSecrets secrets,
        IWebProxy? webProxy,
        IMfaCodeProvider? mfaCodeProvider)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = profile.ForcePathStyle,
            UseHttp = !profile.UseHttps,
            Timeout = TimeSpan.FromMinutes(10),
            MaxErrorRetry = 3
        };

        if (webProxy is not null)
        {
            config.SetWebProxy(webProxy);
        }

        var isCustomEndpoint = !string.IsNullOrWhiteSpace(profile.ServiceUrl) ||
                               profile.ProviderType != StorageProviderType.AwsS3;

        if (!string.IsNullOrWhiteSpace(profile.ServiceUrl))
        {
            config.ServiceURL = profile.ServiceUrl.Trim();
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(profile.Region) ? "us-east-1" : profile.Region.Trim();
            config.UseHttp = profile.ServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var regionName = string.IsNullOrWhiteSpace(profile.Region) ? "us-east-1" : profile.Region.Trim();
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(regionName);
        }

        // Prevent AWSSDK v4 automatic flexible CRC32 checksum headers from breaking R2 / MinIO / B2 / Wasabi
        if (isCustomEndpoint)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }

        AWSCredentials credentials = Aws.AwsCredentialFactory.ResolveCredentials(
            profile,
            secrets,
            mfaCodeProvider,
            webProxy);

        // AWSSDK.S3 4.0.0 GetPreSignedURLInternal resolves credentials through Config.DefaultAWSCredentials;
        // setting it explicitly guarantees presigning works on all AWS & S3-compatible accounts without ~/.aws/credentials.
        config.DefaultAWSCredentials = credentials;

        return new AmazonS3Client(credentials, config);
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            State = AccountConnectionState.Disconnected;
            _client.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class ResponseOwningStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            response.Dispose();
            await base.DisposeAsync();
        }
    }
}
