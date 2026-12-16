using Microsoft.Extensions.DependencyInjection;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.DependencyInjection;
using S3Pane.TransferEngine;

var services = new ServiceCollection();
services.AddS3PaneInfrastructure();
services.AddS3PaneTransferEngine();

await using var provider = services.BuildServiceProvider();
var repo = provider.GetRequiredService<IAccountRepository>();
var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
var throttler = provider.GetRequiredService<IBandwidthThrottler>();
var pool = provider.GetRequiredService<IMultiAccountConnectionPool>();
var syncEngine = provider.GetRequiredService<ISyncEngine>();
var transferQueue = provider.GetRequiredService<ITransferQueueService>();
var cloudFront = provider.GetRequiredService<ICloudFrontService>();

await repo.InitializeAsync();
var savedTransferSettings = await settingsRepo.LoadTransferSettingsAsync();
throttler.UpdateSettings(savedTransferSettings);
transferQueue.GlobalConcurrencyLimit = savedTransferSettings.GlobalConcurrencyLimit;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintUsage();
    return 0;
}

// Enforce Master Password vault lock in CLI before accessing any accounts or credentials
var secCfg = await settingsRepo.LoadSecurityConfigAsync();
if (secCfg.MasterPasswordEnabled && !string.IsNullOrEmpty(secCfg.MasterPasswordHashBase64))
{
    var suppliedPassword = Environment.GetEnvironmentVariable("S3PANE_MASTER_PASSWORD");
    if (string.IsNullOrEmpty(suppliedPassword) && !Console.IsInputRedirected)
    {
        Console.Error.Write("S3Pane Vault Master Password: ");
        suppliedPassword = ReadHiddenConsolePassword();
    }

    if (string.IsNullOrEmpty(suppliedPassword) ||
        !MasterPasswordManager.VerifyPassword(suppliedPassword, secCfg.MasterPasswordSaltBase64, secCfg.MasterPasswordHashBase64))
    {
        Console.Error.WriteLine("Error: S3Pane vault is locked by Master Password. Set S3PANE_MASTER_PASSWORD or enter valid password interactively.");
        return 2;
    }
}

try
{
    return args[0].ToLowerInvariant() switch
    {
        "accounts" => await HandleAccountsAsync(args.Skip(1).ToArray(), repo),
        "ls" => await HandleLsAsync(args.Skip(1).ToArray(), repo, pool),
        "mb" => await HandleMakeBucketAsync(args.Skip(1).ToArray(), repo, pool),
        "rb" => await HandleRemoveBucketAsync(args.Skip(1).ToArray(), repo, pool),
        "cp" => await HandleCopyOrMoveAsync(args.Skip(1).ToArray(), move: false, repo, pool, transferQueue),
        "mv" => await HandleCopyOrMoveAsync(args.Skip(1).ToArray(), move: true, repo, pool, transferQueue),
        "rm" => await HandleRemoveAsync(args.Skip(1).ToArray(), repo, pool),
        "presign" => await HandlePresignAsync(args.Skip(1).ToArray(), repo, pool),
        "sync" => await HandleSyncAsync(args.Skip(1).ToArray(), repo, pool, syncEngine, transferQueue, savedTransferSettings),
        "cf" => await HandleCloudFrontAsync(args.Skip(1).ToArray(), repo, cloudFront),
        _ => UnknownCommand(args[0])
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static int UnknownCommand(string cmd)
{
    Console.Error.WriteLine($"Unknown command '{cmd}'.");
    PrintUsage();
    return 1;
}

static string ReadHiddenConsolePassword()
{
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.Error.WriteLine();
            return sb.ToString();
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0) sb.Length--;
        }
        else if (!char.IsControl(key.KeyChar))
        {
            sb.Append(key.KeyChar);
        }
    }
}

static async Task<int> HandleAccountsAsync(string[] subArgs, IAccountRepository repo)
{
    if (subArgs.Length == 0 || subArgs[0].Equals("list", StringComparison.OrdinalIgnoreCase))
    {
        var accounts = await repo.GetAllAccountsAsync();
        if (accounts.Count == 0)
        {
            Console.WriteLine("No S3Pane accounts configured yet. Add accounts in the S3Pane desktop app.");
            return 0;
        }

        Console.WriteLine($"{"ALIAS",-20} {"PROVIDER",-18} {"REGION",-14} {"AUTH",-14} {"NAME"}");
        Console.WriteLine(new string('-', 90));
        foreach (var acc in accounts)
        {
            Console.WriteLine($"{acc.Alias,-20} {acc.ProviderType,-18} {acc.Region,-14} {acc.AuthMode,-14} {acc.DisplayName}");
        }

        return 0;
    }

    Console.Error.WriteLine($"Unknown accounts subcommand '{subArgs[0]}'.");
    return 1;
}

