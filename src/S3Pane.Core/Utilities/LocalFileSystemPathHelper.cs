using S3Pane.Core.Models;

namespace S3Pane.Core.Utilities;

/// <summary>
/// Canonical bidirectional mapper between S3Pane's (BucketName, Key) browser abstraction
/// and native OS filesystem paths for the built-in "This PC" local account.
///
/// Windows mapping:
///   BucketName = "C:" (drive root without trailing slash)
///   Key        = "Users/alice/Downloads/report.pdf" (or "Users/alice/Downloads/" for folder)
///   LocalPath  = "C:\Users\alice\Downloads\report.pdf"
///
/// Unix / macOS mapping:
///   BucketName = "/"
///   Key        = "Users/alice/Downloads/report.pdf" (or "home/alice/" for folder)
///   LocalPath  = "/Users/alice/Downloads/report.pdf"
/// </summary>
public static class LocalFileSystemPathHelper
{
    public static readonly Guid LocalAccountId = new("00000000-0000-0000-0000-000000000001");
    public const string UnixRootBucket = "/";

    public static AccountProfile CreateBuiltInProfile() => new()
    {
        Id = LocalAccountId,
        DisplayName = OperatingSystem.IsWindows()
            ? "This PC"
            : OperatingSystem.IsMacOS()
                ? "This Mac"
                : "Local Computer",
        Alias = "local",
        ProviderType = StorageProviderType.LocalFileSystem,
        AuthMode = AccountAuthMode.Anonymous,
        AccentColorHex = "#14B8A6",
        ServiceUrl = string.Empty,
        Region = "local",
        ForcePathStyle = false,
        UseHttps = false,
        MaxConcurrentTransfers = 8,
        AutoConnectOnStartup = true,
        DefaultRequesterPays = false
    };

    public static string NormalizeBucketRoot(string bucketName)
    {
        var trimmed = (bucketName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "/")
        {
            return UnixRootBucket;
        }

        // Windows drive: "c:", "C:\", "C:/" -> "C:"
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        return trimmed.TrimEnd('/', '\\');
    }

    public static string GetRootDirectoryPath(string bucketName)
    {
        var normalized = NormalizeBucketRoot(bucketName);
        if (normalized == UnixRootBucket)
        {
            return "/";
        }

        if (normalized.Length == 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            return normalized + Path.DirectorySeparatorChar;
        }

        return normalized.EndsWith(Path.DirectorySeparatorChar)
            ? normalized
            : normalized + Path.DirectorySeparatorChar;
    }

    public static string ToLocalPath(string bucketName, string? keyOrPrefix)
    {
        var root = GetRootDirectoryPath(bucketName);
        if (string.IsNullOrWhiteSpace(keyOrPrefix))
        {
            return root;
        }

        var cleaned = keyOrPrefix.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(cleaned))
        {
            return root;
        }

        var segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
            {
                throw new UnauthorizedAccessException($"Path traversal segment '{seg}' is not allowed.");
            }
        }

        var combined = root + string.Join(Path.DirectorySeparatorChar, segments);
        return combined;
    }

    public static string ToDisplayPath(string bucketName, string? keyOrPrefix, bool trailingSeparatorForFolder = true)
    {
        var path = ToLocalPath(bucketName, keyOrPrefix);
        var isFolder = string.IsNullOrEmpty(keyOrPrefix) || keyOrPrefix.EndsWith('/') || keyOrPrefix.EndsWith('\\');
        if (trailingSeparatorForFolder && isFolder && !path.EndsWith(Path.DirectorySeparatorChar))
        {
            return path + Path.DirectorySeparatorChar;
        }

        return path;
    }

    public static string FormatLocationUri(AccountProfile account, string bucketName, string? keyOrPrefix) =>
        account.IsLocalFileSystem
            ? ToDisplayPath(bucketName, keyOrPrefix, trailingSeparatorForFolder: true)
            : new ObjectAddress(account.Id, bucketName, keyOrPrefix ?? string.Empty).ToDisplayUri(account.Alias);

    public static bool TryParseLocalPath(
        string? rawPath,
        out string bucketName,
        out string key,
        out bool isFolderHint)
    {
        bucketName = string.Empty;
        key = string.Empty;
        isFolderHint = false;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        var trimmed = rawPath.Trim().Trim('"');
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            trimmed = fileUri.LocalPath;
        }

        isFolderHint = trimmed.EndsWith('\\') || trimmed.EndsWith('/');

        // Windows drive path: C:, C:\, C:\Users\foo, C:/Users/foo
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            bucketName = $"{char.ToUpperInvariant(trimmed[0])}:";
            var rest = trimmed.Length > 2 ? trimmed[2..] : string.Empty;
            var normalizedRest = rest.Replace('\\', '/').Trim('/');
            key = string.IsNullOrEmpty(normalizedRest)
                ? string.Empty
                : isFolderHint ? normalizedRest + "/" : normalizedRest;
            return true;
        }

        // Unix absolute path: / or /home/user/...
        if (trimmed.StartsWith('/'))
        {
            bucketName = UnixRootBucket;
            var normalizedRest = trimmed.Replace('\\', '/').Trim('/');
            key = string.IsNullOrEmpty(normalizedRest)
                ? string.Empty
                : isFolderHint ? normalizedRest + "/" : normalizedRest;
            return true;
        }

        return false;
    }

    public static bool TryGetSpecialFolderLocation(
        Environment.SpecialFolder folder,
        out string bucketName,
        out string prefix)
    {
        bucketName = string.Empty;
        prefix = string.Empty;

        try
        {
            var path = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return false;
            }

            if (TryParseLocalPath(path, out var b, out var k, out _))
            {
                bucketName = b;
                prefix = S3PathHelper.NormalizePrefix(k);
                return true;
            }
        }
        catch
        {
            // Ignore inaccessible OS special folder
        }

        return false;
    }

    public static bool TryGetDownloadsFolderLocation(out string bucketName, out string prefix)
    {
        bucketName = string.Empty;
        prefix = string.Empty;

        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                var downloads = Path.Combine(home, "Downloads");
                if (Directory.Exists(downloads) && TryParseLocalPath(downloads, out var b, out var k, out _))
                {
                    bucketName = b;
                    prefix = S3PathHelper.NormalizePrefix(k);
                    return true;
                }
            }
        }
        catch
        {
            // Ignore
        }

        return false;
    }

    public static string ComputeLocalETag(long length, DateTime lastWriteTimeUtc) =>
        $"{length:x}-{lastWriteTimeUtc.Ticks:x}";
}
