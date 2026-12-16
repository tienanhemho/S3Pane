using System.Text.Json;
using S3Desk.Core.Models;

namespace S3Desk.Core.Utilities;

public static class IamPolicyBuilder
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static string BuildScopedS3BucketPolicy(
        string bucketName,
        string? prefix,
        BucketShareAccessLevel accessLevel)
    {
        var cleanBucket = bucketName.Trim();
        if (string.IsNullOrEmpty(cleanBucket) ||
            cleanBucket.IndexOfAny(['*', '?', '"', '\\', '\r', '\n', '/']) >= 0 ||
            cleanBucket.Contains("${", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid S3 bucket name for IAM policy: '{bucketName}'.", nameof(bucketName));
        }

        var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
        if (normalizedPrefix.IndexOfAny(['*', '?', '"', '\r', '\n']) >= 0 ||
            normalizedPrefix.Contains("${", StringComparison.Ordinal))
        {
            throw new ArgumentException("Shared subfolder prefix cannot contain IAM wildcards ('*', '?') or policy variable syntax ('${').", nameof(prefix));
        }

        var hasPrefix = !string.IsNullOrEmpty(normalizedPrefix);

        var objectResource = hasPrefix
            ? $"arn:aws:s3:::{cleanBucket}/{normalizedPrefix}*"
            : $"arn:aws:s3:::{cleanBucket}/*";

        var objectActions = accessLevel switch
        {
            BucketShareAccessLevel.ReadOnly => new[]
            {
                "s3:GetObject",
                "s3:GetObjectVersion"
            },
            BucketShareAccessLevel.ReadWrite => new[]
            {
                "s3:GetObject",
                "s3:GetObjectVersion",
                "s3:PutObject",
                "s3:AbortMultipartUpload",
                "s3:ListMultipartUploadParts"
            },
            BucketShareAccessLevel.ReadWriteDelete => new[]
            {
                "s3:GetObject",
                "s3:GetObjectVersion",
                "s3:PutObject",
                "s3:DeleteObject",
                "s3:DeleteObjectVersion",
                "s3:AbortMultipartUpload",
                "s3:ListMultipartUploadParts"
            },
            BucketShareAccessLevel.FullBucketAdmin => new[] { "s3:*" },
            _ => new[] { "s3:GetObject" }
        };

        var statements = new List<object>();

        // 1. Bucket list permissions (least-privilege multi-tenant isolation when sharing a subfolder!)
        if (hasPrefix)
        {
            // 1a. Allow folder-tree traversal along ancestor prefixes ONLY with delimiter="/"
            //     so ListObjectsV2(Prefix="", Delimiter=null) can NEVER enumerate the whole bucket or sibling folders!
            var ancestorPrefixes = BuildAncestorPrefixChain(normalizedPrefix);
            statements.Add(new Dictionary<string, object>
            {
                ["Sid"] = "AllowNavigateToSharedPrefix",
                ["Effect"] = "Allow",
                ["Action"] = new[] { "s3:ListBucket", "s3:GetBucketLocation" },
                ["Resource"] = $"arn:aws:s3:::{cleanBucket}",
                ["Condition"] = new Dictionary<string, object>
                {
                    ["StringEquals"] = new Dictionary<string, object>
                    {
                        ["s3:prefix"] = ancestorPrefixes,
                        ["s3:delimiter"] = new[] { "/" }
                    }
                }
            });

            // 1b. Allow listing (including recursive) strictly within the shared subfolder prefix
            statements.Add(new Dictionary<string, object>
            {
                ["Sid"] = "AllowListBucketWithinSharedPrefix",
                ["Effect"] = "Allow",
                ["Action"] = new[] { "s3:ListBucket" },
                ["Resource"] = $"arn:aws:s3:::{cleanBucket}",
                ["Condition"] = new Dictionary<string, object>
                {
                    ["StringLike"] = new Dictionary<string, object>
                    {
                        ["s3:prefix"] = new[] { normalizedPrefix, $"{normalizedPrefix}*" }
                    }
                }
            });
        }
        else
        {
            var bucketActions = accessLevel == BucketShareAccessLevel.FullBucketAdmin
                ? new[] { "s3:*" }
                : new[] { "s3:ListBucket", "s3:GetBucketLocation", "s3:ListBucketMultipartUploads" };

            statements.Add(new Dictionary<string, object>
            {
                ["Sid"] = "AllowListBucket",
                ["Effect"] = "Allow",
                ["Action"] = bucketActions,
                ["Resource"] = $"arn:aws:s3:::{cleanBucket}"
            });
        }

        // 2. Object-level permissions
        statements.Add(new Dictionary<string, object>
        {
            ["Sid"] = "AllowScopedObjectAccess",
            ["Effect"] = "Allow",
            ["Action"] = objectActions,
            ["Resource"] = objectResource
        });

        var doc = new Dictionary<string, object>
        {
            ["Version"] = "2012-10-17",
            ["Statement"] = statements
        };

        return JsonSerializer.Serialize(doc, IndentedJson);
    }

    private static string[] BuildAncestorPrefixChain(string normalizedPrefix)
    {
        var list = new List<string> { "" };
        var parts = normalizedPrefix.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = string.Empty;
        for (var i = 0; i < parts.Length; i++)
        {
            acc = i == 0 ? parts[i] : $"{acc}/{parts[i]}";
            list.Add(acc);
            list.Add($"{acc}/");
        }

        return list.Distinct(StringComparer.Ordinal).ToArray();
    }
}