static async Task<int> HandleLsAsync(string[] subArgs, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    if (subArgs.Length == 0)
    {
        Console.Error.WriteLine("Usage: s3pane-cli ls s3://<account-alias>[/<bucket>[/<prefix>]]");
        return 1;
    }

    var parsed = S3CliUriParser.Parse(subArgs[0]);
    if (!parsed.IsS3 || string.IsNullOrEmpty(parsed.AccountAlias))
    {
        Console.Error.WriteLine("Target must start with s3://<account-alias>");
        return 1;
    }

    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);

    if (string.IsNullOrEmpty(parsed.BucketName))
    {
        var buckets = await session.ListBucketsAsync();
        foreach (var b in buckets)
        {
            var tag = b.IsExternal ? " [external]" : string.Empty;
            Console.WriteLine($"{b.Name}{tag}");
        }

        return 0;
    }

    string? continuationToken = null;
    do
    {
        var page = await session.ListObjectsAsync(parsed.BucketName, parsed.KeyOrPrefix, continuationToken);
        foreach (var item in page.Items)
        {
            if (item.IsPrefix)
            {
                Console.WriteLine($"{"PRE",12}  {item.Name}/");
            }
            else
            {
                Console.WriteLine($"{S3PathHelper.FormatByteSize(item.SizeBytes),12}  {item.Name}");
            }
        }

        continuationToken = page.IsTruncated ? page.NextContinuationToken : null;
    }
    while (!string.IsNullOrEmpty(continuationToken));

    return 0;
}

static async Task<int> HandleMakeBucketAsync(string[] subArgs, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    if (subArgs.Length == 0)
    {
        Console.Error.WriteLine("Usage: s3pane-cli mb s3://<account-alias>/<bucket> [--region <region>]");
        return 1;
    }

    var parsed = S3CliUriParser.Parse(subArgs[0]);
    if (!parsed.IsS3 || string.IsNullOrEmpty(parsed.BucketName))
    {
        Console.Error.WriteLine("Expected s3://<account-alias>/<bucket>");
        return 1;
    }

    var region = GetFlagValue(subArgs, "--region");
    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);
    await session.CreateBucketAsync(parsed.BucketName, region ?? session.Profile.Region);
    Console.WriteLine($"Created bucket s3://{parsed.AccountAlias}/{parsed.BucketName}");
    return 0;
}

static async Task<int> HandleRemoveBucketAsync(string[] subArgs, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    if (subArgs.Length == 0)
    {
        Console.Error.WriteLine("Usage: s3pane-cli rb s3://<account-alias>/<bucket>");
        return 1;
    }

    var parsed = S3CliUriParser.Parse(subArgs[0]);
    if (!parsed.IsS3 || string.IsNullOrEmpty(parsed.BucketName))
    {
        Console.Error.WriteLine("Expected s3://<account-alias>/<bucket>");
        return 1;
    }

    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);
    await session.DeleteBucketAsync(parsed.BucketName);
    Console.WriteLine($"Deleted bucket s3://{parsed.AccountAlias}/{parsed.BucketName}");
    return 0;
}

