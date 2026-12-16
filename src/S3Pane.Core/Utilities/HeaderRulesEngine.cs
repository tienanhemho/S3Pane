using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using S3Pane.Core.Models;

namespace S3Pane.Core.Utilities;

public sealed record ResolvedUploadHeaders(
    string ContentType,
    string? CacheControl,
    string? ContentDisposition,
    string? ContentEncoding,
    IReadOnlyDictionary<string, string> UserMetadata);

public static class HeaderRulesEngine
{
    public static ResolvedUploadHeaders ResolveForUpload(
        HeaderRulesConfig? config,
        string bucketName,
        string objectKey,
        string? explicitContentType = null)
    {
        var ext = Path.GetExtension(objectKey);
        var contentType = !string.IsNullOrWhiteSpace(explicitContentType)
            ? explicitContentType
            : ResolveMimeType(config, ext, objectKey);

        string? cacheControl = null;
        string? contentDisposition = null;
        string? contentEncoding = null;
        var userMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (config is not null)
        {
            var fileName = Path.GetFileName(objectKey.Replace('\\', '/'));
            foreach (var rule in config.DefaultHeaders.Where(r => r.IsEnabled))
            {
                if (!string.IsNullOrWhiteSpace(rule.BucketFilter) &&
                    !MatchesAnyPattern(bucketName, bucketName, rule.BucketFilter))
                {
                    continue;
                }

                if (!MatchesAnyPattern(objectKey, fileName, rule.Pattern))
                {
                    continue;
                }

                var name = rule.HeaderName.Trim();
                var val = rule.HeaderValue.Trim().Replace("\r", string.Empty).Replace("\n", string.Empty);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = val;
                }
                else if (name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase))
                {
                    cacheControl = val;
                }
                else if (name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                {
                    contentDisposition = val;
                }
                else if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    contentEncoding = val;
                }
                else if (name.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = name["x-amz-meta-".Length..].Trim();
                    if (!string.IsNullOrEmpty(suffix))
                    {
                        userMeta[suffix] = val;
                    }
                }
                else
                {
                    userMeta[name] = val;
                }
            }
        }

        return new ResolvedUploadHeaders(contentType, cacheControl, contentDisposition, contentEncoding, userMeta);
    }

    public static string ResolveMimeType(HeaderRulesConfig? config, string extension, string objectKey)
    {
        if (config is not null && !string.IsNullOrWhiteSpace(extension))
        {
            var normalizedExt = extension.Trim().StartsWith('.') ? extension.Trim() : "." + extension.Trim();
            var custom = config.CustomMimeTypes.FirstOrDefault(m =>
            {
                var trimmed = m.Extension?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(trimmed)) return false;
                var candidate = trimmed.StartsWith('.') ? trimmed : "." + trimmed;
                return candidate.Equals(normalizedExt, StringComparison.OrdinalIgnoreCase);
            });
            if (custom is not null && !string.IsNullOrWhiteSpace(custom.ContentType))
            {
                return custom.ContentType.Trim();
            }
        }

        return S3PathHelper.GuessContentType(objectKey);
    }

    private static bool MatchesAnyPattern(string fullPath, string fileName, string rawPatterns)
    {
        var patterns = rawPatterns.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pat in patterns)
        {
            var normalizedPat = pat.Replace('\\', '/').TrimStart('/');
            var target = normalizedPat.Contains('/') ? fullPath.Replace('\\', '/').TrimStart('/') : fileName;
            var regex = "^" + Regex.Escape(normalizedPat)
                .Replace(@"\*\*/", "(?:.*/)?")
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", "[^/]") + "$";
            try
            {
                if (Regex.IsMatch(target, regex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip pathological regex patterns rather than crashing upload
            }
        }

        return false;
    }
}

public static class WebUrlFormatter
{
    public static string Format(string key, string url, UrlOutputFormat format, PresignedUrlMode mode = PresignedUrlMode.PresignedGet)
    {
        var name = Path.GetFileName(key.TrimEnd('/'));
        if (string.IsNullOrEmpty(name))
        {
            name = key;
        }

        return format switch
        {
            UrlOutputFormat.HtmlAnchor => $"<a href=\"{WebUtility.HtmlEncode(url)}\">{WebUtility.HtmlEncode(name)}</a>",
            UrlOutputFormat.Markdown => $"[{EscapeMarkdownLabel(name)}]({EscapeMarkdownUrl(url)})",
            UrlOutputFormat.BBCode => $"[url={EscapeBBCodeUrl(url)}]{EscapeBBCodeLabel(name)}[/url]",
            UrlOutputFormat.Curl => FormatSafeCurl(name, url, mode),
            _ => url
        };
    }

