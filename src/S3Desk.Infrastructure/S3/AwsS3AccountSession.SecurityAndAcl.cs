using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using CoreLockMode = S3Desk.Core.Models.ObjectLockRetentionMode;

namespace S3Desk.Infrastructure.S3;

public sealed partial class AwsS3AccountSession
{
    public async Task<ObjectAclInfo> GetObjectAclAsync(
        string bucketName,
        string key,
        string? versionId = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.GetObjectAclAsync(new GetObjectAclRequest
            {
                BucketName = bucketName,
                Key = key,
                VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId
            }, ct);

            var info = MapAcl(res.Owner, res.Grants);
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "GetObjectAcl", $"Loaded {info.Grants.Count} ACL grant(s).", bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "GetObjectAcl", ex.Message, bucket: bucketName, key: key, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task PutObjectCannedAclAsync(
        string bucketName,
        string key,
        string cannedAcl,
        string? versionId = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutObjectAclAsync(new PutObjectAclRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId,
            ACL = S3CannedACL.FindValue(cannedAcl.Trim())
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutObjectAcl", $"Applied canned ACL '{cannedAcl}'.", bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task PutObjectAclGrantsAsync(
        string bucketName,
        string key,
        ObjectAclInfo acl,
        string? versionId = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var s3Acl = new S3AccessControlList
        {
            Owner = new Owner { Id = acl.OwnerId, DisplayName = acl.OwnerDisplayName },
            Grants = acl.Grants.Select(ToS3Grant).ToList()
        };

        var res = await _client.PutObjectAclAsync(new PutObjectAclRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId,
            AccessControlPolicy = s3Acl
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutObjectAcl", $"Saved {acl.Grants.Count} custom ACL grant(s).", bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<ObjectAclInfo> GetBucketAclAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.GetBucketAclAsync(new GetBucketAclRequest { BucketName = bucketName }, ct);
        var info = MapAcl(res.Owner, res.Grants);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "GetBucketAcl", $"Loaded {info.Grants.Count} bucket ACL grant(s).", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        return info;
    }

    public async Task PutBucketCannedAclAsync(string bucketName, string cannedAcl, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutBucketAclAsync(new PutBucketAclRequest
        {
            BucketName = bucketName,
            ACL = S3CannedACL.FindValue(cannedAcl.Trim())
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketAcl", $"Applied bucket canned ACL '{cannedAcl}'.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<BucketObjectLockDefaultConfig> GetBucketObjectLockConfigAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetObjectLockConfigurationAsync(new GetObjectLockConfigurationRequest { BucketName = bucketName }, ct);
            var cfg = res.ObjectLockConfiguration;
            var enabled = cfg?.ObjectLockEnabled == ObjectLockEnabled.Enabled;
            var ret = cfg?.Rule?.DefaultRetention;
            var mode = ret?.Mode?.Value switch
            {
                "GOVERNANCE" => CoreLockMode.Governance,
                "COMPLIANCE" => CoreLockMode.Compliance,
                _ => CoreLockMode.None
            };
            return new BucketObjectLockDefaultConfig(enabled, mode, ret?.Days, ret?.Years);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
        {
            return new BucketObjectLockDefaultConfig(false);
        }
    }

    public async Task PutBucketObjectLockConfigAsync(string bucketName, BucketObjectLockDefaultConfig config, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var lockCfg = new ObjectLockConfiguration
        {
            ObjectLockEnabled = ObjectLockEnabled.Enabled
        };

        if (config.DefaultMode != CoreLockMode.None && (config.DefaultDays > 0 || config.DefaultYears > 0))
        {
            lockCfg.Rule = new ObjectLockRule
            {
                DefaultRetention = new DefaultRetention
                {
                    Mode = config.DefaultMode == CoreLockMode.Compliance
                        ? ObjectLockRetentionModeValue(true)
                        : ObjectLockRetentionModeValue(false),
                    Days = config.DefaultDays is > 0 ? config.DefaultDays : null,
                    Years = config.DefaultYears is > 0 ? config.DefaultYears : null
                }
            };
        }

        var res = await _client.PutObjectLockConfigurationAsync(new PutObjectLockConfigurationRequest
        {
            BucketName = bucketName,
            ObjectLockConfiguration = lockCfg
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutObjectLockConfig", "Updated bucket default Object Lock configuration.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<ObjectLockStatus> GetObjectLockStatusAsync(
        string bucketName,
        string key,
        string? versionId = null,
        CancellationToken ct = default)
    {
        var mode = CoreLockMode.None;
        DateTimeOffset? retainUntil = null;
        var legalHold = false;

        try
        {
            var retRes = await _client.GetObjectRetentionAsync(new GetObjectRetentionRequest
            {
                BucketName = bucketName,
                Key = key,
                VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId
            }, ct);

            mode = retRes.Retention?.Mode?.Value switch
            {
                "GOVERNANCE" => CoreLockMode.Governance,
                "COMPLIANCE" => CoreLockMode.Compliance,
                _ => CoreLockMode.None
            };
            if (retRes.Retention?.RetainUntilDate is DateTime dt)
            {
                retainUntil = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            }
        }
        catch (AmazonS3Exception)
        {
            // No retention set or bucket does not have Object Lock enabled
        }

        try
        {
            var lhRes = await _client.GetObjectLegalHoldAsync(new GetObjectLegalHoldRequest
            {
                BucketName = bucketName,
                Key = key,
                VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId
            }, ct);
            legalHold = lhRes.LegalHold?.Status == ObjectLockLegalHoldStatus.On;
        }
        catch (AmazonS3Exception)
        {
            // No legal hold set
        }

        return new ObjectLockStatus(mode, retainUntil, legalHold);
    }

    public async Task PutObjectRetentionAsync(
        string bucketName,
        string key,
        CoreLockMode mode,
        DateTimeOffset retainUntilUtc,
        string? versionId = null,
        bool bypassGovernance = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutObjectRetentionAsync(new PutObjectRetentionRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId,
            BypassGovernanceRetention = bypassGovernance,
            Retention = new ObjectLockRetention
            {
                Mode = mode == CoreLockMode.Compliance
                    ? ObjectLockRetentionModeValue(true)
                    : ObjectLockRetentionModeValue(false),
                RetainUntilDate = retainUntilUtc.UtcDateTime
            }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutObjectRetention",
            $"Applied Object Lock ({mode} until {retainUntilUtc:yyyy-MM-dd}).",
            bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task PutObjectLegalHoldAsync(
        string bucketName,
        string key,
        bool enabled,
        string? versionId = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutObjectLegalHoldAsync(new PutObjectLegalHoldRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId,
            LegalHold = new ObjectLockLegalHold
            {
                Status = enabled ? ObjectLockLegalHoldStatus.On : ObjectLockLegalHoldStatus.Off
            }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutObjectLegalHold",
            enabled ? "Enabled Object Legal Hold (ON)." : "Disabled Object Legal Hold (OFF).",
            bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task UploadStreamWithSecurityAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        UploadSecurityOptions? securityOptions = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        if (securityOptions is null || !securityOptions.HasSecurityOrHeaders)
        {
            await UploadStreamAsync(bucketName, key, content, contentLength, contentType, userMetadata, progress, ct);
            return;
        }

        var sw = Stopwatch.StartNew();
        var effectiveContentType = string.IsNullOrWhiteSpace(contentType)
            ? S3PathHelper.GuessContentType(key)
            : contentType;

        var effectiveLength = contentLength ?? (content.CanSeek ? content.Length - content.Position : (long?)null);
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
                securityOptions);
            return;
        }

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

        ApplyUploadSecurityAndHeaders(req, securityOptions);

        var res = await _client.PutObjectAsync(req, ct);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "SecurePutObject",
            $"Uploaded '{key}' (SSE={securityOptions.SseMode}, Lock={securityOptions.ObjectLockMode}).",
            bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    private void EnsureHttpsForSseC()
    {
        var serviceForcesHttp = !string.IsNullOrWhiteSpace(Profile.ServiceUrl) &&
                                Profile.ServiceUrl.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (!Profile.UseHttps || serviceForcesHttp)
        {
            throw new InvalidOperationException(
                $"SSE-C (Customer-Provided Encryption Keys) requires HTTPS and cannot be transmitted over plaintext HTTP on account '{Profile.DisplayName}'.");
        }
    }

    private (string TrimmedKey, string KeyMd5Base64) PrepareValidatedSseCKey(string rawKeyBase64)
    {
        EnsureHttpsForSseC();
        var trimmedKey = rawKeyBase64.Trim();
        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(trimmedKey);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("SSE-C Customer Key is not valid Base64.", ex);
        }

        try
        {
            if (keyBytes.Length != 32)
            {
                throw new InvalidOperationException(
                    $"SSE-C Customer Key must decode to exactly 32 bytes (256-bit AES key), got {keyBytes.Length} bytes.");
            }

            return (trimmedKey, Convert.ToBase64String(MD5.HashData(keyBytes)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private void ApplyUploadSecurityAndHeaders(PutObjectRequest req, UploadSecurityOptions? securityOptions)
    {
        if (securityOptions is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.CacheControl))
        {
            req.Headers.CacheControl = securityOptions.CacheControl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.ContentDisposition))
        {
            req.Headers.ContentDisposition = securityOptions.ContentDisposition.Trim();
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.ContentEncoding))
        {
            req.Headers.ContentEncoding = securityOptions.ContentEncoding.Trim();
        }

        switch (securityOptions.SseMode)
        {
            case ServerSideEncryptionMode.SseS3:
                req.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
                break;
            case ServerSideEncryptionMode.SseKms:
                req.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
                req.BucketKeyEnabled = securityOptions.UseBucketKey;
                if (!string.IsNullOrWhiteSpace(securityOptions.KmsKeyId))
                {
                    req.ServerSideEncryptionKeyManagementServiceKeyId = securityOptions.KmsKeyId;
                }
                break;
            case ServerSideEncryptionMode.SseC:
                if (string.IsNullOrWhiteSpace(securityOptions.SseCustomerKeyBase64))
                {
                    throw new InvalidOperationException("SSE-C encryption mode is enabled, but no Customer Key is configured.");
                }

                var (trimmedKey, keyMd5) = PrepareValidatedSseCKey(securityOptions.SseCustomerKeyBase64);
                req.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256;
                req.ServerSideEncryptionCustomerProvidedKey = trimmedKey;
                req.ServerSideEncryptionCustomerProvidedKeyMD5 = keyMd5;
                break;
        }

        if (securityOptions.ObjectLockMode != CoreLockMode.None && securityOptions.ObjectLockRetainUntilUtc is DateTimeOffset until)
        {
            req.ObjectLockMode = securityOptions.ObjectLockMode == CoreLockMode.Compliance
                ? ObjectLockMode.Compliance
                : ObjectLockMode.Governance;
            req.ObjectLockRetainUntilDate = until.UtcDateTime;
        }

        if (securityOptions.ObjectLockLegalHold)
        {
            req.ObjectLockLegalHoldStatus = ObjectLockLegalHoldStatus.On;
        }
    }

    private void ApplyUploadSecurityAndHeaders(InitiateMultipartUploadRequest req, UploadSecurityOptions? securityOptions)
    {
        if (securityOptions is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.CacheControl))
        {
            req.Headers.CacheControl = securityOptions.CacheControl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.ContentDisposition))
        {
            req.Headers.ContentDisposition = securityOptions.ContentDisposition.Trim();
        }

        if (!string.IsNullOrWhiteSpace(securityOptions.ContentEncoding))
        {
            req.Headers.ContentEncoding = securityOptions.ContentEncoding.Trim();
        }

        switch (securityOptions.SseMode)
        {
            case ServerSideEncryptionMode.SseS3:
                req.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
                break;
            case ServerSideEncryptionMode.SseKms:
                req.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
                req.BucketKeyEnabled = securityOptions.UseBucketKey;
                if (!string.IsNullOrWhiteSpace(securityOptions.KmsKeyId))
                {
                    req.ServerSideEncryptionKeyManagementServiceKeyId = securityOptions.KmsKeyId;
                }
                break;
            case ServerSideEncryptionMode.SseC:
                if (string.IsNullOrWhiteSpace(securityOptions.SseCustomerKeyBase64))
                {
                    throw new InvalidOperationException("SSE-C encryption mode is enabled, but no Customer Key is configured.");
                }

                var (trimmedKey, keyMd5) = PrepareValidatedSseCKey(securityOptions.SseCustomerKeyBase64);
                req.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256;
                req.ServerSideEncryptionCustomerProvidedKey = trimmedKey;
                req.ServerSideEncryptionCustomerProvidedKeyMD5 = keyMd5;
                break;
        }

        if (securityOptions.ObjectLockMode != CoreLockMode.None && securityOptions.ObjectLockRetainUntilUtc is DateTimeOffset until)
        {
            req.ObjectLockMode = securityOptions.ObjectLockMode == CoreLockMode.Compliance
                ? ObjectLockMode.Compliance
                : ObjectLockMode.Governance;
            req.ObjectLockRetainUntilDate = until.UtcDateTime;
        }

        if (securityOptions.ObjectLockLegalHold)
        {
            req.ObjectLockLegalHoldStatus = ObjectLockLegalHoldStatus.On;
        }
    }

    private void ApplySseCustomerKey(UploadPartRequest req, UploadSecurityOptions? securityOptions)
    {
        if (securityOptions?.SseMode == ServerSideEncryptionMode.SseC)
        {
            if (string.IsNullOrWhiteSpace(securityOptions.SseCustomerKeyBase64))
            {
                throw new InvalidOperationException("SSE-C encryption mode is enabled, but no Customer Key is configured.");
            }

            var (trimmedKey, keyMd5) = PrepareValidatedSseCKey(securityOptions.SseCustomerKeyBase64);
            req.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256;
            req.ServerSideEncryptionCustomerProvidedKey = trimmedKey;
            req.ServerSideEncryptionCustomerProvidedKeyMD5 = keyMd5;
        }
    }

    private void ApplySseCustomerKey(GetObjectMetadataRequest req, string? sseCustomerKeyBase64)
    {
        if (!string.IsNullOrWhiteSpace(sseCustomerKeyBase64))
        {
            var (trimmedKey, keyMd5) = PrepareValidatedSseCKey(sseCustomerKeyBase64);
            req.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256;
            req.ServerSideEncryptionCustomerProvidedKey = trimmedKey;
            req.ServerSideEncryptionCustomerProvidedKeyMD5 = keyMd5;
        }
    }

    private void ApplySseCustomerKey(GetObjectRequest req, string? sseCustomerKeyBase64)
    {
        if (!string.IsNullOrWhiteSpace(sseCustomerKeyBase64))
        {
            var (trimmedKey, keyMd5) = PrepareValidatedSseCKey(sseCustomerKeyBase64);
            req.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256;
            req.ServerSideEncryptionCustomerProvidedKey = trimmedKey;
            req.ServerSideEncryptionCustomerProvidedKeyMD5 = keyMd5;
        }
    }

    private static void ApplyPreservedEncryption(CopyObjectRequest req, GetObjectMetadataResponse sourceMeta)
    {
        if (sourceMeta.ServerSideEncryptionMethod is null ||
            sourceMeta.ServerSideEncryptionMethod == ServerSideEncryptionMethod.None)
        {
            return;
        }

        req.ServerSideEncryptionMethod = sourceMeta.ServerSideEncryptionMethod;
        if (sourceMeta.ServerSideEncryptionMethod == ServerSideEncryptionMethod.AWSKMS)
        {
            if (!string.IsNullOrWhiteSpace(sourceMeta.ServerSideEncryptionKeyManagementServiceKeyId))
            {
                req.ServerSideEncryptionKeyManagementServiceKeyId = sourceMeta.ServerSideEncryptionKeyManagementServiceKeyId;
            }

            if (sourceMeta.BucketKeyEnabled.HasValue)
            {
                req.BucketKeyEnabled = sourceMeta.BucketKeyEnabled.Value;
            }
        }
    }

    private static void ApplyPreservedEncryption(InitiateMultipartUploadRequest req, GetObjectMetadataResponse sourceMeta)
    {
        if (sourceMeta.ServerSideEncryptionMethod is null ||
            sourceMeta.ServerSideEncryptionMethod == ServerSideEncryptionMethod.None)
        {
            return;
        }

        req.ServerSideEncryptionMethod = sourceMeta.ServerSideEncryptionMethod;
        if (sourceMeta.ServerSideEncryptionMethod == ServerSideEncryptionMethod.AWSKMS)
        {
            if (!string.IsNullOrWhiteSpace(sourceMeta.ServerSideEncryptionKeyManagementServiceKeyId))
            {
                req.ServerSideEncryptionKeyManagementServiceKeyId = sourceMeta.ServerSideEncryptionKeyManagementServiceKeyId;
            }

            if (sourceMeta.BucketKeyEnabled.HasValue)
            {
                req.BucketKeyEnabled = sourceMeta.BucketKeyEnabled.Value;
            }
        }
    }

    private static Amazon.S3.ObjectLockRetentionMode ObjectLockRetentionModeValue(bool compliance) =>
        compliance ? Amazon.S3.ObjectLockRetentionMode.Compliance : Amazon.S3.ObjectLockRetentionMode.Governance;

    private static ObjectAclInfo MapAcl(Owner? owner, List<S3Grant>? grants)
    {
        var items = (grants ?? []).Select(g =>
        {
            var type = g.Grantee?.Type?.Value ?? "CanonicalUser";
            var idOrUri = !string.IsNullOrEmpty(g.Grantee?.URI)
                ? g.Grantee.URI
                : !string.IsNullOrEmpty(g.Grantee?.EmailAddress)
                    ? g.Grantee.EmailAddress
                    : g.Grantee?.CanonicalUser ?? string.Empty;

            var display = !string.IsNullOrEmpty(g.Grantee?.DisplayName)
                ? g.Grantee.DisplayName
                : idOrUri.EndsWith("/AllUsers", StringComparison.OrdinalIgnoreCase)
                    ? "Everyone (Public)"
                    : idOrUri.EndsWith("/AuthenticatedUsers", StringComparison.OrdinalIgnoreCase)
                        ? "Authenticated AWS Users"
                        : idOrUri;

            return new AclGrantItem(type, display, idOrUri, g.Permission?.Value ?? "READ");
        }).ToList();

        return new ObjectAclInfo(owner?.DisplayName ?? string.Empty, owner?.Id ?? string.Empty, items);
    }

    private static S3Grant ToS3Grant(AclGrantItem item)
    {
        var grantee = new S3Grantee();
        if (item.GranteeType.Equals("Group", StringComparison.OrdinalIgnoreCase) ||
            item.GranteeIdOrUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            grantee.URI = item.GranteeIdOrUri;
        }
        else if (item.GranteeType.Equals("AmazonCustomerByEmail", StringComparison.OrdinalIgnoreCase) ||
                 item.GranteeIdOrUri.Contains('@'))
        {
            grantee.EmailAddress = item.GranteeIdOrUri;
        }
        else
        {
            grantee.CanonicalUser = item.GranteeIdOrUri;
        }

        return new S3Grant
        {
            Grantee = grantee,
            Permission = S3Permission.FindValue(item.Permission)
        };
    }
}
