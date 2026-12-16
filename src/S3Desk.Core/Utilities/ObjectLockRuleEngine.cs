using System.Text.RegularExpressions;
using S3Desk.Core.Models;

namespace S3Desk.Core.Utilities;

public static class ObjectLockRuleEngine
{
    public static UploadSecurityOptions ResolveUploadSecurity(
        SecurityAndEncryptionConfig? config,
        string bucketName,
        string objectKey,
        string? decryptedSseCustomerKeyBase64 = null,
        DateTimeOffset? utcNow = null)
    {
        if (config is null)
        {
            return new UploadSecurityOptions();
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var mode = ObjectLockRetentionMode.None;
        DateTimeOffset? retainUntil = null;
        var legalHold = false;

        var fileName = Path.GetFileName(objectKey.Replace('\\', '/'));
        foreach (var rule in config.ObjectLockAutoRules.Where(r => r.IsEnabled))
        {
            if (!string.IsNullOrWhiteSpace(rule.BucketFilter) &&
                !MatchesAny(bucketName, bucketName, rule.BucketFilter))
            {
                continue;
            }

            if (!MatchesAny(objectKey, fileName, rule.Pattern))
            {
                continue;
            }

            if (rule.Mode != ObjectLockRetentionMode.None && rule.RetentionDays > 0)
            {
                mode = rule.Mode;
                retainUntil = now.AddDays(rule.RetentionDays);
            }

            if (rule.ApplyLegalHold)
            {
                legalHold = true;
            }
        }

        return new UploadSecurityOptions
        {
            SseMode = config.DefaultSseMode,
            KmsKeyId = string.IsNullOrWhiteSpace(config.DefaultKmsKeyId) ? null : config.DefaultKmsKeyId.Trim(),
            UseBucketKey = config.UseS3BucketKey,
            SseCustomerKeyBase64 = config.DefaultSseMode == ServerSideEncryptionMode.SseC ? decryptedSseCustomerKeyBase64 : null,
            ObjectLockMode = mode,
            ObjectLockRetainUntilUtc = retainUntil,
            ObjectLockLegalHold = legalHold
        };
    }

    private static bool MatchesAny(string fullPath, string fileName, string rawPatterns)
    {
        var patterns = rawPatterns.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pat in patterns)
        {
            var target = pat.Contains('/') ? fullPath.Replace('\\', '/') : fileName;
            var regex = "^" + Regex.Escape(pat.Replace('\\', '/'))
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", ".") + "$";
            if (Regex.IsMatch(target, regex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
            {
                return true;
            }
        }

        return false;
    }
}