    private static string FormatSafeCurl(string rawFileName, string rawUrl, PresignedUrlMode mode)
    {
        // Strip/neutralize shell command injection characters (", `, $, %, ;, |, &, <, >, \, /, control chars) from local output filename
        var safeFileName = SanitizeShellFileName(rawFileName);
        var safeUrl = EscapeShellDoubleQuotedUrl(rawUrl);

        return mode == PresignedUrlMode.PresignedPut
            ? $"curl -X PUT --upload-file \"{safeFileName}\" \"{safeUrl}\""
            : $"curl -L -o \"{safeFileName}\" \"{safeUrl}\"";
    }

    private static string SanitizeShellFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 0x20 || ch == 0x7F || ch is '"' or '\'' or '`' or '$' or '%' or ';' or '|' or '&' or '<' or '>' or '\\' or '/' or '!' or '(' or ')')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var result = sb.ToString().Trim();
        return string.IsNullOrEmpty(result) ? "download.bin" : result;
    }

    private static string EscapeShellDoubleQuotedUrl(string url)
    {
        // Percent-encode quotes, backticks, dollar signs, backslashes, and strip CR/LF so double-quoted URL cannot break out in bash/zsh/PowerShell/CMD
        var sb = new StringBuilder(url.Length);
        foreach (var ch in url)
        {
            switch (ch)
            {
                case '\r':
                case '\n':
                case '\0':
                    break;
                case '"':
                    sb.Append("%22");
                    break;
                case '`':
                    sb.Append("%60");
                    break;
                case '$':
                    sb.Append("%24");
                    break;
                case '\\':
                    sb.Append("%5C");
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string EscapeMarkdownLabel(string text) =>
        text.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");

    private static string EscapeMarkdownUrl(string url) =>
        url.Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29");

    private static string EscapeBBCodeUrl(string url) =>
        url.Replace("]", "%5D").Replace("\r", string.Empty).Replace("\n", string.Empty);

    private static string EscapeBBCodeLabel(string text) =>
        text.Replace("[", "&#91;").Replace("]", "&#93;");

    public static string BuildCustomDomainUrl(string customDomainBase, string objectKey, bool useHttps = true)
    {
        var baseUrl = customDomainBase.Trim().TrimEnd('/');
        if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = (useHttps ? "https://" : "http://") + baseUrl;
        }

        var encodedSegments = objectKey
            .TrimStart('/')
            .Split('/')
            .Select(Uri.EscapeDataString);

        return $"{baseUrl}/{string.Join('/', encodedSegments)}";
    }
}

public static class BucketPolicyTemplates
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static string PublicReadOnly(string bucketName)
    {
        var cleanBucket = bucketName.Trim();
        var doc = new Dictionary<string, object>
        {
            ["Version"] = "2012-10-17",
            ["Statement"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["Sid"] = "PublicReadGetObject",
                    ["Effect"] = "Allow",
                    ["Principal"] = "*",
                    ["Action"] = "s3:GetObject",
                    ["Resource"] = $"arn:aws:s3:::{cleanBucket}/*"
                }
            }
        };

        return JsonSerializer.Serialize(doc, IndentedJson);
    }

    public static string EnforceHttpsOnly(string bucketName)
    {
        var cleanBucket = bucketName.Trim();
        var doc = new Dictionary<string, object>
        {
            ["Version"] = "2012-10-17",
            ["Statement"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["Sid"] = "DenyInsecureTransport",
                    ["Effect"] = "Deny",
                    ["Principal"] = "*",
                    ["Action"] = "s3:*",
                    ["Resource"] = new[]
                    {
                        $"arn:aws:s3:::{cleanBucket}",
                        $"arn:aws:s3:::{cleanBucket}/*"
                    },
                    ["Condition"] = new Dictionary<string, object>
                    {
                        ["Bool"] = new Dictionary<string, string>
                        {
                            ["aws:SecureTransport"] = "false"
                        }
                    }
                }
            }
        };

        return JsonSerializer.Serialize(doc, IndentedJson);
    }

    public static string CrossAccountReadAccess(string bucketName, string principalAwsAccountId = "123456789012")
    {
        var cleanBucket = bucketName.Trim();
        var cleanAccount = principalAwsAccountId.Trim();
        var doc = new Dictionary<string, object>
        {
            ["Version"] = "2012-10-17",
            ["Statement"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["Sid"] = "CrossAccountRead",
                    ["Effect"] = "Allow",
                    ["Principal"] = new Dictionary<string, string>
                    {
                        ["AWS"] = $"arn:aws:iam::{cleanAccount}:root"
                    },
                    ["Action"] = new[]
                    {
                        "s3:GetObject",
                        "s3:ListBucket"
                    },
                    ["Resource"] = new[]
                    {
                        $"arn:aws:s3:::{cleanBucket}",
                        $"arn:aws:s3:::{cleanBucket}/*"
                    }
                }
            }
        };

        return JsonSerializer.Serialize(doc, IndentedJson);
    }
}
