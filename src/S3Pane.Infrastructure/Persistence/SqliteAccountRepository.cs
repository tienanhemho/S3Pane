using Microsoft.Data.Sqlite;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;
using S3Pane.Infrastructure.Security;

namespace S3Pane.Infrastructure.Persistence;

public sealed class SqliteAccountRepository : IAccountRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteAccountRepository(string? databasePath = null)
    {
        var dbPath = databasePath ?? AppDataPathProvider.GetDefaultDatabasePath();
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS accounts (
                    id TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    alias TEXT NOT NULL UNIQUE,
                    provider_type INTEGER NOT NULL,
                    auth_mode INTEGER NOT NULL,
                    accent_color_hex TEXT NOT NULL,
                    service_url TEXT NOT NULL,
                    region TEXT NOT NULL,
                    force_path_style INTEGER NOT NULL,
                    use_https INTEGER NOT NULL,
                    access_key_id TEXT NOT NULL,
                    encrypted_secret_key TEXT NOT NULL,
                    encrypted_session_token TEXT NOT NULL,
                    aws_profile_name TEXT NOT NULL,
                    role_arn TEXT NOT NULL,
                    external_id TEXT NOT NULL,
                    session_name TEXT NOT NULL,
                    mfa_serial_number TEXT NOT NULL DEFAULT '',
                    max_concurrent_transfers INTEGER NOT NULL,
                    auto_connect_on_startup INTEGER NOT NULL,
                    default_requester_pays INTEGER NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS external_buckets (
                    id TEXT PRIMARY KEY,
                    account_id TEXT NOT NULL,
                    bucket_name TEXT NOT NULL,
                    prefix TEXT NOT NULL,
                    display_label TEXT NOT NULL,
                    is_requester_pays INTEGER NOT NULL,
                    FOREIGN KEY (account_id) REFERENCES accounts(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS hidden_buckets (
                    account_id TEXT NOT NULL,
                    bucket_name TEXT NOT NULL,
                    PRIMARY KEY (account_id, bucket_name),
                    FOREIGN KEY (account_id) REFERENCES accounts(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS bookmarks (
                    id TEXT PRIMARY KEY,
                    account_id TEXT NOT NULL,
                    bucket_name TEXT NOT NULL,
                    prefix TEXT NOT NULL,
                    label TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    FOREIGN KEY (account_id) REFERENCES accounts(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS local_bookmarks (
                    id TEXT PRIMARY KEY,
                    account_id TEXT NOT NULL,
                    bucket_name TEXT NOT NULL,
                    prefix TEXT NOT NULL,
                    label TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS transfer_jobs (
                    id TEXT PRIMARY KEY,
                    direction INTEGER NOT NULL,
                    status INTEGER NOT NULL,
                    source_account_id TEXT,
                    source_bucket TEXT,
                    source_key TEXT,
                    source_local_path TEXT,
                    destination_account_id TEXT,
                    destination_bucket TEXT,
                    destination_key TEXT,
                    destination_local_path TEXT,
                    total_bytes INTEGER NOT NULL,
                    bytes_transferred INTEGER NOT NULL,
                    upload_id TEXT,
                    completed_parts_json TEXT,
                    error_message TEXT,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct);

            // Safe schema migration for existing Phase 1-3 databases
            try
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE accounts ADD COLUMN mfa_serial_number TEXT NOT NULL DEFAULT '';";
                await alter.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException)
            {
                // Column already exists
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<IReadOnlyList<AccountProfile>> GetAllAccountsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        var externalsByAccount = await LoadAllExternalBucketsAsync(conn, ct);
        var hiddenByAccount = await LoadAllHiddenBucketsAsync(conn, ct);
        var accounts = new List<AccountProfile>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM accounts ORDER BY display_name COLLATE NOCASE ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var profile = ReadAccount(reader, externalsByAccount, hiddenByAccount);
            accounts.Add(profile);
        }

        return accounts;
    }

    public async Task<AccountProfile?> GetAccountByIdAsync(Guid id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM accounts WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var externals = await LoadExternalBucketsForAccountAsync(conn, id, ct);
        var hidden = await LoadHiddenBucketsForAccountAsync(conn, id, ct);
        return ReadAccount(
            reader,
            new Dictionary<Guid, List<ExternalBucketEntry>> { [id] = externals },
            new Dictionary<Guid, List<string>> { [id] = hidden });
    }

    public async Task<AccountProfile?> GetAccountByAliasAsync(string alias, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM accounts WHERE lower(alias) = lower($alias) LIMIT 1;";
        cmd.Parameters.AddWithValue("$alias", alias.Trim());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var id = Guid.Parse(reader.GetString(reader.GetOrdinal("id")));
        var externals = await LoadExternalBucketsForAccountAsync(conn, id, ct);
        var hidden = await LoadHiddenBucketsForAccountAsync(conn, id, ct);
        return ReadAccount(
            reader,
            new Dictionary<Guid, List<ExternalBucketEntry>> { [id] = externals },
            new Dictionary<Guid, List<string>> { [id] = hidden });
    }

    public async Task<string> EnsureUniqueAliasAsync(
        string preferredAlias,
        Guid? excludeAccountId = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var baseAlias = string.IsNullOrWhiteSpace(preferredAlias) ? "account" : preferredAlias.Trim();

        await using var conn = await OpenConnectionAsync(ct);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var cmd = conn.CreateCommand();
        if (excludeAccountId.HasValue)
        {
            cmd.CommandText = "SELECT alias FROM accounts WHERE id != $exclude_id;";
            cmd.Parameters.AddWithValue("$exclude_id", excludeAccountId.Value.ToString("D"));
        }
        else
        {
            cmd.CommandText = "SELECT alias FROM accounts;";
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            existing.Add(reader.GetString(0));
        }

        if (!existing.Contains(baseAlias))
        {
            return baseAlias;
        }

        var suffix = 2;
        while (true)
        {
            var candidate = $"{baseAlias}-{suffix}";
            if (!existing.Contains(candidate))
            {
                return candidate;
            }

            suffix++;
        }
    }

    public async Task SaveAccountAsync(AccountProfile profile, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        var now = DateTimeOffset.UtcNow;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO accounts (
                id, display_name, alias, provider_type, auth_mode, accent_color_hex,
                service_url, region, force_path_style, use_https,
                access_key_id, encrypted_secret_key, encrypted_session_token,
                aws_profile_name, role_arn, external_id, session_name, mfa_serial_number,
                max_concurrent_transfers, auto_connect_on_startup, default_requester_pays,
                created_at_utc, updated_at_utc
            )
            VALUES (
                $id, $display_name, $alias, $provider_type, $auth_mode, $accent_color_hex,
                $service_url, $region, $force_path_style, $use_https,
                $access_key_id, $encrypted_secret_key, $encrypted_session_token,
                $aws_profile_name, $role_arn, $external_id, $session_name, $mfa_serial_number,
                $max_concurrent_transfers, $auto_connect_on_startup, $default_requester_pays,
                $created_at_utc, $updated_at_utc
            )
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                alias = excluded.alias,
                provider_type = excluded.provider_type,
                auth_mode = excluded.auth_mode,
                accent_color_hex = excluded.accent_color_hex,
                service_url = excluded.service_url,
                region = excluded.region,
                force_path_style = excluded.force_path_style,
                use_https = excluded.use_https,
                access_key_id = excluded.access_key_id,
                encrypted_secret_key = excluded.encrypted_secret_key,
                encrypted_session_token = excluded.encrypted_session_token,
                aws_profile_name = excluded.aws_profile_name,
                role_arn = excluded.role_arn,
                external_id = excluded.external_id,
                session_name = excluded.session_name,
                mfa_serial_number = excluded.mfa_serial_number,
                max_concurrent_transfers = excluded.max_concurrent_transfers,
                auto_connect_on_startup = excluded.auto_connect_on_startup,
                default_requester_pays = excluded.default_requester_pays,
                updated_at_utc = excluded.updated_at_utc;
            """;

        cmd.Parameters.AddWithValue("$id", profile.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$display_name", profile.DisplayName);
        cmd.Parameters.AddWithValue("$alias", profile.Alias);
        cmd.Parameters.AddWithValue("$provider_type", (int)profile.ProviderType);
        cmd.Parameters.AddWithValue("$auth_mode", (int)profile.AuthMode);
        cmd.Parameters.AddWithValue("$accent_color_hex", profile.AccentColorHex);
        cmd.Parameters.AddWithValue("$service_url", profile.ServiceUrl);
        cmd.Parameters.AddWithValue("$region", profile.Region);
        cmd.Parameters.AddWithValue("$force_path_style", profile.ForcePathStyle ? 1 : 0);
        cmd.Parameters.AddWithValue("$use_https", profile.UseHttps ? 1 : 0);
        cmd.Parameters.AddWithValue("$access_key_id", profile.AccessKeyId);
        cmd.Parameters.AddWithValue("$encrypted_secret_key", profile.EncryptedSecretKey);
        cmd.Parameters.AddWithValue("$encrypted_session_token", profile.EncryptedSessionToken);
        cmd.Parameters.AddWithValue("$aws_profile_name", profile.AwsProfileName);
        cmd.Parameters.AddWithValue("$role_arn", profile.RoleArn);
        cmd.Parameters.AddWithValue("$external_id", profile.ExternalId);
        cmd.Parameters.AddWithValue("$session_name", profile.SessionName);
        cmd.Parameters.AddWithValue("$mfa_serial_number", profile.MfaSerialNumber);
        cmd.Parameters.AddWithValue("$max_concurrent_transfers", Math.Clamp(profile.MaxConcurrentTransfers, 1, 64));
        cmd.Parameters.AddWithValue("$auto_connect_on_startup", profile.AutoConnectOnStartup ? 1 : 0);
        cmd.Parameters.AddWithValue("$default_requester_pays", profile.DefaultRequesterPays ? 1 : 0);
        cmd.Parameters.AddWithValue("$created_at_utc", profile.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_at_utc", now.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);

        if (profile.HiddenBuckets.Count > 0)
        {
            foreach (var hiddenBucket in profile.HiddenBuckets)
            {
                var trimmed = hiddenBucket?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                await using var hideCmd = conn.CreateCommand();
                hideCmd.Transaction = tx;
                hideCmd.CommandText = "INSERT OR IGNORE INTO hidden_buckets (account_id, bucket_name) VALUES ($account_id, $bucket_name);";
                hideCmd.Parameters.AddWithValue("$account_id", profile.Id.ToString("D"));
                hideCmd.Parameters.AddWithValue("$bucket_name", trimmed);
                await hideCmd.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
    }

    public async Task DeleteAccountAsync(Guid id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM accounts WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddExternalBucketAsync(ExternalBucketEntry entry, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO external_buckets (id, account_id, bucket_name, prefix, display_label, is_requester_pays)
            VALUES ($id, $account_id, $bucket_name, $prefix, $display_label, $is_requester_pays);
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$account_id", entry.AccountId.ToString("D"));
        cmd.Parameters.AddWithValue("$bucket_name", entry.BucketName);
        cmd.Parameters.AddWithValue("$prefix", entry.Prefix);
        cmd.Parameters.AddWithValue("$display_label", entry.DisplayLabel);
        cmd.Parameters.AddWithValue("$is_requester_pays", entry.IsRequesterPays ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteExternalBucketAsync(Guid externalBucketId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM external_buckets WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", externalBucketId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task HideBucketAsync(Guid accountId, string bucketName, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO hidden_buckets (account_id, bucket_name) VALUES ($account_id, $bucket_name);";
        cmd.Parameters.AddWithValue("$account_id", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("$bucket_name", bucketName.Trim());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UnhideBucketAsync(Guid accountId, string bucketName, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM hidden_buckets WHERE account_id = $account_id AND lower(bucket_name) = lower($bucket_name);";
        cmd.Parameters.AddWithValue("$account_id", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("$bucket_name", bucketName.Trim());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<BookmarkItem>> GetBookmarksAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        var list = new List<BookmarkItem>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_id, bucket_name, prefix, label, created_at_utc FROM bookmarks
            UNION ALL
            SELECT id, account_id, bucket_name, prefix, label, created_at_utc FROM local_bookmarks
            ORDER BY label COLLATE NOCASE ASC;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new BookmarkItem(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5))));
        }

        return list;
    }

    public async Task SaveBookmarkAsync(BookmarkItem bookmark, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        var table = bookmark.AccountId == LocalFileSystemPathHelper.LocalAccountId ? "local_bookmarks" : "bookmarks";
        cmd.CommandText = $"""
            INSERT OR REPLACE INTO {table} (id, account_id, bucket_name, prefix, label, created_at_utc)
            VALUES ($id, $account_id, $bucket_name, $prefix, $label, $created_at_utc);
            """;
        cmd.Parameters.AddWithValue("$id", bookmark.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$account_id", bookmark.AccountId.ToString("D"));
        cmd.Parameters.AddWithValue("$bucket_name", bookmark.BucketName);
        cmd.Parameters.AddWithValue("$prefix", bookmark.Prefix);
        cmd.Parameters.AddWithValue("$label", bookmark.Label);
        cmd.Parameters.AddWithValue("$created_at_utc", bookmark.CreatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM bookmarks WHERE id = $id; DELETE FROM local_bookmarks WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", bookmarkId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return conn;
    }

    private static async Task<Dictionary<Guid, List<ExternalBucketEntry>>> LoadAllExternalBucketsAsync(
        SqliteConnection conn,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<ExternalBucketEntry>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, account_id, bucket_name, prefix, display_label, is_requester_pays FROM external_buckets ORDER BY bucket_name COLLATE NOCASE ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var entry = new ExternalBucketEntry
            {
                Id = Guid.Parse(reader.GetString(0)),
                AccountId = Guid.Parse(reader.GetString(1)),
                BucketName = reader.GetString(2),
                Prefix = reader.GetString(3),
                DisplayLabel = reader.GetString(4),
                IsRequesterPays = reader.GetInt32(5) == 1
            };

            if (!result.TryGetValue(entry.AccountId, out var list))
            {
                list = [];
                result[entry.AccountId] = list;
            }

            list.Add(entry);
        }

        return result;
    }

    private static async Task<List<ExternalBucketEntry>> LoadExternalBucketsForAccountAsync(
        SqliteConnection conn,
        Guid accountId,
        CancellationToken ct)
    {
        var list = new List<ExternalBucketEntry>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, account_id, bucket_name, prefix, display_label, is_requester_pays FROM external_buckets WHERE account_id = $account_id ORDER BY bucket_name COLLATE NOCASE ASC;";
        cmd.Parameters.AddWithValue("$account_id", accountId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ExternalBucketEntry
            {
                Id = Guid.Parse(reader.GetString(0)),
                AccountId = Guid.Parse(reader.GetString(1)),
                BucketName = reader.GetString(2),
                Prefix = reader.GetString(3),
                DisplayLabel = reader.GetString(4),
                IsRequesterPays = reader.GetInt32(5) == 1
            });
        }

        return list;
    }

    private static async Task<Dictionary<Guid, List<string>>> LoadAllHiddenBucketsAsync(
        SqliteConnection conn,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<string>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id, bucket_name FROM hidden_buckets ORDER BY bucket_name COLLATE NOCASE ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var accountId = Guid.Parse(reader.GetString(0));
            var bucketName = reader.GetString(1);
            if (!result.TryGetValue(accountId, out var list))
            {
                list = [];
                result[accountId] = list;
            }

            list.Add(bucketName);
        }

        return result;
    }

    private static async Task<List<string>> LoadHiddenBucketsForAccountAsync(
        SqliteConnection conn,
        Guid accountId,
        CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT bucket_name FROM hidden_buckets WHERE account_id = $account_id ORDER BY bucket_name COLLATE NOCASE ASC;";
        cmd.Parameters.AddWithValue("$account_id", accountId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    private static AccountProfile ReadAccount(
        SqliteDataReader reader,
        Dictionary<Guid, List<ExternalBucketEntry>> externalsByAccount,
        Dictionary<Guid, List<string>> hiddenByAccount)
    {
        var id = Guid.Parse(reader.GetString(reader.GetOrdinal("id")));
        externalsByAccount.TryGetValue(id, out var externals);
        hiddenByAccount.TryGetValue(id, out var hidden);

        return new AccountProfile
        {
            Id = id,
            DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
            Alias = reader.GetString(reader.GetOrdinal("alias")),
            ProviderType = (StorageProviderType)reader.GetInt32(reader.GetOrdinal("provider_type")),
            AuthMode = (AccountAuthMode)reader.GetInt32(reader.GetOrdinal("auth_mode")),
            AccentColorHex = reader.GetString(reader.GetOrdinal("accent_color_hex")),
            ServiceUrl = reader.GetString(reader.GetOrdinal("service_url")),
            Region = reader.GetString(reader.GetOrdinal("region")),
            ForcePathStyle = reader.GetInt32(reader.GetOrdinal("force_path_style")) == 1,
            UseHttps = reader.GetInt32(reader.GetOrdinal("use_https")) == 1,
            AccessKeyId = reader.GetString(reader.GetOrdinal("access_key_id")),
            EncryptedSecretKey = reader.GetString(reader.GetOrdinal("encrypted_secret_key")),
            EncryptedSessionToken = reader.GetString(reader.GetOrdinal("encrypted_session_token")),
            AwsProfileName = reader.GetString(reader.GetOrdinal("aws_profile_name")),
            RoleArn = reader.GetString(reader.GetOrdinal("role_arn")),
            ExternalId = reader.GetString(reader.GetOrdinal("external_id")),
            SessionName = reader.GetString(reader.GetOrdinal("session_name")),
            MfaSerialNumber = SafeGetString(reader, "mfa_serial_number"),
            MaxConcurrentTransfers = reader.GetInt32(reader.GetOrdinal("max_concurrent_transfers")),
            AutoConnectOnStartup = reader.GetInt32(reader.GetOrdinal("auto_connect_on_startup")) == 1,
            DefaultRequesterPays = reader.GetInt32(reader.GetOrdinal("default_requester_pays")) == 1,
            CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at_utc"))),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("updated_at_utc"))),
            ExternalBuckets = externals ?? [],
            HiddenBuckets = hidden ?? []
        };
    }

    private static string SafeGetString(SqliteDataReader reader, string columnName)
    {
        try
        {
            var ordinal = reader.GetOrdinal(columnName);
            return reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
        }
        catch (IndexOutOfRangeException)
        {
            return string.Empty;
        }
    }
}
