using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.TransferEngine;

public sealed class SyncEngine(
    IMultiAccountConnectionPool pool,
    ITransferQueueService transferQueue,
    IActivityLogger logger) : ISyncEngine
{
    public async Task<SyncPlan> AnalyzeAsync(
        SyncRequest request,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (request.Source.Kind == SyncEndpointKind.LocalDirectory &&
            request.Destination.Kind == SyncEndpointKind.LocalDirectory)
        {
            throw new InvalidOperationException("At least one sync endpoint must be an S3 bucket/prefix.");
        }

        // Guard against catastrophic Mirror wipe if the source local folder path is a typo or unmounted drive!
        if (request.Source.Kind == SyncEndpointKind.LocalDirectory &&
            (string.IsNullOrWhiteSpace(request.Source.LocalPath) || !Directory.Exists(request.Source.LocalPath)))
        {
            throw new DirectoryNotFoundException(
                $"Source local directory does not exist: '{request.Source.LocalPath}'. Sync aborted to prevent unintended destination deletions.");
        }

        // S3 keys are strictly case-sensitive; preserve exact casing when syncing S3 <-> S3
        var pathComparer = request.Source.Kind == SyncEndpointKind.S3BucketPrefix &&
                           request.Destination.Kind == SyncEndpointKind.S3BucketPrefix
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

        statusProgress?.Report($"Scanning source: {request.Source.DisplayPath}...");
        var sourceEntries = await ScanEndpointAsync(request.Source, request.IncludePatterns, request.ExcludePatterns, pathComparer, ct);

        statusProgress?.Report($"Scanning destination: {request.Destination.DisplayPath}...");
        var destEntries = await ScanEndpointAsync(request.Destination, request.IncludePatterns, request.ExcludePatterns, pathComparer, ct);

        statusProgress?.Report($"Comparing {sourceEntries.Count} source item(s) against {destEntries.Count} destination item(s)...");
        var actions = new List<SyncActionItem>();
        var allPaths = new SortedSet<string>(sourceEntries.Keys, pathComparer);
        foreach (var k in destEntries.Keys)
        {
            allPaths.Add(k);
        }

        var forwardAction = ResolveForwardAction(request.Source, request.Destination);
        var reverseAction = ResolveReverseAction(request.Source, request.Destination);

        foreach (var relPath in allPaths)
        {
            ct.ThrowIfCancellationRequested();
            var hasSrc = sourceEntries.TryGetValue(relPath, out var src);
            var hasDst = destEntries.TryGetValue(relPath, out var dst);

            if (hasSrc && !hasDst)
            {
                actions.Add(new SyncActionItem
                {
                    RelativePath = relPath,
                    Action = forwardAction,
                    SourceSizeBytes = src!.SizeBytes,
                    SourceModifiedUtc = src.LastModifiedUtc,
                    SourceETag = src.ETag,
                    Reason = "Missing in destination"
                });
                continue;
            }

            if (!hasSrc && hasDst)
            {
                if (request.Mode == SyncMode.OneWayMirror)
                {
                    actions.Add(new SyncActionItem
                    {
                        RelativePath = relPath,
                        Action = SyncActionKind.DeleteDestination,
                        DestinationSizeBytes = dst!.SizeBytes,
                        DestinationModifiedUtc = dst.LastModifiedUtc,
                        DestinationETag = dst.ETag,
                        Reason = "Extraneous in destination (Mirror delete)"
                    });
                }
                else if (request.Mode == SyncMode.TwoWayBidirectional)
                {
                    actions.Add(new SyncActionItem
                    {
                        RelativePath = relPath,
                        Action = reverseAction,
                        DestinationSizeBytes = dst!.SizeBytes,
                        DestinationModifiedUtc = dst.LastModifiedUtc,
                        DestinationETag = dst.ETag,
                        Reason = "Only in destination (Two-Way sync back)"
                    });
                }
                else
                {
                    actions.Add(new SyncActionItem
                    {
                        RelativePath = relPath,
                        Action = SyncActionKind.SkipIdentical,
                        DestinationSizeBytes = dst!.SizeBytes,
                        DestinationModifiedUtc = dst.LastModifiedUtc,
                        DestinationETag = dst.ETag,
                        Reason = "Destination-only (kept in One-Way Copy)"
                    });
                }

                continue;
            }

            // Present on both sides -> compare
            var comparison = await CompareEntriesAsync(src!, dst!, request, ct);
            if (comparison.AreIdentical)
            {
                actions.Add(new SyncActionItem
                {
                    RelativePath = relPath,
                    Action = SyncActionKind.SkipIdentical,
                    SourceSizeBytes = src!.SizeBytes,
                    SourceModifiedUtc = src.LastModifiedUtc,
                    SourceETag = comparison.SourceHash ?? src.ETag,
                    DestinationSizeBytes = dst!.SizeBytes,
                    DestinationModifiedUtc = dst.LastModifiedUtc,
                    DestinationETag = comparison.DestHash ?? dst.ETag,
                    Reason = comparison.Reason
                });
            }
            else if (request.Mode == SyncMode.TwoWayBidirectional && comparison.DestinationIsNewer)
            {
                actions.Add(new SyncActionItem
                {
                    RelativePath = relPath,
                    Action = reverseAction,
                    SourceSizeBytes = src!.SizeBytes,
                    SourceModifiedUtc = src.LastModifiedUtc,
                    SourceETag = comparison.SourceHash ?? src.ETag,
                    DestinationSizeBytes = dst!.SizeBytes,
                    DestinationModifiedUtc = dst.LastModifiedUtc,
                    DestinationETag = comparison.DestHash ?? dst.ETag,
                    Reason = "Destination newer (Two-Way sync back)"
                });
            }
            else
            {
                actions.Add(new SyncActionItem
                {
                    RelativePath = relPath,
                    Action = forwardAction,
                    SourceSizeBytes = src!.SizeBytes,
                    SourceModifiedUtc = src.LastModifiedUtc,
                    SourceETag = comparison.SourceHash ?? src.ETag,
                    DestinationSizeBytes = dst!.SizeBytes,
                    DestinationModifiedUtc = dst.LastModifiedUtc,
                    DestinationETag = comparison.DestHash ?? dst.ETag,
                    Reason = comparison.Reason
                });
            }
        }

        // Order: transfers -> deletes -> skipped
        var ordered = actions
            .OrderBy(a => a.Action == SyncActionKind.SkipIdentical ? 2 : a.Action is SyncActionKind.DeleteDestination or SyncActionKind.DeleteSource ? 1 : 0)
            .ThenBy(a => a.RelativePath, pathComparer)
            .ToList();

        statusProgress?.Report($"Analysis complete: {ordered.Count} total items evaluated.");
        return new SyncPlan { Request = request, Actions = ordered };
    }

    public async Task<int> ExecutePlanAsync(
        SyncPlan plan,
        IReadOnlyList<SyncActionItem> selectedActions,
        CancellationToken ct = default)
    {
        var req = plan.Request;
        var executedCount = 0;
        var destS3Deletes = new List<string>();
        var sourceS3Deletes = new List<string>();

        foreach (var item in selectedActions)
        {
            ct.ThrowIfCancellationRequested();

            switch (item.Action)
            {
                case SyncActionKind.SkipIdentical:
                    break;

                case SyncActionKind.Upload:
                    transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.Upload,
                        SourceAccountName = "Local",
                        SourceLocalPath = CombineLocalPath(req.Source.LocalPath!, item.RelativePath),
                        DestinationAccountId = req.Destination.AccountId,
                        DestinationAccountName = req.Destination.AccountAlias,
                        DestinationBucket = req.Destination.BucketName,
                        DestinationKey = S3PathHelper.CombinePrefixAndName(req.Destination.Prefix, item.RelativePath),
                        TotalBytes = Math.Max(0, item.SourceSizeBytes)
                    });
                    executedCount++;
                    break;

                case SyncActionKind.Download:
                    transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.Download,
                        SourceAccountId = req.Source.AccountId,
                        SourceAccountName = req.Source.AccountAlias,
                        SourceBucket = req.Source.BucketName,
                        SourceKey = S3PathHelper.CombinePrefixAndName(req.Source.Prefix, item.RelativePath),
                        DestinationAccountName = "Local",
                        DestinationLocalPath = CombineLocalPath(req.Destination.LocalPath!, item.RelativePath),
                        TotalBytes = Math.Max(0, item.SourceSizeBytes)
                    });
                    executedCount++;
                    break;

                case SyncActionKind.SameAccountCopy:
                case SyncActionKind.CrossAccountStreamCopy:
                    transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = item.Action == SyncActionKind.SameAccountCopy
                            ? TransferDirection.SameAccountCopy
                            : TransferDirection.CrossAccountStreamCopy,
                        SourceAccountId = req.Source.AccountId,
                        SourceAccountName = req.Source.AccountAlias,
                        SourceBucket = req.Source.BucketName,
                        SourceKey = S3PathHelper.CombinePrefixAndName(req.Source.Prefix, item.RelativePath),
                        DestinationAccountId = req.Destination.AccountId,
                        DestinationAccountName = req.Destination.AccountAlias,
                        DestinationBucket = req.Destination.BucketName,
                        DestinationKey = S3PathHelper.CombinePrefixAndName(req.Destination.Prefix, item.RelativePath),
                        TotalBytes = Math.Max(0, item.SourceSizeBytes)
                    });
                    executedCount++;
                    break;

                case SyncActionKind.UploadToSource:
                    // Destination -> Source (either Local Dest -> S3 Src, or S3 Dest -> S3 Src)
                    if (req.Destination.Kind == SyncEndpointKind.LocalDirectory)
                    {
                        transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = TransferDirection.Upload,
                            SourceAccountName = "Local",
                            SourceLocalPath = CombineLocalPath(req.Destination.LocalPath!, item.RelativePath),
                            DestinationAccountId = req.Source.AccountId,
                            DestinationAccountName = req.Source.AccountAlias,
                            DestinationBucket = req.Source.BucketName,
                            DestinationKey = S3PathHelper.CombinePrefixAndName(req.Source.Prefix, item.RelativePath),
                            TotalBytes = Math.Max(0, item.DestinationSizeBytes)
                        });
                    }
                    else
                    {
                        var sameAcc = req.Source.AccountId == req.Destination.AccountId;
                        transferQueue.Enqueue(new TransferJobRequest
                        {
                            Direction = sameAcc ? TransferDirection.SameAccountCopy : TransferDirection.CrossAccountStreamCopy,
                            SourceAccountId = req.Destination.AccountId,
                            SourceAccountName = req.Destination.AccountAlias,
                            SourceBucket = req.Destination.BucketName,
                            SourceKey = S3PathHelper.CombinePrefixAndName(req.Destination.Prefix, item.RelativePath),
                            DestinationAccountId = req.Source.AccountId,
                            DestinationAccountName = req.Source.AccountAlias,
                            DestinationBucket = req.Source.BucketName,
                            DestinationKey = S3PathHelper.CombinePrefixAndName(req.Source.Prefix, item.RelativePath),
                            TotalBytes = Math.Max(0, item.DestinationSizeBytes)
                        });
                    }

                    executedCount++;
                    break;

                case SyncActionKind.DownloadToSource:
                    transferQueue.Enqueue(new TransferJobRequest
                    {
                        Direction = TransferDirection.Download,
                        SourceAccountId = req.Destination.AccountId,
                        SourceAccountName = req.Destination.AccountAlias,
                        SourceBucket = req.Destination.BucketName,
                        SourceKey = S3PathHelper.CombinePrefixAndName(req.Destination.Prefix, item.RelativePath),
                        DestinationAccountName = "Local",
                        DestinationLocalPath = CombineLocalPath(req.Source.LocalPath!, item.RelativePath),
                        TotalBytes = Math.Max(0, item.DestinationSizeBytes)
                    });
                    executedCount++;
                    break;

                case SyncActionKind.DeleteDestination:
                    if (req.Destination.Kind == SyncEndpointKind.LocalDirectory)
                    {
                        var localFile = CombineLocalPath(req.Destination.LocalPath!, item.RelativePath);
                        if (File.Exists(localFile))
                        {
                            File.Delete(localFile);
                            executedCount++;
                        }
                    }
                    else
                    {
                        destS3Deletes.Add(S3PathHelper.CombinePrefixAndName(req.Destination.Prefix, item.RelativePath));
                    }

                    break;

                case SyncActionKind.DeleteSource:
                    if (req.Source.Kind == SyncEndpointKind.LocalDirectory)
                    {
                        var localSourceFile = CombineLocalPath(req.Source.LocalPath!, item.RelativePath);
                        if (File.Exists(localSourceFile))
                        {
                            File.Delete(localSourceFile);
                            executedCount++;
                        }
                    }
                    else
                    {
                        sourceS3Deletes.Add(S3PathHelper.CombinePrefixAndName(req.Source.Prefix, item.RelativePath));
                    }

                    break;
            }
        }

        if (destS3Deletes.Count > 0 && req.Destination.AccountId is Guid destAccId && !string.IsNullOrEmpty(req.Destination.BucketName))
        {
            var destSession = pool.GetSession(destAccId)
                              ?? throw new InvalidOperationException($"Destination account '{req.Destination.AccountAlias}' is not connected.");
            executedCount += await destSession.DeleteObjectsAsync(req.Destination.BucketName, destS3Deletes, ct);
        }

        if (sourceS3Deletes.Count > 0 && req.Source.AccountId is Guid srcAccId && !string.IsNullOrEmpty(req.Source.BucketName))
        {
            var srcSession = pool.GetSession(srcAccId)
                             ?? throw new InvalidOperationException($"Source account '{req.Source.AccountAlias}' is not connected.");
            executedCount += await srcSession.DeleteObjectsAsync(req.Source.BucketName, sourceS3Deletes, ct);
        }

        logger.LogSuccess(
            req.Destination.AccountId ?? req.Source.AccountId,
            $"{req.Source.AccountAlias} -> {req.Destination.AccountAlias}",
            "SyncExecute",
            $"Dispatched {executedCount} sync operation(s) ({req.Source.DisplayPath} -> {req.Destination.DisplayPath}).");

        return executedCount;
    }

    private async Task<Dictionary<string, SyncEntry>> ScanEndpointAsync(
        SyncEndpoint endpoint,
        string includePatterns,
        string excludePatterns,
        StringComparer pathComparer,
        CancellationToken ct)
    {
        var map = new Dictionary<string, SyncEntry>(pathComparer);

        if (endpoint.Kind == SyncEndpointKind.LocalDirectory)
        {
            var root = endpoint.LocalPath ?? throw new InvalidOperationException("Local directory path is required.");
            if (!Directory.Exists(root))
            {
                return map;
            }

            foreach (var filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(root, filePath).Replace('\\', '/');
                if (!TransferFilterEngine.ShouldInclude(rel, includePatterns, excludePatterns))
                {
                    continue;
                }

                var info = new FileInfo(filePath);
                map[rel] = new SyncEntry(rel, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), null, filePath);
            }

            return map;
        }

        var accountId = endpoint.AccountId ?? throw new InvalidOperationException("S3 account is required.");
        var bucket = endpoint.BucketName ?? throw new InvalidOperationException("S3 bucket name is required.");
        var session = pool.GetSession(accountId)
                      ?? throw new InvalidOperationException($"Account '{endpoint.AccountAlias}' is not connected.");

        var objects = await session.ListAllObjectsRecursiveAsync(bucket, endpoint.Prefix, endpoint.IsRequesterPays, ct);
        foreach (var obj in objects)
        {
            var rel = obj.Name.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(rel) || !TransferFilterEngine.ShouldInclude(rel, includePatterns, excludePatterns))
            {
                continue;
            }

            map[rel] = new SyncEntry(rel, obj.SizeBytes, obj.LastModifiedUtc, obj.ETag.Trim('"'), null);
        }

        return map;
    }

    private static async Task<(bool AreIdentical, bool DestinationIsNewer, string Reason, string? SourceHash, string? DestHash)> CompareEntriesAsync(
        SyncEntry src,
        SyncEntry dst,
        SyncRequest request,
        CancellationToken ct)
    {
        if (request.CompareMode == SyncCompareMode.ExistenceOnly)
        {
            return (true, false, "Exists in destination", null, null);
        }

        var srcMod = src.LastModifiedUtc ?? DateTimeOffset.MinValue;
        var dstMod = dst.LastModifiedUtc ?? DateTimeOffset.MinValue;
        var destNewer = dstMod > srcMod + request.TimestampTolerance;

        if (request.CompareMode == SyncCompareMode.ETagOrMd5)
        {
            if (src.SizeBytes != dst.SizeBytes)
            {
                return (false, destNewer, $"Size differs ({S3PathHelper.FormatByteSize(src.SizeBytes)} vs {S3PathHelper.FormatByteSize(dst.SizeBytes)})", src.ETag, dst.ETag);
            }

            var srcHash = src.ETag;
            var dstHash = dst.ETag;

            if (string.IsNullOrEmpty(srcHash) && !string.IsNullOrEmpty(src.LocalFullPath))
            {
                srcHash = await ChecksumCalculator.ComputeFileHashHexAsync(src.LocalFullPath, ChecksumMode.Md5, ct);
            }

            if (string.IsNullOrEmpty(dstHash) && !string.IsNullOrEmpty(dst.LocalFullPath))
            {
                dstHash = await ChecksumCalculator.ComputeFileHashHexAsync(dst.LocalFullPath, ChecksumMode.Md5, ct);
            }

            if (!string.IsNullOrEmpty(srcHash) && !string.IsNullOrEmpty(dstHash) &&
                !srcHash.Contains('-') && !dstHash.Contains('-'))
            {
                var match = srcHash.Equals(dstHash, StringComparison.OrdinalIgnoreCase);
                return match
                    ? (true, false, "Identical (MD5/ETag match)", srcHash, dstHash)
                    : (false, destNewer, "Checksum mismatch (MD5/ETag)", srcHash, dstHash);
            }
        }

        // Size & Modified Time comparison (also fallback for opaque multipart ETags)
        if (src.SizeBytes != dst.SizeBytes)
        {
            return (false, destNewer, $"Size differs ({S3PathHelper.FormatByteSize(src.SizeBytes)} vs {S3PathHelper.FormatByteSize(dst.SizeBytes)})", null, null);
        }

        if (srcMod > dstMod + request.TimestampTolerance)
        {
            return (false, false, "Source is newer", null, null);
        }

        if (destNewer && request.Mode == SyncMode.TwoWayBidirectional)
        {
            return (false, true, "Destination is newer", null, null);
        }

        return (true, false, "Identical (size & timestamp)", null, null);
    }

    private static SyncActionKind ResolveForwardAction(SyncEndpoint src, SyncEndpoint dst) =>
        (src.Kind, dst.Kind) switch
        {
            (SyncEndpointKind.LocalDirectory, SyncEndpointKind.S3BucketPrefix) => SyncActionKind.Upload,
            (SyncEndpointKind.S3BucketPrefix, SyncEndpointKind.LocalDirectory) => SyncActionKind.Download,
            (SyncEndpointKind.S3BucketPrefix, SyncEndpointKind.S3BucketPrefix) when src.AccountId == dst.AccountId => SyncActionKind.SameAccountCopy,
            (SyncEndpointKind.S3BucketPrefix, SyncEndpointKind.S3BucketPrefix) => SyncActionKind.CrossAccountStreamCopy,
            _ => throw new InvalidOperationException("Unsupported sync direction.")
        };

    private static SyncActionKind ResolveReverseAction(SyncEndpoint src, SyncEndpoint dst) =>
        src.Kind == SyncEndpointKind.LocalDirectory
            ? SyncActionKind.DownloadToSource
            : SyncActionKind.UploadToSource;

    private static string CombineLocalPath(string rootDirectory, string relativeForwardSlashPath) =>
        FileSecurityGuard.ResolveSafeLocalSubPath(rootDirectory, relativeForwardSlashPath);

    private sealed record SyncEntry(
        string RelativePath,
        long SizeBytes,
        DateTimeOffset? LastModifiedUtc,
        string? ETag,
        string? LocalFullPath);
}