static async Task<int> HandleCopyOrMoveAsync(
    string[] subArgs,
    bool move,
    IAccountRepository repo,
    IMultiAccountConnectionPool pool,
    ITransferQueueService transferQueue)
{
    var verb = move ? "mv" : "cp";
    if (subArgs.Length < 2)
    {
        Console.Error.WriteLine($"Usage: s3pane-cli {verb} <source> <dest>");
        return 1;
    }

    var src = S3CliUriParser.Parse(subArgs[0]);
    var dst = S3CliUriParser.Parse(subArgs[1]);

    if (!src.IsS3 && !dst.IsS3)
    {
        Console.Error.WriteLine("At least one path must be an S3 URI (s3://<account-alias>/<bucket>/<key>).");
        return 1;
    }

    TransferJobRequest req;
    IS3AccountSession? s3SourceSessionForMove = null;
    if (!src.IsS3 && dst.IsS3)
    {
        if (string.IsNullOrEmpty(dst.BucketName))
        {
            Console.Error.WriteLine("Destination S3 URI must include a bucket: s3://<alias>/<bucket>[/<key>]");
            return 1;
        }

        if (!File.Exists(src.LocalPath))
        {
            Console.Error.WriteLine($"Local source file not found: {src.LocalPath}");
            return 1;
        }

        var dstSession = await ConnectByAliasAsync(dst.AccountAlias, repo, pool);
        var key = string.IsNullOrEmpty(dst.KeyOrPrefix) || dst.KeyOrPrefix.EndsWith('/')
            ? S3PathHelper.CombinePrefixAndName(dst.KeyOrPrefix, Path.GetFileName(src.LocalPath))
            : dst.KeyOrPrefix;

        var len = new FileInfo(src.LocalPath).Length;
        req = new TransferJobRequest
        {
            Direction = TransferDirection.Upload,
            SourceLocalPath = src.LocalPath,
            DestinationAccountId = dstSession.Profile.Id,
            DestinationAccountName = dstSession.Profile.Alias,
            DestinationBucket = dst.BucketName,
            DestinationKey = key,
            TotalBytes = len
        };
    }
    else if (src.IsS3 && !dst.IsS3)
    {
        if (string.IsNullOrEmpty(src.BucketName) || string.IsNullOrEmpty(src.KeyOrPrefix) || src.KeyOrPrefix.EndsWith('/'))
        {
            Console.Error.WriteLine("Source S3 URI must specify a bucket and object key: s3://<alias>/<bucket>/<key>");
            return 1;
        }

        var srcSession = await ConnectByAliasAsync(src.AccountAlias, repo, pool);
        s3SourceSessionForMove = srcSession;
        var localTarget = Directory.Exists(dst.LocalPath)
            ? FileSecurityGuard.ResolveSafeLocalSubPath(dst.LocalPath, Path.GetFileName(src.KeyOrPrefix.TrimEnd('/')))
            : dst.LocalPath;

        req = new TransferJobRequest
        {
            Direction = TransferDirection.Download,
            SourceAccountId = srcSession.Profile.Id,
            SourceAccountName = srcSession.Profile.Alias,
            SourceBucket = src.BucketName,
            SourceKey = src.KeyOrPrefix,
            DestinationLocalPath = localTarget,
            DeleteSourceOnSuccess = move
        };
    }
    else
    {
        if (string.IsNullOrEmpty(src.BucketName) || string.IsNullOrEmpty(src.KeyOrPrefix) || string.IsNullOrEmpty(dst.BucketName))
        {
            Console.Error.WriteLine("Both S3 URIs must include bucket names and source must include an object key.");
            return 1;
        }

        var srcSession = await ConnectByAliasAsync(src.AccountAlias, repo, pool);
        var dstSession = await ConnectByAliasAsync(dst.AccountAlias, repo, pool);
        var dstKey = string.IsNullOrEmpty(dst.KeyOrPrefix) || dst.KeyOrPrefix.EndsWith('/')
            ? S3PathHelper.CombinePrefixAndName(dst.KeyOrPrefix, Path.GetFileName(src.KeyOrPrefix))
            : dst.KeyOrPrefix;

        var sameAccount = srcSession.Profile.Id == dstSession.Profile.Id;
        req = new TransferJobRequest
        {
            Direction = (sameAccount, move) switch
            {
                (true, false) => TransferDirection.SameAccountCopy,
                (true, true) => TransferDirection.SameAccountMove,
                (false, false) => TransferDirection.CrossAccountStreamCopy,
                (false, true) => TransferDirection.CrossAccountStreamMove
            },
            SourceAccountId = srcSession.Profile.Id,
            SourceAccountName = srcSession.Profile.Alias,
            SourceBucket = src.BucketName,
            SourceKey = src.KeyOrPrefix,
            DestinationAccountId = dstSession.Profile.Id,
            DestinationAccountName = dstSession.Profile.Alias,
            DestinationBucket = dst.BucketName,
            DestinationKey = dstKey,
            DeleteSourceOnSuccess = move
        };
    }

    // Subscribe BEFORE Enqueue and check current status after Enqueue so fast completions/errors NEVER deadlock!
    var done = new TaskCompletionSource<TransferJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    var syncGate = new object();
    var targetJobId = Guid.Empty;
    void OnJobUpdated(object? _, TransferJobSnapshot snap)
    {
        lock (syncGate)
        {
            if (targetJobId != Guid.Empty && snap.Id == targetJobId &&
                snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                done.TrySetResult(snap);
            }
        }
    }

    transferQueue.JobUpdated += OnJobUpdated;
    TransferJobSnapshot final;
    try
    {
        lock (syncGate)
        {
            var job = transferQueue.Enqueue(req);
            targetJobId = job.Id;
            var current = transferQueue.GetAllJobs().FirstOrDefault(j => j.Id == targetJobId);
            if (current is { Status: TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled })
            {
                done.TrySetResult(current);
            }
        }

        final = await done.Task;
    }
    finally
    {
        transferQueue.JobUpdated -= OnJobUpdated;
    }

    if (final.Status != TransferStatus.Completed)
    {
        Console.Error.WriteLine($"Transfer {final.Status}: {final.ErrorMessage}");
        return 1;
    }

    if (move && !src.IsS3 && File.Exists(src.LocalPath))
    {
        File.Delete(src.LocalPath);
    }
    else if (move && src.IsS3 && !dst.IsS3 && s3SourceSessionForMove is not null)
    {
        await s3SourceSessionForMove.DeleteObjectsAsync(src.BucketName, [src.KeyOrPrefix]);
    }

    Console.WriteLine($"{final.Request.Direction}: {final.Request.SourceDisplay} -> {final.Request.DestinationDisplay} [{final.IntegrityStatus ?? "OK"}]");
    return 0;
}

