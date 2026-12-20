using System.Diagnostics;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.Infrastructure.Local;

/// <summary>
/// Implements IS3AccountSession over the local OS filesystem so "This PC" behaves
/// as a first-class account in S3Pane's dual-pane browser, preview, lightbox, thumbnail,
/// and drag-and-drop transfer architecture.
/// </summary>
public sealed class LocalFileSystemSession(AccountProfile profile, IActivityLogger logger) : IS3AccountSession
{
    public AccountProfile Profile { get; } = profile;
    public AccountConnectionState State { get; private set; } = AccountConnectionState.Disconnected;

    public Task TestConnectionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        State = AccountConnectionState.Connected;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BucketItem>> ListBucketsAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<BucketItem>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var items = new List<BucketItem>();

            if (OperatingSystem.IsWindows())
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!drive.IsReady)
                        {
                            continue;
                        }

                        var driveBucket = LocalFileSystemPathHelper.NormalizeBucketRoot(drive.Name);
                        var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                            ? drive.DriveType.ToString()
                            : drive.VolumeLabel.Trim();
                        var subtitle = $"{label} • {S3PathHelper.FormatByteSize(drive.AvailableFreeSpace)} free";

                        items.Add(new BucketItem(
                            Profile.Id,
                            driveBucket,
                            CreationDateUtc: null,
                            Region: subtitle));
                    }
                    catch
                    {
                        // Skip drives that cannot be queried (e.g. unmounted optical/network drives)
                    }
                }
            }
            else
            {
                string? rootSubtitle = null;
                try
                {
                    var rootDrive = new DriveInfo("/");
                    if (rootDrive.IsReady)
                    {
                        rootSubtitle = $"{S3PathHelper.FormatByteSize(rootDrive.AvailableFreeSpace)} free";
                    }
                }
                catch
                {
                    // Ignore
                }

                items.Add(new BucketItem(
                    Profile.Id,
                    LocalFileSystemPathHelper.UnixRootBucket,
                    CreationDateUtc: null,
                    Region: rootSubtitle ?? "File System Root"));
            }

            return items;
        }, ct);
    }

    public Task<bool> CanAccessBucketAsync(string bucketName, bool requesterPays = false, CancellationToken ct = default)
    {
        try
        {
            var root = LocalFileSystemPathHelper.GetRootDirectoryPath(bucketName);
            return Task.FromResult(Directory.Exists(root));
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task CreateBucketAsync(string bucketName, string? region = null, CancellationToken ct = default) =>
        throw new NotSupportedException("Cannot create new OS drives from S3Pane.");

    public Task DeleteBucketAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Cannot delete OS drives from S3Pane.");

    public Task<ObjectListPage> ListObjectsAsync(
        string bucketName,
        string prefix,
        string? continuationToken = null,
        int maxKeys = 1000,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var normalizedBucket = LocalFileSystemPathHelper.NormalizeBucketRoot(bucketName);
            var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
            var dirPath = LocalFileSystemPathHelper.ToLocalPath(normalizedBucket, normalizedPrefix);

            if (!Directory.Exists(dirPath))
            {
                throw new DirectoryNotFoundException($"Local directory not found: {dirPath}");
            }

            var startOffset = 0;
            if (!string.IsNullOrEmpty(continuationToken) && int.TryParse(continuationToken, out var parsed) && parsed >= 0)
            {
                startOffset = parsed;
            }

            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.System
            };

            var dirInfo = new DirectoryInfo(dirPath);
            var allEntries = new List<S3ObjectItem>();

            var directories = new List<DirectoryInfo>();
            try
            {
                foreach (var sub in dirInfo.EnumerateDirectories("*", enumOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    directories.Add(sub);
                }
            }
            catch (UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException($"Access denied to local folder: {dirPath}");
            }

            directories.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            foreach (var sub in directories)
            {
                DateTimeOffset? lastMod = null;
                try { lastMod = new DateTimeOffset(sub.LastWriteTimeUtc, TimeSpan.Zero); } catch { /* ignore */ }

                var folderKey = S3PathHelper.CombinePrefixAndName(normalizedPrefix, sub.Name, isFolder: true);
                allEntries.Add(new S3ObjectItem(
                    Profile.Id,
                    normalizedBucket,
                    folderKey,
                    sub.Name + "/",
                    IsPrefix: true,
                    SizeBytes: 0,
                    LastModifiedUtc: lastMod,
                    ETag: string.Empty,
                    StorageClass: "LOCAL"));
            }

            var files = new List<FileInfo>();
            try
            {
                foreach (var file in dirInfo.EnumerateFiles("*", enumOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    files.Add(file);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Partial listing if directory readable for subdirs only
            }

            files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            foreach (var file in files)
            {
                long size = 0;
                DateTime lastWriteUtc = DateTime.UnixEpoch;
                try
                {
                    size = file.Length;
                    lastWriteUtc = file.LastWriteTimeUtc;
                }
                catch
                {
                    continue;
                }

                var fileKey = S3PathHelper.CombinePrefixAndName(normalizedPrefix, file.Name, isFolder: false);
                allEntries.Add(new S3ObjectItem(
                    Profile.Id,
                    normalizedBucket,
                    fileKey,
                    file.Name,
                    IsPrefix: false,
                    SizeBytes: size,
                    LastModifiedUtc: new DateTimeOffset(lastWriteUtc, TimeSpan.Zero),
                    ETag: LocalFileSystemPathHelper.ComputeLocalETag(size, lastWriteUtc),
                    StorageClass: "LOCAL"));
            }

            var pageLimit = Math.Max(1, maxKeys);
            var slice = startOffset < allEntries.Count
                ? allEntries.Skip(startOffset).Take(pageLimit).ToList()
                : [];
            var nextOffset = startOffset + slice.Count;
            var isTruncated = nextOffset < allEntries.Count;
            var prefixCount = slice.Count(x => x.IsPrefix);
            var objectCount = slice.Count - prefixCount;

            return new ObjectListPage(
                slice,
                isTruncated ? nextOffset.ToString() : null,
                isTruncated,
                prefixCount,
                objectCount);
        }, ct);
    }

    public Task CreateFolderAsync(string bucketName, string folderKey, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var localPath = LocalFileSystemPathHelper.ToLocalPath(bucketName, folderKey);
            Directory.CreateDirectory(localPath);
            logger.LogSuccess(Profile.Id, Profile.DisplayName, "Local:CreateFolder", $"Created local folder '{localPath}'.", bucketName, folderKey);
        }, ct);
    }

    public Task<ObjectDetailedMetadata> GetObjectMetadataAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var localPath = LocalFileSystemPathHelper.ToLocalPath(address.BucketName, address.Key);
            var info = new FileInfo(localPath);
            if (!info.Exists)
            {
                throw new FileNotFoundException($"Local file not found: {localPath}", localPath);
            }

            var lastWriteUtc = info.LastWriteTimeUtc;
            var createdUtc = info.CreationTimeUtc;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Full Path"] = info.FullName,
                ["Directory"] = info.DirectoryName ?? string.Empty,
                ["Extension"] = string.IsNullOrEmpty(info.Extension) ? "(none)" : info.Extension,
                ["Attributes"] = info.Attributes.ToString(),
                ["Created"] = new DateTimeOffset(createdUtc, TimeSpan.Zero).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"),
                ["Read-Only"] = info.IsReadOnly ? "Yes" : "No"
            };

            return new ObjectDetailedMetadata(
                address,
                S3PathHelper.GuessContentType(info.Name),
                info.Length,
                LocalFileSystemPathHelper.ComputeLocalETag(info.Length, lastWriteUtc),
                new DateTimeOffset(lastWriteUtc, TimeSpan.Zero),
                StorageClass: "LOCAL",
                ServerSideEncryption: "None (Local Disk)",
                VersionId: null,
                CacheControl: null,
                ContentDisposition: null,
                ContentEncoding: null,
                Expires: null,
                Headers: headers,
                UserMetadata: new Dictionary<string, string>());
        }, ct);
    }

    public async Task<ObjectPreviewSlice> ReadObjectSliceAsync(
        ObjectAddress address,
        int maxBytes = 262_144,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        var localPath = LocalFileSystemPathHelper.ToLocalPath(address.BucketName, address.Key);
        var info = new FileInfo(localPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"Local file not found: {localPath}", localPath);
        }

        var totalSize = info.Length;
        var toRead = (int)Math.Min(Math.Max(0, maxBytes), totalSize);
        var buffer = new byte[toRead];
        var totalRead = 0;

        if (toRead > 0)
        {
            await using var fs = new FileStream(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65_536,
                useAsync: true);

            while (totalRead < toRead)
            {
                var read = await fs.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), ct);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }
        }

        if (totalRead != buffer.Length)
        {
            Array.Resize(ref buffer, totalRead);
        }

        return new ObjectPreviewSlice(
            address,
            S3PathHelper.GuessContentType(info.Name),
            totalSize,
            buffer,
            IsTruncated: totalRead < totalSize);
    }

    public Task<Stream> OpenReadStreamAsync(
        ObjectAddress address,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var localPath = LocalFileSystemPathHelper.ToLocalPath(address.BucketName, address.Key);
        Stream fs = new FileStream(
            localPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 131_072,
            useAsync: true);
        return Task.FromResult(fs);
    }

    public Task<Stream> OpenReadRangeStreamAsync(
        ObjectAddress address,
        long startByte,
        long endByteInclusive,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var localPath = LocalFileSystemPathHelper.ToLocalPath(address.BucketName, address.Key);
        var fs = new FileStream(
            localPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 131_072,
            useAsync: true);

        try
        {
            fs.Seek(startByte, SeekOrigin.Begin);
            var maxLength = Math.Max(0, endByteInclusive - startByte + 1);
            Stream bounded = new BoundedReadOnlyStream(fs, maxLength);
            return Task.FromResult(bounded);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public Task<IReadOnlyList<S3ObjectItem>> ListAllObjectsRecursiveAsync(
        string bucketName,
        string prefix,
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<S3ObjectItem>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var normalizedBucket = LocalFileSystemPathHelper.NormalizeBucketRoot(bucketName);
            var normalizedPrefix = S3PathHelper.NormalizePrefix(prefix);
            var dirPath = LocalFileSystemPathHelper.ToLocalPath(normalizedBucket, normalizedPrefix);
            var results = new List<S3ObjectItem>();

            if (!Directory.Exists(dirPath))
            {
                return results;
            }

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var filePath in Directory.EnumerateFiles(dirPath, "*", enumOptions))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(filePath);
                    var relative = Path.GetRelativePath(dirPath, filePath).Replace('\\', '/');
                    var key = S3PathHelper.CombinePrefixAndName(normalizedPrefix, relative, isFolder: false);
                    var lastWriteUtc = info.LastWriteTimeUtc;

                    results.Add(new S3ObjectItem(
                        Profile.Id,
                        normalizedBucket,
                        key,
                        relative,
                        IsPrefix: false,
                        SizeBytes: info.Length,
                        LastModifiedUtc: new DateTimeOffset(lastWriteUtc, TimeSpan.Zero),
                        ETag: LocalFileSystemPathHelper.ComputeLocalETag(info.Length, lastWriteUtc),
                        StorageClass: "LOCAL"));
                }
                catch
                {
                    // Skip inaccessible individual files
                }
            }

            return results;
        }, ct);
    }

    public async Task UploadStreamAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var localPath = LocalFileSystemPathHelper.ToLocalPath(bucketName, key);
        var parentDir = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await using var outFs = new FileStream(
            localPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 131_072,
            useAsync: true);

        var buffer = new byte[131_072];
        long totalWritten = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, ct)) > 0)
        {
            await outFs.WriteAsync(buffer.AsMemory(0, read), ct);
            totalWritten += read;
            progress?.Report(totalWritten);
        }
    }

    public Task UploadStreamWithSecurityAsync(
        string bucketName,
        string key,
        Stream content,
        long? contentLength = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMetadata = null,
        UploadSecurityOptions? securityOptions = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default) =>
        UploadStreamAsync(bucketName, key, content, contentLength, contentType, userMetadata, progress, ct);

    public async Task ServerSideCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        CancellationToken ct = default)
    {
        var srcPath = LocalFileSystemPathHelper.ToLocalPath(sourceBucket, sourceKey);
        var dstPath = LocalFileSystemPathHelper.ToLocalPath(destinationBucket, destinationKey);
        var sw = Stopwatch.StartNew();

        if (string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(dstPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        var parentDir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await using (var srcFs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131_072, useAsync: true))
        await using (var dstFs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 131_072, useAsync: true))
        {
            await srcFs.CopyToAsync(dstFs, 131_072, ct);
        }

        logger.LogSuccess(Profile.Id, Profile.DisplayName, "Local:Copy", $"Copied '{srcPath}' -> '{dstPath}'.", destinationBucket, destinationKey, durationMs: sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Fast native OS rename / move (O(1) on the same drive/volume).
    /// </summary>
    public Task MoveLocalAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        bool isFolder,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var srcPath = LocalFileSystemPathHelper.ToLocalPath(sourceBucket, sourceKey);
            var dstPath = LocalFileSystemPathHelper.ToLocalPath(destinationBucket, destinationKey);
            var sw = Stopwatch.StartNew();

            var parentDir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            if (isFolder)
            {
                Directory.Move(srcPath, dstPath);
            }
            else
            {
                File.Move(srcPath, dstPath, overwrite: true);
            }

            logger.LogSuccess(Profile.Id, Profile.DisplayName, "Local:Move", $"Moved '{srcPath}' -> '{dstPath}'.", destinationBucket, destinationKey, durationMs: sw.ElapsedMilliseconds);
        }, ct);
    }

    public Task<int> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<string> keys,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var deleted = 0;
            var folderPaths = new List<string>();

            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var localPath = LocalFileSystemPathHelper.ToLocalPath(bucketName, key);
                if (key.EndsWith('/') || Directory.Exists(localPath))
                {
                    folderPaths.Add(localPath);
                    continue;
                }

                if (File.Exists(localPath))
                {
                    ClearReadOnlyAttributeIfNeeded(localPath);
                    File.Delete(localPath);
                    deleted++;
                }
            }

            // Delete directories deepest-first so nested folders are removed cleanly
            folderPaths.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (var dirPath in folderPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(dirPath))
                {
                    Directory.Delete(dirPath, recursive: true);
                    deleted++;
                }
            }

            if (deleted > 0)
            {
                logger.LogSuccess(Profile.Id, Profile.DisplayName, "Local:Delete", $"Deleted {deleted} local item(s) from {bucketName}.", bucketName);
            }

            return deleted;
        }, ct);
    }

    public Task<BucketMetricsSummary> CalculatePrefixMetricsAsync(
        string bucketName,
        string prefix = "",
        bool requesterPays = false,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var dirPath = LocalFileSystemPathHelper.ToLocalPath(bucketName, prefix);
            long totalObjects = 0;
            long totalBytes = 0;

            if (Directory.Exists(dirPath))
            {
                var enumOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                };

                foreach (var filePath in Directory.EnumerateFiles(dirPath, "*", enumOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        totalBytes += new FileInfo(filePath).Length;
                        totalObjects++;
                    }
                    catch
                    {
                        // Skip inaccessible files
                    }
                }
            }

            return new BucketMetricsSummary(
                bucketName,
                prefix,
                totalObjects,
                totalBytes,
                new Dictionary<string, long> { ["LOCAL"] = totalBytes },
                new Dictionary<string, long> { ["LOCAL"] = totalObjects });
        }, ct);
    }

    // Cloud-only operations — return clean NotSupportedException so UI inspectors handle them gracefully without red error spam
    public Task<string> InitiateMultipartUploadAsync(string bucketName, string key, string? contentType = null, IReadOnlyDictionary<string, string>? userMetadata = null, UploadSecurityOptions? securityOptions = null, CancellationToken ct = default) =>
        throw new NotSupportedException("Multipart upload is only applicable to S3 cloud accounts.");

    public Task<UploadedPartInfo> UploadPartAsync(string bucketName, string key, string uploadId, int partNumber, Stream partStream, long partSize, CancellationToken ct = default) =>
        throw new NotSupportedException("Multipart upload is only applicable to S3 cloud accounts.");

    public Task<string> CompleteMultipartUploadAsync(string bucketName, string key, string uploadId, IReadOnlyList<UploadedPartInfo> parts, CancellationToken ct = default) =>
        throw new NotSupportedException("Multipart upload is only applicable to S3 cloud accounts.");

    public Task AbortMultipartUploadAsync(string bucketName, string key, string uploadId, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<IncompleteMultipartUploadInfo>> ListIncompleteMultipartUploadsAsync(string bucketName, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<IncompleteMultipartUploadInfo>>([]);

    public Task<string> GetBucketPolicyAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Bucket policy is not applicable to Local File System.");

    public Task PutBucketPolicyAsync(string bucketName, string policyJson, CancellationToken ct = default) =>
        throw new NotSupportedException("Bucket policy is not applicable to Local File System.");

    public Task DeleteBucketPolicyAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Bucket policy is not applicable to Local File System.");

    public Task<BucketPublicAccessBlockConfig> GetPublicAccessBlockAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Public Access Block is not applicable to Local File System.");

    public Task PutPublicAccessBlockAsync(string bucketName, BucketPublicAccessBlockConfig config, CancellationToken ct = default) =>
        throw new NotSupportedException("Public Access Block is not applicable to Local File System.");

    public Task<IReadOnlyList<BucketCorsRuleItem>> GetBucketCorsAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("CORS is not applicable to Local File System.");

    public Task PutBucketCorsAsync(string bucketName, IReadOnlyList<BucketCorsRuleItem> rules, CancellationToken ct = default) =>
        throw new NotSupportedException("CORS is not applicable to Local File System.");

    public Task DeleteBucketCorsAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("CORS is not applicable to Local File System.");

    public Task<IReadOnlyList<BucketLifecycleRuleItem>> GetBucketLifecycleAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Lifecycle rules are not applicable to Local File System.");

    public Task PutBucketLifecycleAsync(string bucketName, IReadOnlyList<BucketLifecycleRuleItem> rules, CancellationToken ct = default) =>
        throw new NotSupportedException("Lifecycle rules are not applicable to Local File System.");

    public Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Lifecycle rules are not applicable to Local File System.");

    public Task<BucketWebsiteConfig> GetBucketWebsiteAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Static Website Hosting is not applicable to Local File System.");

    public Task PutBucketWebsiteAsync(string bucketName, BucketWebsiteConfig config, CancellationToken ct = default) =>
        throw new NotSupportedException("Static Website Hosting is not applicable to Local File System.");

    public Task DeleteBucketWebsiteAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Static Website Hosting is not applicable to Local File System.");

    public Task<BucketLoggingConfig> GetBucketLoggingAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Access Logging is not applicable to Local File System.");

    public Task PutBucketLoggingAsync(string bucketName, BucketLoggingConfig config, CancellationToken ct = default) =>
        throw new NotSupportedException("Access Logging is not applicable to Local File System.");

    public Task<IReadOnlyList<BucketTagEntry>> GetBucketTagsAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Bucket Tags are not applicable to Local File System.");

    public Task PutBucketTagsAsync(string bucketName, IReadOnlyList<BucketTagEntry> tags, CancellationToken ct = default) =>
        throw new NotSupportedException("Bucket Tags are not applicable to Local File System.");

    public Task<bool> GetBucketAccelerationAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Transfer Acceleration is not applicable to Local File System.");

    public Task PutBucketAccelerationAsync(string bucketName, bool enabled, CancellationToken ct = default) =>
        throw new NotSupportedException("Transfer Acceleration is not applicable to Local File System.");

    public Task<BucketVersioningConfig> GetBucketVersioningAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("Versioning is not applicable to Local File System.");

    public Task PutBucketVersioningAsync(string bucketName, BucketVersioningConfig config, CancellationToken ct = default) =>
        throw new NotSupportedException("Versioning is not applicable to Local File System.");

    public Task<IReadOnlyList<ObjectVersionItem>> ListObjectVersionsAsync(string bucketName, string prefix, int maxKeys = 1000, CancellationToken ct = default) =>
        throw new NotSupportedException("Object Versioning is only available on S3 cloud buckets (not Local File System).");

    public Task DeleteObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default) =>
        throw new NotSupportedException("Object Versioning is not applicable to Local File System.");

    public Task RestoreObjectVersionAsync(string bucketName, string key, string versionId, CancellationToken ct = default) =>
        throw new NotSupportedException("Object Versioning is not applicable to Local File System.");

    public Task UpdateObjectHeadersAndStorageClassAsync(ObjectHeadersUpdateRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException("HTTP Headers and Storage Classes are only applicable to S3 cloud objects.");

    public Task RestoreGlacierObjectAsync(GlacierRestoreRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException("Glacier Restore is not applicable to Local File System.");

    public string GeneratePresignedUrl(string bucketName, string key, PresignedUrlMode mode, TimeSpan expiresIn, string? versionId = null, string? customDomain = null, bool useHttps = true, PresignedResponseDisposition responseDisposition = PresignedResponseDisposition.Default) =>
        throw new NotSupportedException("Presigned URLs are only applicable to S3 cloud objects.");

    public Task<ObjectAclInfo> GetObjectAclAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException("Local files use OS permissions (NTFS/POSIX), not S3 ACLs.");

    public Task PutObjectCannedAclAsync(string bucketName, string key, string cannedAcl, string? versionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 ACLs are not applicable to Local File System.");

    public Task PutObjectAclGrantsAsync(string bucketName, string key, ObjectAclInfo acl, string? versionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 ACLs are not applicable to Local File System.");

    public Task<ObjectAclInfo> GetBucketAclAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 ACLs are not applicable to Local File System.");

    public Task PutBucketCannedAclAsync(string bucketName, string cannedAcl, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 ACLs are not applicable to Local File System.");

    public Task<BucketObjectLockDefaultConfig> GetBucketObjectLockConfigAsync(string bucketName, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 Object Lock (WORM) is not applicable to Local File System.");

    public Task PutBucketObjectLockConfigAsync(string bucketName, BucketObjectLockDefaultConfig config, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 Object Lock (WORM) is not applicable to Local File System.");

    public Task<ObjectLockStatus> GetObjectLockStatusAsync(string bucketName, string key, string? versionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 Object Lock (WORM) is not applicable to Local File System.");

    public Task PutObjectRetentionAsync(string bucketName, string key, ObjectLockRetentionMode mode, DateTimeOffset retainUntilUtc, string? versionId = null, bool bypassGovernance = false, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 Object Lock (WORM) is not applicable to Local File System.");

    public Task PutObjectLegalHoldAsync(string bucketName, string key, bool enabled, string? versionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException("S3 Object Lock (WORM) is not applicable to Local File System.");

    public ValueTask DisposeAsync()
    {
        State = AccountConnectionState.Disconnected;
        return ValueTask.CompletedTask;
    }

    private static void ClearReadOnlyAttributeIfNeeded(string filePath)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Ignore attribute errors and let File.Delete report any real permission failure
        }
    }

    private sealed class BoundedReadOnlyStream(Stream inner, long maxLength) : Stream
    {
        private readonly long _length = maxLength;
        private long _remaining = maxLength;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var toRead = (int)Math.Min(count, _remaining);
            var read = inner.Read(buffer, offset, toRead);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var read = await inner.ReadAsync(buffer[..toRead], cancellationToken);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
