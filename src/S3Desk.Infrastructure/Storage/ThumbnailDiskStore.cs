using System.Security.Cryptography;
using System.Text;
using S3Desk.Core.Abstractions;
using S3Desk.Infrastructure.Security;

namespace S3Desk.Infrastructure.Storage;

/// <summary>
/// Multi-account isolated disk cache for sanitized, re-encoded thumbnails.
/// Uses SHA-256 cache keys over (AccountId, Bucket, Key, ETag, Width) so accounts never collide,
/// updates invalidate automatically on ETag change, and path traversal is structurally impossible.
/// </summary>
public sealed class ThumbnailDiskStore : IThumbnailDiskStore
{
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _budgetLock = new(1, 1);

    public ThumbnailDiskStore(string? appDataDirectory = null)
    {
        var baseDir = appDataDirectory ?? AppDataPathProvider.GetAppDataDirectory();
        _cacheDirectory = Path.Combine(baseDir, "cache", "thumbs");
        Directory.CreateDirectory(_cacheDirectory);
        RestrictDirectoryPermissions(_cacheDirectory);
    }

    private static void RestrictDirectoryPermissions(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best-effort owner-only directory permissions
            }
        }
    }

    public string ComputeCacheKey(Guid accountId, string bucketName, string key, string? etag, int targetWidth)
    {
        var raw = $"{accountId:D}|{bucketName}|{key}|{etag ?? string.Empty}|{targetWidth}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public byte[]? TryRead(string cacheKey, TimeSpan ttl)
    {
        var path = ResolveSafePath(cacheKey);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (DateTime.UtcNow - info.LastWriteTimeUtc > ttl)
            {
                File.Delete(path);
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { /* ignore */ }
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public void WriteAtomic(string cacheKey, byte[] cleanImageBytes)
    {
        var path = ResolveSafePath(cacheKey);
        if (path is null || cleanImageBytes.Length == 0)
        {
            return;
        }

        string? tmpPath = null;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            RestrictDirectoryPermissions(_cacheDirectory);
            tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";

            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
            {
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tmpPath, opts))
            {
                fs.Write(cleanImageBytes);
            }

            File.Move(tmpPath, path, overwrite: true);
            tmpPath = null; // Successfully moved
        }
        catch
        {
            // Disk cache write is best-effort; always clean up leaked .tmp file
            if (tmpPath is not null)
            {
                try { File.Delete(tmpPath); } catch { /* ignore */ }
            }
        }
    }

    public async Task EnforceBudgetAsync(long maxBytes, TimeSpan ttl, CancellationToken ct = default)
    {
        // Coalesce concurrent cleanup requests so two tasks never race deleting the same entries
        if (!await _budgetLock.WaitAsync(0, ct))
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                if (!Directory.Exists(_cacheDirectory))
                {
                    return;
                }

                var now = DateTime.UtcNow;

                // Sweep any orphaned .tmp files older than 5 minutes
                foreach (var tmpFile in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        var fi = new FileInfo(tmpFile);
                        if (now - fi.LastWriteTimeUtc > TimeSpan.FromMinutes(5))
                        {
                            fi.Delete();
                        }
                    }
                    catch
                    {
                        // Ignore in-use tmp
                    }
                }

                var entries = new List<FileInfo>();
                long totalBytes = 0;

                foreach (var filePath in Directory.EnumerateFiles(_cacheDirectory, "*.thumb"))
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        var fi = new FileInfo(filePath);
                        if (now - fi.LastWriteTimeUtc > ttl)
                        {
                            fi.Delete();
                            continue;
                        }

                        totalBytes += fi.Length;
                        entries.Add(fi);
                    }
                    catch
                    {
                        // Ignore transient IO race
                    }
                }

                if (totalBytes <= maxBytes)
                {
                    return;
                }

                // Evict least-recently accessed files first until under 85% of budget
                var targetBytes = (long)(maxBytes * 0.85);
                foreach (var fi in entries.OrderBy(f => f.LastAccessTimeUtc))
                {
                    if (ct.IsCancellationRequested || totalBytes <= targetBytes)
                    {
                        break;
                    }

                    try
                    {
                        var len = fi.Length;
                        fi.Delete();
                        totalBytes -= len;
                    }
                    catch
                    {
                        // Ignore
                    }
                }
            }, ct);
        }
        finally
        {
            _budgetLock.Release();
        }
    }

    public Task ClearAllAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_cacheDirectory))
            {
                if (ct.IsCancellationRequested) return;
                try { File.Delete(file); } catch { /* ignore */ }
            }
        }, ct);
    }

    public (int FileCount, long TotalBytes) GetDiskStats()
    {
        if (!Directory.Exists(_cacheDirectory))
        {
            return (0, 0);
        }

        var count = 0;
        long total = 0;
        foreach (var filePath in Directory.EnumerateFiles(_cacheDirectory, "*.thumb"))
        {
            try
            {
                total += new FileInfo(filePath).Length;
                count++;
            }
            catch
            {
                // Ignore
            }
        }

        return (count, total);
    }

    private string? ResolveSafePath(string cacheKey)
    {
        if (string.IsNullOrEmpty(cacheKey) || cacheKey.Length != 64)
        {
            return null;
        }

        foreach (var ch in cacheKey)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isHex)
            {
                return null;
            }
        }

        return Path.Combine(_cacheDirectory, $"{cacheKey}.thumb");
    }
}
