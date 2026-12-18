using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using S3Pane.Core.Models;

namespace S3Pane.Core.Utilities;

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

    public static string MakeSafeAlias(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "account";
        }

        var folded = FoldToAscii(displayName.Trim());
        var cleaned = AliasRegex().Replace(folded, "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "account" : cleaned;
    }

    /// <summary>
    /// Strips Unicode diacritics (Vietnamese, European/Latin-extended, Turkish, Nordic, Polish, etc.)
    /// and transliterates non-decomposing Latin, Cyrillic, and Greek characters to lowercase ASCII.
    /// </summary>
    public static string FoldToAscii(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var normalized = input.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(normalized.Length);

        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(ch);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(lower);
                continue;
            }

            var mapped = lower switch
            {
                // Latin-extended letters that do not decompose via FormKD
                'đ' or 'ð' => "d",
                'ł' => "l",
                'ø' => "o",
                'ß' or 'ẞ' => "ss",
                'æ' => "ae",
                'œ' => "oe",
                'þ' => "th",
                'ı' => "i",
                'ħ' => "h",
                'ŧ' => "t",
                'ŋ' => "ng",
                'ĸ' => "k",
                'ſ' => "s",

                // Cyrillic (after FormKD diacritic stripping: ё->е, й->и, ї->і, ў->у)
                'а' => "a",
                'б' => "b",
                'в' => "v",
                'г' or 'ґ' => "g",
                'д' => "d",
                'ђ' => "dj",
                'е' or 'э' => "e",
                'є' => "ye",
                'ж' => "zh",
                'з' => "z",
                'и' or 'і' => "i",
                'ј' => "j",
                'к' => "k",
                'л' => "l",
                'љ' => "lj",
                'м' => "m",
                'н' => "n",
                'њ' => "nj",
                'о' => "o",
                'п' => "p",
                'р' => "r",
                'с' => "s",
                'т' => "t",
                'ћ' => "c",
                'у' => "u",
                'ф' => "f",
                'х' => "kh",
                'ц' => "ts",
                'ч' => "ch",
                'џ' => "dz",
                'ш' => "sh",
                'щ' => "shch",
                'ы' => "y",
                'ю' => "yu",
                'я' => "ya",
                'ъ' or 'ь' => string.Empty,

                // Greek (after FormKD accent stripping)
                'α' => "a",
                'β' => "b",
                'γ' => "g",
                'δ' => "d",
                'ε' => "e",
                'ζ' => "z",
                'η' or 'ι' => "i",
                'θ' => "th",
                'κ' => "k",
                'λ' => "l",
                'μ' => "m",
                'ν' => "n",
                'ξ' => "x",
                'ο' or 'ω' => "o",
                'π' => "p",
                'ρ' => "r",
                'σ' or 'ς' => "s",
                'τ' => "t",
                'υ' => "y",
                'φ' => "f",
                'χ' => "ch",
                'ψ' => "ps",

                _ => null
            };

            if (mapped is not null)
            {
                sb.Append(mapped);
            }
            else
            {
                sb.Append(lower);
            }
        }

        return sb.ToString();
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

    public static bool IsKnownBinaryExtension(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var ext = Path.GetExtension(key);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        return ext.ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" or ".flv" or ".mpeg" or ".mpg" or
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".aac" or ".m4a" or ".opus" or ".wma" or
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".xz" or ".zst" or ".lz4" or
            ".pdf" or ".doc" or ".docx" or ".docm" or ".xls" or ".xlsx" or ".xlsm" or ".ppt" or ".pptx" or ".odt" or ".ods" or
            ".exe" or ".dll" or ".msi" or ".msix" or ".sys" or ".so" or ".dylib" or ".bin" or ".dat" or ".iso" or ".img" or ".dmg" or ".pkg" or ".deb" or ".rpm" or ".apk" or ".ipa" or ".wasm" or
            ".parquet" or ".avro" or ".orc" or ".sqlite" or ".sqlite3" or ".db" or ".mdb" or ".bak" or
            ".ttf" or ".otf" or ".woff" or ".woff2" or ".psd" or ".ai" or ".sketch" or ".fig" => true,
            _ => false
        };
    }

    public static string DetectMagicSignature(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            return "Empty (0 bytes)";
        }

        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return "PNG Image (89 50 4E 47)";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "JPEG Image (FF D8 FF)";
        }

        if (bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
        {
            return "GIF Image (GIF87a/89a)";
        }

        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "WebP Image (RIFF/WEBP)";
        }

        if (bytes.Length >= 12 && bytes[4] == (byte)'f' && bytes[5] == (byte)'t' && bytes[6] == (byte)'y' && bytes[7] == (byte)'p')
        {
            var brand = Encoding.ASCII.GetString(bytes.Slice(8, 4)).Trim();
            return brand.StartsWith("avif", StringComparison.OrdinalIgnoreCase) || brand.StartsWith("heic", StringComparison.OrdinalIgnoreCase)
                ? $"AVIF / HEIF Image (ftyp {brand})"
                : $"ISO Media / MP4 / MOV (ftyp {brand})";
        }

        if (bytes.Length >= 5 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F' && bytes[4] == (byte)'-')
        {
            return "PDF Document (%PDF-)";
        }

        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] is 0x03 or 0x05 or 0x07 && bytes[3] is 0x04 or 0x06 or 0x08)
        {
            return "ZIP Archive / Office OOXML / JAR (PK)";
        }

        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            return "GZip Compressed Archive (1F 8B)";
        }

        if (bytes.Length >= 6 && bytes[0] == 0x37 && bytes[1] == 0x7A && bytes[2] == 0xBC && bytes[3] == 0xAF && bytes[4] == 0x27 && bytes[5] == 0x1C)
        {
            return "7-Zip Archive (7z)";
        }

        if (bytes.Length >= 7 && bytes[0] == 0x52 && bytes[1] == 0x61 && bytes[2] == 0x72 && bytes[3] == 0x21 && bytes[4] == 0x1A && bytes[5] == 0x07)
        {
            return "RAR Archive (Rar!)";
        }

        if (bytes.Length >= 4 && bytes[0] == 0x28 && bytes[1] == 0xB5 && bytes[2] == 0x2F && bytes[3] == 0xFD)
        {
            return "Zstandard (Zstd) Compressed Data";
        }

        if (bytes.Length >= 6 && bytes[0] == 0xFD && bytes[1] == 0x37 && bytes[2] == 0x7A && bytes[3] == 0x58 && bytes[4] == 0x5A && bytes[5] == 0x00)
        {
            return "XZ Compressed Stream";
        }

        if (bytes.Length >= 3 && bytes[0] == (byte)'B' && bytes[1] == (byte)'Z' && bytes[2] == (byte)'h')
        {
            return "BZip2 Compressed Stream (BZh)";
        }

        if (bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'A' && bytes[2] == (byte)'R' && bytes[3] == (byte)'1')
        {
            return "Apache Parquet Data File (PAR1)";
        }

        if (bytes.Length >= 16 && Encoding.ASCII.GetString(bytes[..15]).Equals("SQLite format 3", StringComparison.Ordinal))
        {
            return "SQLite 3 Database";
        }

        if (bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z')
        {
            return "Windows PE Executable / DLL (MZ)";
        }

        if (bytes.Length >= 4 && bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F')
        {
            return "Linux ELF Binary (7F ELF)";
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == (byte)'a' && bytes[2] == (byte)'s' && bytes[3] == (byte)'m')
        {
            return "WebAssembly Module (\\0asm)";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return "UTF-8 Text with BOM (EF BB BF)";
        }

        // Check if sample is all-zero (common symptom of corrupt/sparse upload)
        var checkLen = Math.Min(bytes.Length, 64);
        var allZero = true;
        for (var i = 0; i < checkLen; i++)
        {
            if (bytes[i] != 0)
            {
                allZero = false;
                break;
            }
        }

        if (allZero)
        {
            return $"All-Zero Bytes (first {checkLen} bytes are 0x00)";
        }

        return "Generic Binary Data";
    }

    /// <summary>
    /// Detects whether an ACL grant list is semantically equivalent to a standard S3 Canned ACL
    /// (<c>private</c>, <c>public-read</c>, <c>public-read-write</c>, or <c>authenticated-read</c>).
    /// Returns <c>null</c> for custom grants or when the object owner does not retain <c>FULL_CONTROL</c>.
    /// </summary>
    public static string? DetectEquivalentCannedAcl(ObjectAclInfo? acl)
    {
        if (acl is null || acl.Grants.Count == 0)
        {
            return null;
        }

        const string AllUsersUri = "http://acs.amazonaws.com/groups/global/AllUsers";
        const string AllUsersHttpsUri = "https://acs.amazonaws.com/groups/global/AllUsers";
        const string AuthenticatedUsersUri = "http://acs.amazonaws.com/groups/global/AuthenticatedUsers";
        const string AuthenticatedUsersHttpsUri = "https://acs.amazonaws.com/groups/global/AuthenticatedUsers";

        var ownerId = string.IsNullOrWhiteSpace(acl.OwnerId) ? string.Empty : acl.OwnerId.Trim();
        var ownerHasFullControl = false;
        var allUsersRead = false;
        var allUsersWrite = false;
        var authUsersRead = false;

        foreach (var grant in acl.Grants)
        {
            var idOrUri = string.IsNullOrWhiteSpace(grant.GranteeIdOrUri) ? string.Empty : grant.GranteeIdOrUri.Trim();
            var perm = string.IsNullOrWhiteSpace(grant.Permission) ? string.Empty : grant.Permission.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(idOrUri) || string.IsNullOrEmpty(perm))
            {
                return null;
            }

            if (idOrUri.Equals(AllUsersUri, StringComparison.OrdinalIgnoreCase) ||
                idOrUri.Equals(AllUsersHttpsUri, StringComparison.OrdinalIgnoreCase))
            {
                if (perm == "READ")
                {
                    allUsersRead = true;
                }
                else if (perm == "WRITE")
                {
                    allUsersWrite = true;
                }
                else
                {
                    return null;
                }

                continue;
            }

            if (idOrUri.Equals(AuthenticatedUsersUri, StringComparison.OrdinalIgnoreCase) ||
                idOrUri.Equals(AuthenticatedUsersHttpsUri, StringComparison.OrdinalIgnoreCase))
            {
                if (perm == "READ")
                {
                    authUsersRead = true;
                }
                else
                {
                    return null;
                }

                continue;
            }

            // Must be the object owner with FULL_CONTROL; any other canonical user, email, or group is custom.
            if (!string.IsNullOrEmpty(ownerId) &&
                !grant.GranteeType.Equals("Group", StringComparison.OrdinalIgnoreCase) &&
                idOrUri.Equals(ownerId, StringComparison.OrdinalIgnoreCase) &&
                perm == "FULL_CONTROL")
            {
                ownerHasFullControl = true;
                continue;
            }

            return null;
        }

        if (!ownerHasFullControl)
        {
            return null;
        }

        if (!allUsersRead && !allUsersWrite && !authUsersRead)
        {
            return "private";
        }

        if (allUsersRead && !allUsersWrite && !authUsersRead)
        {
            return "public-read";
        }

        if (allUsersRead && allUsersWrite && !authUsersRead)
        {
            return "public-read-write";
        }

        if (!allUsersRead && !allUsersWrite && authUsersRead)
        {
            return "authenticated-read";
        }

        return null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$", RegexOptions.Compiled)]
    private static partial Regex BucketNameRegex();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.Compiled)]
    private static partial Regex IpAddressRegex();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();
}
