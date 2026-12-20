using System.Diagnostics;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.Infrastructure.S3;

public sealed partial class AwsS3AccountSession
{
    public async Task<string> GetBucketPolicyAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucketName }, ct);
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "GetBucketPolicy", "Loaded bucket policy.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
            return res.Policy ?? string.Empty;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchBucketPolicy", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "GetBucketPolicy", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task PutBucketPolicyAsync(string bucketName, string policyJson, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = bucketName, Policy = policyJson }, ct);
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketPolicy", "Updated bucket policy.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "PutBucketPolicy", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task DeleteBucketPolicyAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = bucketName }, ct);
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteBucketPolicy", "Deleted bucket policy.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "DeleteBucketPolicy", ex.Message, bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<BucketPublicAccessBlockConfig> GetPublicAccessBlockAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = bucketName }, ct);
            var cfg = res.PublicAccessBlockConfiguration;
            return new BucketPublicAccessBlockConfig(
                cfg?.BlockPublicAcls ?? false,
                cfg?.IgnorePublicAcls ?? false,
                cfg?.BlockPublicPolicy ?? false,
                cfg?.RestrictPublicBuckets ?? false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
        {
            return new BucketPublicAccessBlockConfig(false, false, false, false);
        }
    }

    public async Task PutPublicAccessBlockAsync(string bucketName, BucketPublicAccessBlockConfig config, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest
        {
            BucketName = bucketName,
            PublicAccessBlockConfiguration = new PublicAccessBlockConfiguration
            {
                BlockPublicAcls = config.BlockPublicAcls,
                IgnorePublicAcls = config.IgnorePublicAcls,
                BlockPublicPolicy = config.BlockPublicPolicy,
                RestrictPublicBuckets = config.RestrictPublicBuckets
            }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutPublicAccessBlock", "Updated Block Public Access settings.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<BucketCorsRuleItem>> GetBucketCorsAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucketName }, ct);
            var rules = res.Configuration?.Rules ?? [];
            return rules.Select(r => new BucketCorsRuleItem
            {
                Id = r.Id ?? string.Empty,
                AllowedOrigins = r.AllowedOrigins ?? [],
                AllowedMethods = r.AllowedMethods ?? [],
                AllowedHeaders = r.AllowedHeaders ?? [],
                ExposeHeaders = r.ExposeHeaders ?? [],
                MaxAgeSeconds = r.MaxAgeSeconds ?? 0
            }).ToList();
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchCORSConfiguration", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    public async Task PutBucketCorsAsync(string bucketName, IReadOnlyList<BucketCorsRuleItem> rules, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (rules.Count == 0)
        {
            await DeleteBucketCorsAsync(bucketName, ct);
            return;
        }

        var res = await _client.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = bucketName,
            Configuration = new CORSConfiguration
            {
                Rules = rules.Select(r => new CORSRule
                {
                    Id = string.IsNullOrWhiteSpace(r.Id) ? null : r.Id,
                    AllowedOrigins = r.AllowedOrigins.ToList(),
                    AllowedMethods = r.AllowedMethods.ToList(),
                    AllowedHeaders = r.AllowedHeaders.ToList(),
                    ExposeHeaders = r.ExposeHeaders.ToList(),
                    MaxAgeSeconds = r.MaxAgeSeconds > 0 ? r.MaxAgeSeconds : null
                }).ToList()
            }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketCors", $"Saved {rules.Count} CORS rule(s).", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task DeleteBucketCorsAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await _client.DeleteCORSConfigurationAsync(new DeleteCORSConfigurationRequest { BucketName = bucketName }, ct);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteBucketCors", "Deleted CORS configuration.", bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, LifecycleRule>> _preservedAdvancedLifecycleRules = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<BucketLifecycleRuleItem>> GetBucketLifecycleAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = bucketName }, ct);
            var rules = res.Configuration?.Rules ?? [];
            var advancedMap = new Dictionary<string, LifecycleRule>(StringComparer.Ordinal);
            var mapped = new List<BucketLifecycleRuleItem>(rules.Count);

            foreach (var r in rules)
            {
                var (prefix, isAdvanced, summary) = AnalyzeLifecycleRule(r);
                var ruleId = string.IsNullOrWhiteSpace(r.Id) ? $"rule-{Guid.NewGuid().ToString("N")[..8]}" : r.Id;
                if (isAdvanced)
                {
                    advancedMap[ruleId] = r;
                }

                var firstTransition = r.Transitions?.FirstOrDefault();
                mapped.Add(new BucketLifecycleRuleItem
                {
                    Id = ruleId,
                    Prefix = prefix,
                    IsEnabled = r.Status == LifecycleRuleStatus.Enabled,
                    TransitionDays = firstTransition?.Days,
                    TransitionStorageClass = firstTransition?.StorageClass?.Value ?? "GLACIER",
                    ExpirationDays = r.Expiration?.Days,
                    NoncurrentVersionExpirationDays = r.NoncurrentVersionExpiration?.NoncurrentDays,
                    AbortIncompleteMultipartDays = r.AbortIncompleteMultipartUpload?.DaysAfterInitiation,
                    HasAdvancedFiltersOrActions = isAdvanced,
                    AdvancedSummary = summary
                });
            }

            _preservedAdvancedLifecycleRules[bucketName] = advancedMap;
            return mapped;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchLifecycleConfiguration", StringComparison.OrdinalIgnoreCase))
        {
            _preservedAdvancedLifecycleRules.TryRemove(bucketName, out _);
            return [];
        }
    }

    public async Task PutBucketLifecycleAsync(string bucketName, IReadOnlyList<BucketLifecycleRuleItem> rules, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (rules.Count == 0)
        {
            await DeleteBucketLifecycleAsync(bucketName, ct);
            _preservedAdvancedLifecycleRules.TryRemove(bucketName, out _);
            return;
        }

        _preservedAdvancedLifecycleRules.TryGetValue(bucketName, out var preservedById);
        if (rules.Any(r => r.HasAdvancedFiltersOrActions) && (preservedById is null || preservedById.Count == 0))
        {
            // Re-fetch live rules so we never lose original Tag/And/Multi-Transition predicates
            await GetBucketLifecycleAsync(bucketName, ct);
            _preservedAdvancedLifecycleRules.TryGetValue(bucketName, out preservedById);
        }

        var awsRules = rules.Select(r =>
        {
            if (r.HasAdvancedFiltersOrActions)
            {
                if (preservedById is not null && preservedById.TryGetValue(r.Id, out var original))
                {
                    // Preserve original Filter, Transitions, NoncurrentVersionTransitions, and Expiration verbatim!
                    original.Status = r.IsEnabled ? LifecycleRuleStatus.Enabled : LifecycleRuleStatus.Disabled;
                    return original;
                }

                throw new InvalidOperationException(
                    $"Lifecycle rule '{r.Id}' contains advanced S3 filters/actions ({r.AdvancedSummary}) whose original definition could not be loaded. Refusing to overwrite with an empty prefix to prevent data loss.");
            }

            var rule = new LifecycleRule
            {
                Id = string.IsNullOrWhiteSpace(r.Id) ? $"rule-{Guid.NewGuid().ToString("N")[..8]}" : r.Id.Trim(),
                Status = r.IsEnabled ? LifecycleRuleStatus.Enabled : LifecycleRuleStatus.Disabled,
                Filter = new LifecycleFilter
                {
                    LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = r.Prefix ?? string.Empty }
                }
            };

            if (r.TransitionDays is > 0)
            {
                rule.Transitions =
                [
                    new LifecycleTransition
                    {
                        Days = r.TransitionDays.Value,
                        StorageClass = S3StorageClass.FindValue(string.IsNullOrWhiteSpace(r.TransitionStorageClass) ? "GLACIER" : r.TransitionStorageClass)
                    }
                ];
            }

            if (r.ExpirationDays is > 0)
            {
                rule.Expiration = new LifecycleRuleExpiration { Days = r.ExpirationDays.Value };
            }

            if (r.NoncurrentVersionExpirationDays is > 0)
            {
                rule.NoncurrentVersionExpiration = new LifecycleRuleNoncurrentVersionExpiration { NoncurrentDays = r.NoncurrentVersionExpirationDays.Value };
            }

            if (r.AbortIncompleteMultipartDays is > 0)
            {
                rule.AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = r.AbortIncompleteMultipartDays.Value };
            }

            return rule;
        }).ToList();

        var res = await _client.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = bucketName,
            Configuration = new LifecycleConfiguration { Rules = awsRules }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketLifecycle", $"Saved {awsRules.Count} Lifecycle rule(s).", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    private static (string Prefix, bool IsAdvanced, string Summary) AnalyzeLifecycleRule(LifecycleRule rule)
    {
        var reasons = new List<string>();
        var prefix = string.Empty;

        var predicate = rule.Filter?.LifecycleFilterPredicate;
        if (predicate is LifecyclePrefixPredicate pp)
        {
            prefix = pp.Prefix ?? string.Empty;
        }
        else if (predicate is LifecycleTagPredicate tp)
        {
            reasons.Add($"Tag({tp.Tag?.Key}={tp.Tag?.Value})");
        }
        else if (predicate is LifecycleAndOperator andOp)
        {
            var tagParts = new List<string>();
            foreach (var operand in andOp.Operands ?? [])
            {
                if (operand is LifecyclePrefixPredicate nestedPrefix && !string.IsNullOrEmpty(nestedPrefix.Prefix))
                {
                    prefix = nestedPrefix.Prefix;
                }
                else if (operand is LifecycleTagPredicate nestedTag)
                {
                    tagParts.Add($"{nestedTag.Tag?.Key}={nestedTag.Tag?.Value}");
                }
                else
                {
                    tagParts.Add(operand.GetType().Name);
                }
            }

            reasons.Add(tagParts.Count > 0 ? $"And({string.Join(", ", tagParts)})" : "AndFilter");
        }
        else if (predicate is not null)
        {
            reasons.Add(predicate.GetType().Name);
        }

        if (rule.Transitions?.Count > 1)
        {
            reasons.Add($"{rule.Transitions.Count} transitions");
        }

        if (rule.Transitions?.Any(t => t.Date.HasValue) == true)
        {
            reasons.Add("date transition");
        }

        if (rule.NoncurrentVersionTransitions?.Count > 0)
        {
            reasons.Add("noncurrent transitions");
        }

        if (rule.NoncurrentVersionExpiration?.NewerNoncurrentVersions is > 0)
        {
            reasons.Add("newer noncurrent count");
        }

        if (rule.Expiration?.ExpiredObjectDeleteMarker == true || rule.Expiration?.Date.HasValue == true)
        {
            reasons.Add("advanced expiration");
        }

        return (prefix, reasons.Count > 0, reasons.Count > 0 ? $"Preserved verbatim: {string.Join("; ", reasons)}" : string.Empty);
    }

    public async Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await _client.DeleteLifecycleConfigurationAsync(new DeleteLifecycleConfigurationRequest { BucketName = bucketName }, ct);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteBucketLifecycle", "Deleted bucket Lifecycle configuration.", bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
    }

    private static readonly HashSet<string> LegacyHyphenWebsiteRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "us-east-1", "us-west-1", "us-west-2", "eu-west-1",
        "ap-southeast-1", "ap-southeast-2", "ap-northeast-1",
        "sa-east-1", "us-gov-west-1"
    };

    public static string BuildAwsWebsiteEndpoint(string bucketName, string region)
    {
        var r = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim();
        var sep = LegacyHyphenWebsiteRegions.Contains(r) ? "-" : ".";
        return $"http://{bucketName.Trim()}.s3-website{sep}{r}.amazonaws.com";
    }

    public async Task<BucketWebsiteConfig> GetBucketWebsiteAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetBucketWebsiteAsync(new GetBucketWebsiteRequest { BucketName = bucketName }, ct);
            var cfg = res.WebsiteConfiguration;
            var endpoint = Profile.ProviderType == StorageProviderType.AwsS3
                ? BuildAwsWebsiteEndpoint(bucketName, Profile.Region)
                : string.Empty;

            return new BucketWebsiteConfig(
                IsEnabled: cfg is not null,
                IndexDocumentSuffix: cfg?.IndexDocumentSuffix ?? "index.html",
                ErrorDocumentKey: cfg?.ErrorDocument ?? "error.html",
                RedirectAllRequestsToHostName: cfg?.RedirectAllRequestsTo?.HostName ?? string.Empty,
                RedirectAllProtocol: cfg?.RedirectAllRequestsTo?.Protocol ?? "https",
                WebsiteEndpointUrl: endpoint);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchWebsiteConfiguration", StringComparison.OrdinalIgnoreCase))
        {
            return new BucketWebsiteConfig(IsEnabled: false);
        }
    }

    public async Task PutBucketWebsiteAsync(string bucketName, BucketWebsiteConfig config, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (!config.IsEnabled)
        {
            await DeleteBucketWebsiteAsync(bucketName, ct);
            return;
        }

        var ws = new WebsiteConfiguration();
        if (!string.IsNullOrWhiteSpace(config.RedirectAllRequestsToHostName))
        {
            ws.RedirectAllRequestsTo = new RoutingRuleRedirect
            {
                HostName = config.RedirectAllRequestsToHostName.Trim(),
                Protocol = string.IsNullOrWhiteSpace(config.RedirectAllProtocol) ? "https" : config.RedirectAllProtocol.Trim()
            };
        }
        else
        {
            ws.IndexDocumentSuffix = string.IsNullOrWhiteSpace(config.IndexDocumentSuffix) ? "index.html" : config.IndexDocumentSuffix.Trim();
            ws.ErrorDocument = string.IsNullOrWhiteSpace(config.ErrorDocumentKey) ? null : config.ErrorDocumentKey.Trim();
        }

        var res = await _client.PutBucketWebsiteAsync(new PutBucketWebsiteRequest
        {
            BucketName = bucketName,
            WebsiteConfiguration = ws
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketWebsite", "Updated Static Website Hosting configuration.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task DeleteBucketWebsiteAsync(string bucketName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await _client.DeleteBucketWebsiteAsync(new DeleteBucketWebsiteRequest { BucketName = bucketName }, ct);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteBucketWebsite", "Disabled Static Website Hosting.", bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<BucketLoggingConfig> GetBucketLoggingAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetBucketLoggingAsync(new GetBucketLoggingRequest { BucketName = bucketName }, ct);
            var cfg = res.BucketLoggingConfig;
            var enabled = !string.IsNullOrWhiteSpace(cfg?.TargetBucketName);
            return new BucketLoggingConfig(enabled, cfg?.TargetBucketName ?? string.Empty, cfg?.TargetPrefix ?? "logs/");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
        {
            return new BucketLoggingConfig(false);
        }
    }

    public async Task PutBucketLoggingAsync(string bucketName, BucketLoggingConfig config, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var loggingConfig = config.IsEnabled
            ? new S3BucketLoggingConfig
            {
                TargetBucketName = config.TargetBucket.Trim(),
                TargetPrefix = config.TargetPrefix ?? string.Empty
            }
            : new S3BucketLoggingConfig();

        var res = await _client.PutBucketLoggingAsync(new PutBucketLoggingRequest
        {
            BucketName = bucketName,
            LoggingConfig = loggingConfig
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketLogging",
            config.IsEnabled ? $"Enabled server access logging -> {config.TargetBucket}/{config.TargetPrefix}." : "Disabled server access logging.",
            bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<BucketTagEntry>> GetBucketTagsAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = bucketName }, ct);
            return (res.TagSet ?? []).Select(t => new BucketTagEntry(t.Key, t.Value)).ToList();
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchTagSet", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    public async Task PutBucketTagsAsync(string bucketName, IReadOnlyList<BucketTagEntry> tags, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (tags.Count == 0)
        {
            await _client.DeleteBucketTaggingAsync(new DeleteBucketTaggingRequest { BucketName = bucketName }, ct);
            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteBucketTagging", "Cleared bucket tags.", bucket: bucketName, durationMs: sw.ElapsedMilliseconds);
            return;
        }

        var res = await _client.PutBucketTaggingAsync(new PutBucketTaggingRequest
        {
            BucketName = bucketName,
            TagSet = tags.Select(t => new Tag { Key = t.Key.Trim(), Value = t.Value.Trim() }).ToList()
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketTagging", $"Saved {tags.Count} bucket tag(s).", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<bool> GetBucketAccelerationAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetBucketAccelerateConfigurationAsync(new GetBucketAccelerateConfigurationRequest { BucketName = bucketName }, ct);
            return res.Status == BucketAccelerateStatus.Enabled;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed)
        {
            return false;
        }
    }

    public async Task PutBucketAccelerationAsync(string bucketName, bool enabled, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.PutBucketAccelerateConfigurationAsync(new PutBucketAccelerateConfigurationRequest
        {
            BucketName = bucketName,
            AccelerateConfiguration = new AccelerateConfiguration
            {
                Status = enabled ? BucketAccelerateStatus.Enabled : BucketAccelerateStatus.Suspended
            }
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketAcceleration",
            enabled ? "Enabled S3 Transfer Acceleration." : "Suspended S3 Transfer Acceleration.",
            bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<BucketVersioningConfig> GetBucketVersioningAsync(string bucketName, CancellationToken ct = default)
    {
        try
        {
            var res = await _client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucketName }, ct);
            var status = res.VersioningConfig?.Status?.Value switch
            {
                "Enabled" => BucketVersioningStatus.Enabled,
                "Suspended" => BucketVersioningStatus.Suspended,
                _ => BucketVersioningStatus.Off
            };
            return new BucketVersioningConfig(status, res.VersioningConfig?.EnableMfaDelete ?? false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed)
        {
            return new BucketVersioningConfig(BucketVersioningStatus.Off);
        }
    }

    public async Task PutBucketVersioningAsync(string bucketName, BucketVersioningConfig config, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var status = config.Status == BucketVersioningStatus.Enabled ? VersionStatus.Enabled : VersionStatus.Suspended;
        var versioningConfig = new S3BucketVersioningConfig { Status = status };
        // CRITICAL: AWSSDK.S3 v4 serializes <MfaDelete>Disabled</MfaDelete> if EnableMfaDelete = false is assigned,
        // which AWS rejects for non-root IAM callers and S3-compatible servers reject with MalformedXML/NotImplemented!
        if (config.MfaDeleteEnabled)
        {
            versioningConfig.EnableMfaDelete = true;
        }

        var res = await _client.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucketName,
            VersioningConfig = versioningConfig
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "PutBucketVersioning", $"Set bucket versioning to {config.Status}.", bucket: bucketName, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<ObjectVersionItem>> ListObjectVersionsAsync(
        string bucketName,
        string prefix,
        int maxKeys = 1000,
        CancellationToken ct = default)
    {
        if (_objectVersionsNotImplemented)
        {
            throw new NotSupportedException(
                $"Object Versioning (ListObjectVersions) is not supported by '{Profile.DisplayName}' (HTTP 501 NotImplemented).");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _client.ListVersionsAsync(new ListVersionsRequest
            {
                BucketName = bucketName,
                Prefix = prefix ?? string.Empty,
                MaxKeys = Math.Clamp(maxKeys, 1, 1000)
            }, ct);

            var list = (res.Versions ?? [])
                .Select(v => new ObjectVersionItem(
                    Profile.Id,
                    bucketName,
                    v.Key ?? string.Empty,
                    v.VersionId ?? "null",
                    v.IsLatest ?? false,
                    v.IsDeleteMarker ?? false,
                    v.Size ?? 0L,
                    v.LastModified is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                    (v.ETag ?? string.Empty).Trim('"'),
                    v.StorageClass?.Value ?? "STANDARD",
                    v.Owner?.DisplayName))
                .OrderByDescending(v => v.IsLatest)
                .ThenByDescending(v => v.LastModifiedUtc)
                .ToList();

            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "ListObjectVersions", $"Loaded {list.Count} version entry(s).", bucket: bucketName, key: prefix, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
            return list;
        }
        catch (AmazonS3Exception ex) when (IsNotImplementedError(ex))
        {
            _objectVersionsNotImplemented = true;
            _logger.LogWarning(
                Profile.Id,
                Profile.DisplayName,
                "ListObjectVersions",
                $"Provider does not implement ListObjectVersions (HTTP {(int)ex.StatusCode}: {ex.Message}). Skipping further version probes for this session.",
                bucket: bucketName,
                key: prefix);
            throw new NotSupportedException(
                $"Object Versioning (ListObjectVersions) is not supported by '{Profile.DisplayName}' (HTTP 501 NotImplemented).",
                ex);
        }
        catch (AmazonS3Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "ListObjectVersions", ex.Message, bucket: bucketName, key: prefix, statusCode: (int)ex.StatusCode, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "ListObjectVersions", ex.Message, bucket: bucketName, key: prefix, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task DeleteObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = versionId
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "DeleteObjectVersion", $"Permanently deleted version '{versionId}'.", bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task RestoreObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var res = await _client.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = bucketName,
            SourceKey = key,
            SourceVersionId = versionId,
            DestinationBucket = bucketName,
            DestinationKey = key
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "RestoreObjectVersion", $"Restored version '{versionId}' as latest.", bucket: bucketName, key: key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task UpdateObjectHeadersAndStorageClassAsync(ObjectHeadersUpdateRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        // Inspect existing object to preserve SSE encryption and detect > 5 GB objects needing Multipart Copy
        GetObjectMetadataResponse? existingMeta = null;
        try
        {
            existingMeta = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = request.BucketName,
                Key = request.Key,
                RequestPayer = Profile.DefaultRequesterPays ? RequestPayer.Requester : null
            }, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode != HttpStatusCode.NotFound)
        {
            // Proceed with single CopyObject if HeadObject is denied
        }

        if (existingMeta is not null && existingMeta.ContentLength > SingleCopyLimitBytes)
        {
            var initReq = new InitiateMultipartUploadRequest
            {
                BucketName = request.BucketName,
                Key = request.Key
            };

            if (!string.IsNullOrWhiteSpace(request.StorageClass))
            {
                initReq.StorageClass = S3StorageClass.FindValue(request.StorageClass.Trim());
            }

            if (!string.IsNullOrWhiteSpace(request.ContentType))
            {
                initReq.ContentType = request.ContentType.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.CacheControl))
            {
                initReq.Headers.CacheControl = request.CacheControl.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.ContentDisposition))
            {
                initReq.Headers.ContentDisposition = request.ContentDisposition.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.ContentEncoding))
            {
                initReq.Headers.ContentEncoding = request.ContentEncoding.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.Expires))
            {
                initReq.Headers["Expires"] = request.Expires.Trim();
            }

            if (request.UserMetadata is not null)
            {
                foreach (var (k, v) in request.UserMetadata)
                {
                    if (!string.IsNullOrWhiteSpace(k))
                    {
                        initReq.Metadata[k.Trim()] = v ?? string.Empty;
                    }
                }
            }

            ApplyPreservedEncryption(initReq, existingMeta);

            var parts = await ExecuteMultipartCopyPartsAsync(
                request.BucketName,
                request.Key,
                request.BucketName,
                request.Key,
                existingMeta.ContentLength,
                initReq,
                ct);

            _logger.LogSuccess(Profile.Id, Profile.DisplayName, "UpdateHeaders/StorageClass",
                $"Updated headers/storage class via Multipart Copy ({parts} part(s), {request.StorageClass ?? "unchanged"}).",
                bucket: request.BucketName, key: request.Key, durationMs: sw.ElapsedMilliseconds);
            return;
        }

        var copyReq = new CopyObjectRequest
        {
            SourceBucket = request.BucketName,
            SourceKey = request.Key,
            DestinationBucket = request.BucketName,
            DestinationKey = request.Key,
            MetadataDirective = S3MetadataDirective.REPLACE
        };

        if (!string.IsNullOrWhiteSpace(request.StorageClass))
        {
            copyReq.StorageClass = S3StorageClass.FindValue(request.StorageClass.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.ContentType))
        {
            copyReq.ContentType = request.ContentType.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.CacheControl))
        {
            copyReq.Headers.CacheControl = request.CacheControl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.ContentDisposition))
        {
            copyReq.Headers.ContentDisposition = request.ContentDisposition.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.ContentEncoding))
        {
            copyReq.Headers.ContentEncoding = request.ContentEncoding.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Expires))
        {
            copyReq.Headers["Expires"] = request.Expires.Trim();
        }

        if (request.UserMetadata is not null)
        {
            foreach (var (k, v) in request.UserMetadata)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    copyReq.Metadata[k.Trim()] = v ?? string.Empty;
                }
            }
        }

        if (existingMeta is not null)
        {
            ApplyPreservedEncryption(copyReq, existingMeta);
        }

        var res = await _client.CopyObjectAsync(copyReq, ct);
        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "UpdateHeaders/StorageClass",
            $"Updated headers/storage class ({request.StorageClass ?? "unchanged"}).",
            bucket: request.BucketName, key: request.Key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task RestoreGlacierObjectAsync(GlacierRestoreRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var tier = request.Tier switch
        {
            GlacierRestoreTier.Bulk => GlacierJobTier.Bulk,
            GlacierRestoreTier.Expedited => GlacierJobTier.Expedited,
            _ => GlacierJobTier.Standard
        };

        var res = await _client.RestoreObjectAsync(new RestoreObjectRequest
        {
            BucketName = request.BucketName,
            Key = request.Key,
            VersionId = request.VersionId,
            Days = Math.Clamp(request.Days, 1, 365),
            Tier = tier
        }, ct);

        _logger.LogSuccess(Profile.Id, Profile.DisplayName, "GlacierRestore",
            $"Initiated Glacier restore ({request.Tier}, {request.Days} day(s)).",
            bucket: request.BucketName, key: request.Key, statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
    }

    public async Task<BucketMetricsSummary> CalculatePrefixMetricsAsync(
        string bucketName,
        string prefix = "",
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
        var sizeByClass = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var countByClass = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long totalObjects = 0;
        long totalBytes = 0;
        string? token = null;

        try
        {
            // Zero-RAM streaming accumulation: never retains an in-memory List<S3ObjectItem> for huge buckets
            do
            {
                ct.ThrowIfCancellationRequested();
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

                    var size = obj.Size ?? 0L;
                    var sc = string.IsNullOrWhiteSpace(obj.StorageClass?.Value) ? "STANDARD" : obj.StorageClass.Value;
                    totalObjects++;
                    totalBytes += size;
                    sizeByClass[sc] = sizeByClass.GetValueOrDefault(sc) + size;
                    countByClass[sc] = countByClass.GetValueOrDefault(sc) + 1;
                }

                token = res.IsTruncated == true ? res.NextContinuationToken : null;
            }
            while (!string.IsNullOrEmpty(token));

            _logger.LogSuccess(
                Profile.Id,
                Profile.DisplayName,
                "CalculateMetrics",
                $"Calculated {totalObjects:N0} object(s), {S3PathHelper.FormatByteSize(totalBytes)} under '{normalizedPrefix}' (streaming).",
                bucket: bucketName,
                key: normalizedPrefix,
                durationMs: sw.ElapsedMilliseconds);

            return new BucketMetricsSummary(bucketName, normalizedPrefix, totalObjects, totalBytes, sizeByClass, countByClass);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(Profile.Id, Profile.DisplayName, "CalculateMetrics", ex.Message, bucket: bucketName, key: normalizedPrefix, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public string GeneratePresignedUrl(
        string bucketName,
        string key,
        PresignedUrlMode mode,
        TimeSpan expiresIn,
        string? versionId = null,
        string? customDomain = null,
        bool useHttps = true,
        PresignedResponseDisposition responseDisposition = PresignedResponseDisposition.Default)
    {
        if (mode == PresignedUrlMode.PublicOrCustomDomain)
        {
            if (!string.IsNullOrWhiteSpace(customDomain))
            {
                return WebUrlFormatter.BuildCustomDomainUrl(customDomain, key, useHttps);
            }

            var scheme = useHttps ? "https" : "http";
            if (!string.IsNullOrWhiteSpace(Profile.ServiceUrl))
            {
                var trimmedService = Profile.ServiceUrl.Trim().TrimEnd('/');
                if (!Profile.ForcePathStyle && Uri.TryCreate(trimmedService, UriKind.Absolute, out var serviceUri))
                {
                    var authority = serviceUri.IsDefaultPort
                        ? $"{bucketName}.{serviceUri.Host}"
                        : $"{bucketName}.{serviceUri.Host}:{serviceUri.Port}";
                    return WebUrlFormatter.BuildCustomDomainUrl($"{scheme}://{authority}", key, useHttps);
                }

                return WebUrlFormatter.BuildCustomDomainUrl($"{trimmedService}/{bucketName}", key, useHttps);
            }

            return WebUrlFormatter.BuildCustomDomainUrl($"{scheme}://{bucketName}.s3.{Profile.Region}.amazonaws.com", key, useHttps);
        }

        var clampedExpiry = expiresIn.TotalMinutes < 1
            ? TimeSpan.FromMinutes(1)
            : expiresIn.TotalDays > 7
                ? TimeSpan.FromDays(7)
                : expiresIn;

        var serviceUrlForcesHttp = !string.IsNullOrWhiteSpace(Profile.ServiceUrl) &&
                                   Profile.ServiceUrl.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        var presignRequest = new GetPreSignedUrlRequest
        {
            BucketName = bucketName,
            Key = key,
            VersionId = string.IsNullOrWhiteSpace(versionId) ? null : versionId,
            Verb = mode == PresignedUrlMode.PresignedPut ? HttpVerb.PUT : HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(clampedExpiry),
            Protocol = useHttps && Profile.UseHttps && !serviceUrlForcesHttp ? Protocol.HTTPS : Protocol.HTTP
        };

        if (mode == PresignedUrlMode.PresignedGet)
        {
            switch (responseDisposition)
            {
                case PresignedResponseDisposition.Inline:
                    presignRequest.ResponseHeaderOverrides.ContentDisposition = "inline";
                    var guessedContentType = S3PathHelper.GuessContentType(key);
                    if (!guessedContentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        presignRequest.ResponseHeaderOverrides.ContentType = guessedContentType;
                    }
                    break;

                case PresignedResponseDisposition.Attachment:
                    presignRequest.ResponseHeaderOverrides.ContentDisposition = BuildSafeAttachmentDisposition(key);
                    break;
            }
        }

        // CRITICAL: Never rewrite the Host of a SigV4 presigned URL to customDomain!
        // SigV4 signs the exact 'host' header; mutating the hostname invalidates the signature with SignatureDoesNotMatch.
        return _client.GetPreSignedURL(presignRequest);
    }

    public static string BuildSafeAttachmentDisposition(string key)
    {
        var rawName = Path.GetFileName((key ?? string.Empty).TrimEnd('/'));
        // Strip CR/LF/NUL/quotes/backslashes/semicolons to eliminate HTTP header injection
        var sanitized = new string(rawName.Where(c => c >= 0x20 && c != '"' && c != '\\' && c != ';').ToArray()).Trim();
        if (string.IsNullOrEmpty(sanitized))
        {
            return "attachment";
        }

        var asciiFallback = new string(sanitized.Select(c => c <= 0x7E ? c : '_').ToArray());
        var encodedUtf8 = Uri.EscapeDataString(sanitized);
        return $"attachment; filename=\"{asciiFallback}\"; filename*=UTF-8''{encodedUtf8}";
    }
}