static async Task<int> HandleRemoveAsync(string[] subArgs, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    if (subArgs.Length == 0)
    {
        Console.Error.WriteLine("Usage: s3pane-cli rm s3://<account-alias>/<bucket>/<key-or-prefix> [--recursive]");
        return 1;
    }

    var parsed = S3CliUriParser.Parse(subArgs[0]);
    if (!parsed.IsS3 || string.IsNullOrEmpty(parsed.BucketName) || string.IsNullOrEmpty(parsed.KeyOrPrefix))
    {
        Console.Error.WriteLine("Expected s3://<account-alias>/<bucket>/<key>");
        return 1;
    }

    var recursive = subArgs.Contains("--recursive", StringComparer.OrdinalIgnoreCase);
    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);

    if (recursive)
    {
        var objects = await session.ListAllObjectsRecursiveAsync(parsed.BucketName, parsed.KeyOrPrefix);
        var keys = objects.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        // Include explicit folder marker key if present so subsequent `rb` succeeds cleanly
        var normalizedMarker = S3PathHelper.NormalizePrefix(parsed.KeyOrPrefix);
        if (!string.IsNullOrEmpty(normalizedMarker))
        {
            keys.Add(normalizedMarker);
        }

        var deleted = await session.DeleteObjectsAsync(parsed.BucketName, keys.ToList());
        Console.WriteLine($"Deleted {deleted} object(s) under s3://{parsed.AccountAlias}/{parsed.BucketName}/{parsed.KeyOrPrefix}");
    }
    else
    {
        var deleted = await session.DeleteObjectsAsync(parsed.BucketName, [parsed.KeyOrPrefix]);
        Console.WriteLine($"Deleted {deleted} object(s): s3://{parsed.AccountAlias}/{parsed.BucketName}/{parsed.KeyOrPrefix}");
    }

    return 0;
}

static async Task<int> HandlePresignAsync(string[] subArgs, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    if (subArgs.Length == 0)
    {
        Console.Error.WriteLine("Usage: s3pane-cli presign s3://<account-alias>/<bucket>/<key> [--expires <minutes>] [--put] [--domain <cname>]");
        return 1;
    }

    var parsed = S3CliUriParser.Parse(subArgs[0]);
    if (!parsed.IsS3 || string.IsNullOrEmpty(parsed.BucketName) || string.IsNullOrEmpty(parsed.KeyOrPrefix))
    {
        Console.Error.WriteLine("Expected s3://<account-alias>/<bucket>/<key>");
        return 1;
    }

    var expiresMin = int.TryParse(GetFlagValue(subArgs, "--expires"), out var mins) ? mins : 60;
    var isPut = subArgs.Contains("--put", StringComparer.OrdinalIgnoreCase);
    var domain = GetFlagValue(subArgs, "--domain");

    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);
    var url = session.GeneratePresignedUrl(
        parsed.BucketName,
        parsed.KeyOrPrefix,
        isPut ? PresignedUrlMode.PresignedPut : PresignedUrlMode.PresignedGet,
        TimeSpan.FromMinutes(expiresMin),
        customDomain: domain);

    Console.WriteLine(url);
    return 0;
}

