using System.Text.Json;
using Microsoft.Data.Sqlite;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Infrastructure.Security;

namespace S3Pane.Infrastructure.Persistence;

public sealed class SqliteTransferAndSettingsRepository : ITransferRepository, ISettingsRepository
{
    private const string TransferSettingsKey = "transfer_settings_v1";
    private const string HeaderRulesKey = "header_rules_v1";
    private const string SecurityConfigKey = "security_config_v1";
    private const string ViewerSecuritySettingsKey = "viewer_security_settings_v1";

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteTransferAndSettingsRepository(string? databasePath = null)
    {
        var dbPath = databasePath ?? AppDataPathProvider.GetDefaultDatabasePath();
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return conn;
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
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

                CREATE TABLE IF NOT EXISTS transfer_jobs_v2 (
                    id TEXT PRIMARY KEY,
                    status INTEGER NOT NULL,
                    request_json TEXT NOT NULL,
                    total_bytes INTEGER NOT NULL,
                    bytes_transferred INTEGER NOT NULL,
                    upload_id TEXT,
                    completed_parts_json TEXT,
                    integrity_status TEXT,
                    error_message TEXT,
                    source_etag TEXT,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct);

            // Safe migration for existing databases created prior to source_etag tracking
            try
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE transfer_jobs_v2 ADD COLUMN source_etag TEXT;";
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

    public async Task SaveJobAsync(TransferJobSnapshot snapshot, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO transfer_jobs_v2 (
                id, status, request_json, total_bytes, bytes_transferred,
                upload_id, completed_parts_json, integrity_status, error_message,
                source_etag, created_at_utc, updated_at_utc
            )
            VALUES (
                $id, $status, $request_json, $total_bytes, $bytes_transferred,
                $upload_id, $completed_parts_json, $integrity_status, $error_message,
                $source_etag, $created_at_utc, $updated_at_utc
            )
            ON CONFLICT(id) DO UPDATE SET
                status = excluded.status,
                total_bytes = excluded.total_bytes,
                bytes_transferred = excluded.bytes_transferred,
                upload_id = excluded.upload_id,
                completed_parts_json = excluded.completed_parts_json,
                integrity_status = excluded.integrity_status,
                error_message = excluded.error_message,
                source_etag = excluded.source_etag,
                updated_at_utc = excluded.updated_at_utc;
            """;

        cmd.Parameters.AddWithValue("$id", snapshot.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$status", (int)snapshot.Status);
        cmd.Parameters.AddWithValue("$request_json", JsonSerializer.Serialize(snapshot.Request, S3PanePersistenceJsonContext.Default.TransferJobRequest));
        cmd.Parameters.AddWithValue("$total_bytes", snapshot.TotalBytes);
        cmd.Parameters.AddWithValue("$bytes_transferred", snapshot.BytesTransferred);
        cmd.Parameters.AddWithValue("$upload_id", (object?)snapshot.UploadId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$completed_parts_json",
            snapshot.CompletedParts.Count > 0
                ? JsonSerializer.Serialize(snapshot.CompletedParts, S3PanePersistenceJsonContext.Default.IReadOnlyListUploadedPartInfo)
                : DBNull.Value);
        cmd.Parameters.AddWithValue("$integrity_status", (object?)snapshot.IntegrityStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error_message", (object?)snapshot.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source_etag", (object?)snapshot.SourceETag ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created_at_utc", snapshot.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_at_utc", DateTimeOffset.UtcNow.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<TransferJobSnapshot>> GetActiveOrPausedJobsAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        var list = new List<TransferJobSnapshot>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, status, request_json, total_bytes, bytes_transferred,
                   upload_id, completed_parts_json, integrity_status, error_message, created_at_utc, source_etag
            FROM transfer_jobs_v2
            WHERE status IN (0, 1, 2, 4)
            ORDER BY created_at_utc DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var reqJson = reader.GetString(2);
            var req = JsonSerializer.Deserialize(reqJson, S3PanePersistenceJsonContext.Default.TransferJobRequest);
            if (req is null)
            {
                continue;
            }

            var rawStatus = (TransferStatus)reader.GetInt32(1);
            // Any job that was Running/Queued when the app closed comes back as Paused so user or auto-resume can continue safely
            var restoredStatus = rawStatus is TransferStatus.Running or TransferStatus.Queued
                ? TransferStatus.Paused
                : rawStatus;

            IReadOnlyList<UploadedPartInfo> parts = [];
            if (!reader.IsDBNull(6))
            {
                var partsJson = reader.GetString(6);
                parts = JsonSerializer.Deserialize(partsJson, S3PanePersistenceJsonContext.Default.ListUploadedPartInfo) ?? [];
            }

            list.Add(new TransferJobSnapshot
            {
                Id = Guid.Parse(reader.GetString(0)),
                Request = req,
                Status = restoredStatus,
                TotalBytes = reader.GetInt64(3),
                BytesTransferred = reader.GetInt64(4),
                UploadId = reader.IsDBNull(5) ? null : reader.GetString(5),
                CompletedParts = parts,
                IntegrityStatus = reader.IsDBNull(7) ? null : reader.GetString(7),
                ErrorMessage = reader.IsDBNull(8) ? null : reader.GetString(8),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(9)),
                SourceETag = reader.IsDBNull(10) ? null : reader.GetString(10)
            });
        }

        return list;
    }

    public async Task DeleteJobAsync(Guid jobId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM transfer_jobs_v2 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", jobId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteFinishedJobsAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM transfer_jobs_v2 WHERE status IN (3, 4, 5);";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<TransferSettings> LoadTransferSettingsAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", TransferSettingsKey);
        var raw = await cmd.ExecuteScalarAsync(ct) as string;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new TransferSettings();
        }

        try
        {
            return JsonSerializer.Deserialize(raw, S3PanePersistenceJsonContext.Default.TransferSettings) ?? new TransferSettings();
        }
        catch
        {
            return new TransferSettings();
        }
    }

    public async Task SaveTransferSettingsAsync(TransferSettings settings, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", TransferSettingsKey);
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(settings, S3PanePersistenceJsonContext.Default.TransferSettings));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<HeaderRulesConfig> LoadHeaderRulesAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", HeaderRulesKey);
        var raw = await cmd.ExecuteScalarAsync(ct) as string;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HeaderRulesConfig();
        }

        try
        {
            return JsonSerializer.Deserialize(raw, S3PanePersistenceJsonContext.Default.HeaderRulesConfig) ?? new HeaderRulesConfig();
        }
        catch
        {
            return new HeaderRulesConfig();
        }
    }

    public async Task SaveHeaderRulesAsync(HeaderRulesConfig config, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", HeaderRulesKey);
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(config, S3PanePersistenceJsonContext.Default.HeaderRulesConfig));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<SecurityAndEncryptionConfig> LoadSecurityConfigAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", SecurityConfigKey);
        var raw = await cmd.ExecuteScalarAsync(ct) as string;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new SecurityAndEncryptionConfig();
        }

        try
        {
            return JsonSerializer.Deserialize(raw, S3PanePersistenceJsonContext.Default.SecurityAndEncryptionConfig) ?? new SecurityAndEncryptionConfig();
        }
        catch
        {
            return new SecurityAndEncryptionConfig();
        }
    }

    public async Task SaveSecurityConfigAsync(SecurityAndEncryptionConfig config, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", SecurityConfigKey);
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(config, S3PanePersistenceJsonContext.Default.SecurityAndEncryptionConfig));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ViewerAndSecuritySettings> LoadViewerSecuritySettingsAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", ViewerSecuritySettingsKey);
        var raw = await cmd.ExecuteScalarAsync(ct) as string;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ViewerAndSecuritySettings();
        }

        try
        {
            return JsonSerializer.Deserialize(raw, S3PanePersistenceJsonContext.Default.ViewerAndSecuritySettings) ?? new ViewerAndSecuritySettings();
        }
        catch
        {
            return new ViewerAndSecuritySettings();
        }
    }

    public async Task SaveViewerSecuritySettingsAsync(ViewerAndSecuritySettings settings, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", ViewerSecuritySettingsKey);
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(settings, S3PanePersistenceJsonContext.Default.ViewerAndSecuritySettings));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
