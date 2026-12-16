using System.Text;
using System.Text.RegularExpressions;

namespace S3Desk.Core.Utilities;

public static partial class S3PathHelper
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".md"] = "text/markdown",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".yaml"] = "application/yaml",
        [".yml"] = "application/yaml",
        [".csv"] = "text/csv",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "application/javascript",
        [".ts"] = "application/typescript",
        [".cs"] = "text/plain",
        [".py"] = "text/x-python",
        [".sql"] = "application/sql",
        [".sh"] = "application/x-sh",
        [".ps1"] = "text/plain",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".jfif"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".bmp"] = "image/bmp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".heic"] = "image/heic",
        [".heif"] = "image/heif",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".7z"] = "application/x-7z-compressed",
        [".mp4"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".ogg"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".woff2"] = "font/woff2",
        [".woff"] = "font/woff",
        [".ttf"] = "font/ttf",
        [".wasm"] = "application/wasm",
        [".parquet"] = "application/vnd.apache.parquet"
    };

    public static string NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return string.Empty;
        }

        var normalized = prefix.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        return normalized.EndsWith('/') ? normalized : normalized + "/";
    }

    public static string GetParentPrefix(string? currentPrefix)
    {
        var normalized = NormalizePrefix(currentPrefix).TrimEnd('/');
        if (string.IsNullOrEmpty(normalized))
        {
            return string.Empty;
        }

        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? string.Empty : normalized[..(lastSlash + 1)];
    }

    public static string GetDisplayName(string key, string currentPrefix)
    {
        var normalizedPrefix = NormalizePrefix(currentPrefix);
        var relative = !string.IsNullOrEmpty(normalizedPrefix) &&
                       key.StartsWith(normalizedPrefix, StringComparison.Ordinal)
            ? key[normalizedPrefix.Length..]
            : key;

        return relative.TrimEnd('/');
    }

    public static string CombinePrefixAndName(string? prefix, string name, bool isFolder = false)
    {
        var cleanPrefix = NormalizePrefix(prefix);
        var cleanName = name.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(cleanName))
        {
            return cleanPrefix;
        }

        var combined = cleanPrefix + cleanName;
        return isFolder && !combined.EndsWith('/') ? combined + "/" : combined;
    }

    public static bool IsKeyUnderPrefix(string? currentPrefix, string? key)
    {
        var normalizedPrefix = NormalizePrefix(currentPrefix);
        if (string.IsNullOrEmpty(normalizedPrefix))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var normalizedKey = key.Replace('\\', '/').TrimStart('/');
        return normalizedKey.StartsWith(normalizedPrefix, StringComparison.Ordinal);
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        double value = bytes;
        var unitIndex = 0;
        while (value >= 1024.0 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} B"
            : $"{value:0.##} {SizeUnits[unitIndex]}";
    }

    public static string FormatTransferSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.1)
        {
            return "—";
        }

        return $"{FormatByteSize((long)bytesPerSecond)}/s";
    }

    public static (bool IsValid, string? ErrorMessage) ValidateBucketName(string? bucketName)
    {
        if (string.IsNullOrWhiteSpace(bucketName))
        {
            return (false, "Bucket name cannot be empty.");
        }

        if (bucketName.Length is < 3 or > 63)
        {
            return (false, "Bucket name must be between 3 and 63 characters long.");
        }

        if (!BucketNameRegex().IsMatch(bucketName))
        {
            return (false, "Bucket name can only contain lowercase letters, numbers, dots, and hyphens, and must start/end with a letter or number.");
        }

        if (bucketName.Contains("..", StringComparison.Ordinal))
        {
            return (false, "Bucket name cannot contain two adjacent periods.");
        }

        if (IpAddressRegex().IsMatch(bucketName))
        {
            return (false, "Bucket name cannot be formatted as an IP address.");
        }

        return (true, null);
    }

    /// <summary>
    /// Parses an External Bucket or AWS S3 Access Point ARN input (supports s3://, bucket/prefix, and arn:aws:s3:...:accesspoint/name[/prefix]).
    /// </summary>
    public static (string BucketOrArn, string Prefix) ParseExternalBucketTarget(string? rawBucketInput, string? explicitPrefix = null)
    {
        var raw = (rawBucketInput ?? string.Empty).Trim();
        var prefix = (explicitPrefix ?? string.Empty).Trim();

        if (raw.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw["s3://".Length..];
        }

        raw = raw.TrimStart('/');

        // Preserve AWS S3 Access Point / Object Lambda ARNs (contain ':' and '/accesspoint/...') intact
        if (raw.StartsWith("arn:", StringComparison.OrdinalIgnoreCase))
        {
            var firstSlash = raw.IndexOf('/');
            if (firstSlash > 0)
            {
                var secondSlash = raw.IndexOf('/', firstSlash + 1);
                if (secondSlash > 0)
                {
                    var arn = raw[..secondSlash];
                    var embeddedPrefix = raw[(secondSlash + 1)..];
                    return (arn, string.IsNullOrEmpty(prefix) ? embeddedPrefix : prefix);
                }
            }

            return (raw, prefix);
        }

        var slashIdx = raw.IndexOf('/');
        if (slashIdx > 0)
        {
            var bucket = raw[..slashIdx];
            var embeddedPrefix = raw[(slashIdx + 1)..];
            return (bucket, string.IsNullOrEmpty(prefix) ? embeddedPrefix : prefix);
        }

        return (raw, prefix);
    }

    public static string GuessContentType(string fileNameOrKey)
    {
        var ext = Path.GetExtension(fileNameOrKey);
        return !string.IsNullOrEmpty(ext) && MimeTypes.TryGetValue(ext, out var mime)
            ? mime
            : "application/octet-stream";
    }

    public static bool IsTextContentType(string? contentType, string? key = null)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("yaml", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("sql", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(key))
        {
            var guessed = GuessContentType(key);
            return guessed.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                   guessed.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                   guessed.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                   guessed.Contains("yaml", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static bool IsImageContentType(string? contentType, string? key = null)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
            !contentType.Contains("svg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(key))
        {
            var guessed = GuessContentType(key);
            return guessed.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                   !guessed.Contains("svg", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string MakeSafeAlias(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "account";
        }

        var lower = displayName.Trim().ToLowerInvariant();
        var cleaned = AliasRegex().Replace(lower, "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "account" : cleaned;
    }

    public static string FormatHexDump(ReadOnlySpan<byte> bytes, int maxBytes = 4096)
    {
        var count = Math.Min(bytes.Length, maxBytes);
        var sb = new StringBuilder(count * 4);
        for (var offset = 0; offset < count; offset += 16)
        {
            sb.Append($"{offset:X8}  ");
            for (var i = 0; i < 16; i++)
            {
                if (offset + i < count)
                {
                    sb.Append($"{bytes[offset + i]:X2} ");
                }
                else
                {
                    sb.Append("   ");
                }

                if (i == 7)
                {
                    sb.Append(' ');
                }
            }

            sb.Append(" |");
            for (var i = 0; i < 16 && offset + i < count; i++)
            {
                var b = bytes[offset + i];
                sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
            }

            sb.AppendLine("|");
        }

        if (bytes.Length > maxBytes)
        {
            sb.AppendLine($"... ({bytes.Length - maxBytes} more bytes truncated in hex view)");
        }

        return sb.ToString();
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$", RegexOptions.Compiled)]
    private static partial Regex BucketNameRegex();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.Compiled)]
    private static partial Regex IpAddressRegex();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();
}