static async Task<int> HandleSyncAsync(
    string[] subArgs,
    IAccountRepository repo,
    IMultiAccountConnectionPool pool,
    ISyncEngine syncEngine,
    ITransferQueueService transferQueue,
    TransferSettings savedSettings)
{
    if (subArgs.Length < 2)
    {
        Console.Error.WriteLine("Usage: s3pane-cli sync <source> <dest> [--mirror] [--two-way] [--checksum] [--dry-run] [--include <pat>] [--exclude <pat>]");
        return 1;
    }

    var sourceSpec = subArgs[0];
    var destSpec = subArgs[1];
    var mirror = subArgs.Contains("--mirror", StringComparer.OrdinalIgnoreCase);
    var twoWay = subArgs.Contains("--two-way", StringComparer.OrdinalIgnoreCase);
    var checksum = subArgs.Contains("--checksum", StringComparer.OrdinalIgnoreCase);
    var dryRun = subArgs.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
    var include = GetFlagValue(subArgs, "--include") ?? savedSettings.IncludePatterns ?? string.Empty;
    var exclude = GetFlagValue(subArgs, "--exclude") ?? (string.IsNullOrWhiteSpace(savedSettings.ExcludePatterns) ? "*.tmp;*.s3panepart" : savedSettings.ExcludePatterns);

    var sourceEp = await ResolveEndpointAsync(sourceSpec, repo, pool);
    var destEp = await ResolveEndpointAsync(destSpec, repo, pool);

    var request = new SyncRequest
    {
        Source = sourceEp,
        Destination = destEp,
        Mode = twoWay ? SyncMode.TwoWayBidirectional : mirror ? SyncMode.OneWayMirror : SyncMode.OneWayCopy,
        CompareMode = checksum ? SyncCompareMode.ETagOrMd5 : SyncCompareMode.SizeAndModifiedTime,
        IncludePatterns = include,
        ExcludePatterns = exclude
    };

    var progress = new Progress<string>(msg => Console.WriteLine(msg));
    var plan = await syncEngine.AnalyzeAsync(request, progress);

    var actionable = plan.Actions.Where(a => a.Action != SyncActionKind.SkipIdentical).ToList();
    Console.WriteLine($"Plan: {plan.TransferCount} transfer(s) ({S3PathHelper.FormatByteSize(plan.TotalTransferBytes)}), {plan.DeleteCount} delete(s), {plan.SkippedCount} identical.");

    foreach (var item in actionable)
    {
        Console.WriteLine($"  [{item.Action,-22}] {item.RelativePath} ({item.Reason})");
    }

    if (dryRun || actionable.Count == 0)
    {
        return 0;
    }

    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var expectedTransfers = plan.TransferCount;
    var finishedTransfers = 0;
    var failedTransfers = 0;
    var countedJobIds = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();

    void OnSyncJobUpdated(object? _, TransferJobSnapshot snap)
    {
        if (snap.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled &&
            countedJobIds.TryAdd(snap.Id, 1))
        {
            if (snap.Status == TransferStatus.Completed)
            {
                Console.WriteLine($"  -> Completed: {snap.Request.SourceDisplay} -> {snap.Request.DestinationDisplay} ({snap.IntegrityStatus ?? "OK"})");
            }
            else
            {
                Interlocked.Increment(ref failedTransfers);
                Console.Error.WriteLine($"  -> {snap.Status}: {snap.Request.SourceDisplay} -> {snap.Request.DestinationDisplay} ({snap.ErrorMessage})");
            }

            if (Interlocked.Increment(ref finishedTransfers) >= expectedTransfers)
            {
                pending.TrySetResult();
            }
        }
    }

    if (expectedTransfers > 0)
    {
        transferQueue.JobUpdated += OnSyncJobUpdated;
    }
    else
    {
        pending.TrySetResult();
    }

    try
    {
        await syncEngine.ExecutePlanAsync(plan, actionable);
        await pending.Task;
    }
    finally
    {
        if (expectedTransfers > 0)
        {
            transferQueue.JobUpdated -= OnSyncJobUpdated;
        }
    }

    if (failedTransfers > 0)
    {
        Console.Error.WriteLine($"Sync finished with {failedTransfers} failed transfer(s).");
        return 1;
    }

    Console.WriteLine("Sync finished.");
    return 0;
}