public static class CloudFrontPathHelper
{
    public const int MaxPathsPerInvalidationBatch = 3000;
    public const int MaxWildcardPathsPerInvalidationBatch = 15;

    public static IReadOnlyList<string> NormalizeInvalidationPaths(IEnumerable<string> rawPaths)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var cleaned = raw.Replace('\\', '/').Trim();
            if (!cleaned.StartsWith('/'))
            {
                cleaned = "/" + cleaned;
            }

            // Encode path segments safely & IDEMPOTENTLY while preserving '/', '*', and valid '%XX' percent-encoding
            var segments = cleaned.Split('/');
            for (var i = 0; i < segments.Length; i++)
            {
                if (string.IsNullOrEmpty(segments[i]) || segments[i] == "*")
                {
                    continue;
                }

                segments[i] = segments[i].Contains('*')
                    ? string.Join('*', segments[i].Split('*').Select(EscapeSegmentIdempotent))
                    : EscapeSegmentIdempotent(segments[i]);
            }

            var finalPath = string.Join('/', segments);
            if (!finalPath.StartsWith('/'))
            {
                finalPath = "/" + finalPath;
            }

            if (seen.Add(finalPath))
            {
                normalized.Add(finalPath);
            }
        }

        return normalized;
    }

    /// <summary>
    /// Splits normalized CloudFront invalidation paths into batches compliant with AWS CloudFront limits:
    /// at most 3,000 non-wildcard paths and 15 wildcard paths per CreateInvalidation batch.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> SplitInvalidationBatches(
        IReadOnlyList<string> normalizedPaths,
        int maxPathsPerBatch = MaxPathsPerInvalidationBatch,
        int maxWildcardsPerBatch = MaxWildcardPathsPerInvalidationBatch)
    {
        if (normalizedPaths.Count == 0)
        {
            return [];
        }

        var batches = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        var currentWildcards = 0;

        foreach (var path in normalizedPaths)
        {
            var isWildcard = path.Contains('*');
            var exceedsCount = current.Count >= maxPathsPerBatch;
            var exceedsWildcards = isWildcard && currentWildcards >= maxWildcardsPerBatch;

            if (current.Count > 0 && (exceedsCount || exceedsWildcards))
            {
                batches.Add(current);
                current = new List<string>();
                currentWildcards = 0;
            }

            current.Add(path);
            if (isWildcard)
            {
                currentWildcards++;
            }
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    private static string EscapeSegmentIdempotent(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(segment.Length + 8);
        var plainStart = 0;
        var i = 0;
        while (i < segment.Length)
        {
            if (segment[i] == '%' &&
                i + 2 < segment.Length &&
                IsAsciiHexDigit(segment[i + 1]) &&
                IsAsciiHexDigit(segment[i + 2]))
            {
                if (i > plainStart)
                {
                    sb.Append(Uri.EscapeDataString(segment[plainStart..i]));
                }

                // Preserve existing valid %XX percent-encoding verbatim (idempotent!)
                sb.Append(segment, i, 3);
                i += 3;
                plainStart = i;
            }
            else
            {
                i++;
            }
        }

        if (plainStart < segment.Length)
        {
            sb.Append(Uri.EscapeDataString(segment[plainStart..]));
        }

        return sb.ToString();
    }

    private static bool IsAsciiHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    public static string BuildS3OriginDomain(string bucketName, string region) =>
        $"{bucketName.Trim()}.s3.{(string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim())}.amazonaws.com";
}
