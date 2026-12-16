using System.Diagnostics;
using Amazon;
using Amazon.CloudFront;
using Amazon.CloudFront.Model;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;

namespace S3Desk.Infrastructure.Aws;

public sealed class AwsCloudFrontService(
    ICredentialVault vault,
    IActivityLogger logger,
    IBandwidthThrottler? settingsProvider = null,
    IMfaCodeProvider? mfaCodeProvider = null) : ICloudFrontService
{
    public async Task<IReadOnlyList<CloudFrontDistributionSummary>> ListDistributionsAsync(
        AccountProfile account,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        var results = new List<CloudFrontDistributionSummary>();
        string? marker = null;

        try
        {
            do
            {
                var res = await client.ListDistributionsAsync(new ListDistributionsRequest { Marker = marker }, ct);
                var list = res.DistributionList;
                foreach (var d in list?.Items ?? [])
                {
                    var origins = (d.Origins?.Items ?? []).Select(o => o.DomainName ?? string.Empty).Where(s => !string.IsNullOrEmpty(s)).ToList();
                    var aliases = (d.Aliases?.Items ?? []).ToList();

                    results.Add(new CloudFrontDistributionSummary(
                        d.Id ?? string.Empty,
                        d.DomainName ?? string.Empty,
                        d.Status ?? string.Empty,
                        d.Enabled ?? false,
                        d.Comment ?? string.Empty,
                        origins,
                        aliases,
                        string.Empty,
                        d.LastModifiedTime is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                        d.PriceClass?.Value ?? "PriceClass_All"));
                }

                marker = list?.IsTruncated == true ? list.NextMarker : null;
            }
            while (!string.IsNullOrEmpty(marker));

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:ListDistributions",
                $"Loaded {results.Count} CloudFront distribution(s).", durationMs: sw.ElapsedMilliseconds);
            return results;
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:ListDistributions", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<CloudFrontDistributionSummary> CreateS3DistributionAsync(
        AccountProfile account,
        CreateCloudFrontDistributionRequest request,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);

        try
        {
            var originId = $"S3-{request.OriginDomainName.Trim()}";
            var origin = new Origin
            {
                Id = originId,
                DomainName = request.OriginDomainName.Trim(),
                S3OriginConfig = new S3OriginConfig { OriginAccessIdentity = string.Empty }
            };

            if (!string.IsNullOrWhiteSpace(request.OriginAccessControlId))
            {
                origin.OriginAccessControlId = request.OriginAccessControlId.Trim();
            }

            var aliases = request.Aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var acmArn = string.IsNullOrWhiteSpace(request.AcmCertificateArn) ? null : request.AcmCertificateArn.Trim();

            if (aliases.Count > 0 && string.IsNullOrEmpty(acmArn))
            {
                throw new ArgumentException(
                    "An AWS Certificate Manager (ACM) certificate ARN in us-east-1 is required when specifying custom CNAME aliases.",
                    nameof(request));
            }

            if (!string.IsNullOrEmpty(acmArn) &&
                !acmArn.StartsWith("arn:aws:acm:us-east-1:", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "CloudFront custom SSL certificates must be issued in ACM region us-east-1 (e.g. arn:aws:acm:us-east-1:<account>:certificate/<id>).",
                    nameof(request));
            }

            var config = new DistributionConfig
            {
                CallerReference = $"s3desk-{Guid.NewGuid():N}",
                Comment = request.Comment ?? string.Empty,
                Enabled = request.Enabled,
                DefaultRootObject = request.DefaultRootObject ?? string.Empty,
                Origins = new Origins
                {
                    Quantity = 1,
                    Items = [origin]
                },
                Aliases = new Aliases
                {
                    Quantity = aliases.Count,
                    // AWSSDK.CloudFront 4.0.0 serializes empty [] as <Items /> which AWS rejects with MalformedXML!
                    Items = aliases.Count > 0 ? aliases : null
                },
                ViewerCertificate = !string.IsNullOrEmpty(acmArn)
                    ? new ViewerCertificate
                    {
                        ACMCertificateArn = acmArn,
                        SSLSupportMethod = SSLSupportMethod.SniOnly,
                        MinimumProtocolVersion = MinimumProtocolVersion.TLSv12_2021
                    }
                    : new ViewerCertificate
                    {
                        CloudFrontDefaultCertificate = true
                    },
                DefaultCacheBehavior = new DefaultCacheBehavior
                {
                    TargetOriginId = originId,
                    ViewerProtocolPolicy = request.RedirectHttpToHttps
                        ? ViewerProtocolPolicy.RedirectToHttps
                        : ViewerProtocolPolicy.AllowAll,
                    AllowedMethods = new AllowedMethods
                    {
                        Quantity = 2,
                        Items = ["GET", "HEAD"],
                        CachedMethods = new CachedMethods
                        {
                            Quantity = 2,
                            Items = ["GET", "HEAD"]
                        }
                    },
                    // AWS Official Managed-CachingOptimized Cache Policy ID
                    CachePolicyId = "658327ea-f89d-4fab-a63d-7e88639e58f6",
                    Compress = true
                }
            };

            var res = await client.CreateDistributionAsync(new CreateDistributionRequest { DistributionConfig = config }, ct);
            var dist = res.Distribution;

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:CreateDistribution",
                $"Created distribution '{dist.Id}' ({dist.DomainName}).",
                statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);

            return new CloudFrontDistributionSummary(
                dist.Id ?? string.Empty,
                dist.DomainName ?? string.Empty,
                dist.Status ?? "InProgress",
                dist.DistributionConfig?.Enabled ?? request.Enabled,
                dist.DistributionConfig?.Comment ?? request.Comment ?? string.Empty,
                [request.OriginDomainName],
                aliases,
                request.DefaultRootObject ?? string.Empty,
                dist.LastModifiedTime is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : DateTimeOffset.UtcNow,
                dist.DistributionConfig?.PriceClass?.Value ?? "PriceClass_All");
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:CreateDistribution", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task SetDistributionEnabledAsync(
        AccountProfile account,
        string distributionId,
        bool enabled,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            var cfgRes = await client.GetDistributionConfigAsync(new GetDistributionConfigRequest { Id = distributionId }, ct);
            cfgRes.DistributionConfig.Enabled = enabled;

            var updateRes = await client.UpdateDistributionAsync(new UpdateDistributionRequest
            {
                Id = distributionId,
                IfMatch = cfgRes.ETag,
                DistributionConfig = cfgRes.DistributionConfig
            }, ct);

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:UpdateDistribution",
                $"{(enabled ? "Enabled" : "Disabled")} distribution '{distributionId}'.",
                statusCode: (int)updateRes.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:UpdateDistribution", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task DeleteDistributionAsync(AccountProfile account, string distributionId, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            var cfgRes = await client.GetDistributionConfigAsync(new GetDistributionConfigRequest { Id = distributionId }, ct);
            var delRes = await client.DeleteDistributionAsync(new DeleteDistributionRequest
            {
                Id = distributionId,
                IfMatch = cfgRes.ETag
            }, ct);

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:DeleteDistribution",
                $"Deleted distribution '{distributionId}'.",
                statusCode: (int)delRes.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:DeleteDistribution", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<CloudFrontInvalidationSummary>> ListInvalidationsAsync(
        AccountProfile account,
        string distributionId,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            var list = new List<CloudFrontInvalidationSummary>();
            string? marker = null;
            var lastStatusCode = 200;
            const int maxPages = 10;
            var pageCount = 0;

            do
            {
                var res = await client.ListInvalidationsAsync(new ListInvalidationsRequest
                {
                    DistributionId = distributionId,
                    Marker = marker,
                    MaxItems = "100"
                }, ct);

                lastStatusCode = (int)res.HttpStatusCode;
                foreach (var i in res.InvalidationList?.Items ?? [])
                {
                    list.Add(new CloudFrontInvalidationSummary(
                        i.Id ?? string.Empty,
                        i.Status ?? string.Empty,
                        i.CreateTime is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null,
                        []));
                }

                marker = res.InvalidationList?.IsTruncated == true ? res.InvalidationList.NextMarker : null;
                pageCount++;
            }
            while (!string.IsNullOrEmpty(marker) && pageCount < maxPages);

            list = list.OrderByDescending(i => i.CreateTimeUtc).ToList();

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:ListInvalidations",
                $"Loaded {list.Count} invalidation(s) for '{distributionId}'.",
                statusCode: lastStatusCode, durationMs: sw.ElapsedMilliseconds);
            return list;
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:ListInvalidations", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<CloudFrontInvalidationSummary> CreateInvalidationAsync(
        AccountProfile account,
        string distributionId,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        var normalized = CloudFrontPathHelper.NormalizeInvalidationPaths(paths);
        if (normalized.Count == 0)
        {
            throw new ArgumentException("At least one invalidation path (e.g. /* or /index.html) is required.", nameof(paths));
        }

        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            var batches = CloudFrontPathHelper.SplitInvalidationBatches(normalized);
            var createdIds = new List<string>(batches.Count);
            Invalidation? lastInv = null;
            var lastStatusCode = 201;

            foreach (var batch in batches)
            {
                var res = await client.CreateInvalidationAsync(new CreateInvalidationRequest
                {
                    DistributionId = distributionId,
                    InvalidationBatch = new InvalidationBatch
                    {
                        CallerReference = $"s3desk-inv-{Guid.NewGuid():N}",
                        Paths = new Paths
                        {
                            Quantity = batch.Count,
                            Items = batch.ToList()
                        }
                    }
                }, ct);

                lastInv = res.Invalidation;
                lastStatusCode = (int)res.HttpStatusCode;
                if (!string.IsNullOrEmpty(lastInv?.Id))
                {
                    createdIds.Add(lastInv.Id);
                }
            }

            var displayId = createdIds.Count == 1
                ? createdIds[0]
                : $"{createdIds.FirstOrDefault()} (+{createdIds.Count - 1} batches)";

            logger.LogSuccess(account.Id, account.DisplayName, "CloudFront:CreateInvalidation",
                $"Created {batches.Count} invalidation batch(es) [{displayId}] for {normalized.Count} path(s) on '{distributionId}'.",
                statusCode: lastStatusCode, durationMs: sw.ElapsedMilliseconds);

            return new CloudFrontInvalidationSummary(
                displayId,
                lastInv?.Status ?? "InProgress",
                lastInv?.CreateTime is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : DateTimeOffset.UtcNow,
                normalized);
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "CloudFront:CreateInvalidation", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    private AmazonCloudFrontClient CreateClient(AccountProfile account)
    {
        AwsCredentialFactory.EnsureAwsNativeAccount(account, "Amazon CloudFront");
        var proxy = AwsCredentialFactory.BuildWebProxy(settingsProvider, vault);
        var creds = AwsCredentialFactory.ResolveCredentials(account, vault, mfaCodeProvider, proxy);
        var config = new AmazonCloudFrontConfig
        {
            RegionEndpoint = RegionEndpoint.USEast1,
            DefaultAWSCredentials = creds
        };

        if (proxy is not null)
        {
            config.SetWebProxy(proxy);
        }

        return new AmazonCloudFrontClient(creds, config);
    }
}