static async Task<int> HandleCloudFrontAsync(string[] subArgs, IAccountRepository repo, ICloudFrontService cloudFront)
{
    if (subArgs.Length < 4 || !subArgs[0].Equals("invalidate", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Usage: s3pane-cli cf invalidate <account-alias> <distribution-id> <path1> [path2 ...]");
        return 1;
    }

    var alias = subArgs[1];
    var distId = subArgs[2];
    var paths = subArgs.Skip(3).ToArray();

    var account = await repo.GetAccountByAliasAsync(alias)
                  ?? throw new InvalidOperationException($"Account alias '{alias}' not found.");

    var created = await cloudFront.CreateInvalidationAsync(account, distId, paths);
    Console.WriteLine($"Invalidation created: {created.Id} (Status: {created.Status}, Paths: {string.Join(", ", created.Paths)})");
    return 0;
}

static async Task<IS3AccountSession> ConnectByAliasAsync(string alias, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    var account = await repo.GetAccountByAliasAsync(alias)
                  ?? throw new InvalidOperationException($"Account alias '{alias}' not found.");

    return pool.GetSession(account.Id) ?? await pool.ConnectAsync(account);
}

static async Task<SyncEndpoint> ResolveEndpointAsync(string spec, IAccountRepository repo, IMultiAccountConnectionPool pool)
{
    var parsed = S3CliUriParser.Parse(spec);
    if (!parsed.IsS3)
    {
        return new SyncEndpoint
        {
            Kind = SyncEndpointKind.LocalDirectory,
            LocalPath = parsed.LocalPath,
            AccountAlias = "Local"
        };
    }

    if (string.IsNullOrEmpty(parsed.BucketName))
    {
        throw new InvalidOperationException($"Invalid S3 endpoint '{spec}'. Expected s3://<account-alias>/<bucket>[/<prefix>]");
    }

    var session = await ConnectByAliasAsync(parsed.AccountAlias, repo, pool);
    return new SyncEndpoint
    {
        Kind = SyncEndpointKind.S3BucketPrefix,
        AccountId = session.Profile.Id,
        AccountAlias = session.Profile.Alias,
        BucketName = parsed.BucketName,
        Prefix = S3PathHelper.NormalizePrefix(parsed.KeyOrPrefix),
        IsRequesterPays = session.Profile.DefaultRequesterPays
    };
}

static string? GetFlagValue(string[] allArgs, string flag)
{
    for (var i = 0; i < allArgs.Length - 1; i++)
    {
        if (allArgs[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
        {
            var next = allArgs[i + 1];
            return next.StartsWith("--", StringComparison.Ordinal) ? null : next;
        }
    }

    return null;
}

static void PrintUsage()
{
    Console.WriteLine("""
        s3pane-cli v1.0.0 — S3Pane Full Multi-Account Automation CLI

        Usage:
          s3pane-cli accounts list
          s3pane-cli ls      s3://<alias>[/<bucket>[/<prefix>]]
          s3pane-cli mb      s3://<alias>/<bucket> [--region <region>]
          s3pane-cli rb      s3://<alias>/<bucket>
          s3pane-cli cp      <source> <dest>
          s3pane-cli mv      <source> <dest>
          s3pane-cli rm      s3://<alias>/<bucket>/<key> [--recursive]
          s3pane-cli presign s3://<alias>/<bucket>/<key> [--expires <min>] [--put] [--domain <cname>]
          s3pane-cli sync    <source> <dest> [--mirror] [--two-way] [--checksum] [--dry-run] [--include <pat>] [--exclude <pat>]
          s3pane-cli cf invalidate <alias> <distribution-id> <path1> [path2 ...]

        Examples:
          s3pane-cli cp   s3://aws-prod/archive/big.tar s3://cf-r2/backups/big.tar   (Zero-Disk Cross-Account RAM Stream)
          s3pane-cli sync C:\Backups s3://aws-prod/backups/daily/ --mirror --checksum
          s3pane-cli cf invalidate aws-prod E1234567890ABC /* /index.html
        """);
}
