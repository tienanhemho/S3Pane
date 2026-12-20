using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;

namespace S3Pane.TransferEngine;

public static class AccountExportService
{
    private const string FormatVersion = "S3PANE_ACCOUNTS_V1";
    private const int Pbkdf2Iterations = 310_000;

    public static string ExportEncrypted(
        IReadOnlyList<AccountProfile> accounts,
        ICredentialVault vault,
        string exportPassword)
    {
        if (string.IsNullOrWhiteSpace(exportPassword) || exportPassword.Length < 6)
        {
            throw new ArgumentException("Export password must be at least 6 characters.", nameof(exportPassword));
        }

        var entries = accounts
            .Where(acc => !acc.IsLocalFileSystem)
            .Select(acc => new ExportedAccountRecord(
            acc.DisplayName,
            acc.Alias,
            acc.ProviderType,
            acc.AuthMode,
            acc.AccentColorHex,
            acc.ServiceUrl,
            acc.Region,
            acc.ForcePathStyle,
            acc.UseHttps,
            acc.AccessKeyId,
            string.IsNullOrEmpty(acc.EncryptedSecretKey) ? string.Empty : vault.Unprotect(acc.EncryptedSecretKey),
            string.IsNullOrEmpty(acc.EncryptedSessionToken) ? string.Empty : vault.Unprotect(acc.EncryptedSessionToken),
            acc.AwsProfileName,
            acc.RoleArn,
            acc.ExternalId,
            acc.SessionName,
            acc.MfaSerialNumber,
            acc.MaxConcurrentTransfers,
            acc.AutoConnectOnStartup,
            acc.DefaultRequesterPays,
            acc.ExternalBuckets.Select(b => new ExportedExternalBucket(b.BucketName, b.Prefix, b.DisplayLabel, b.IsRequesterPays)).ToList(),
            acc.HiddenBuckets.ToList()
        )).ToList();

        var plaintextJson = JsonSerializer.SerializeToUtf8Bytes(entries, AccountBackupJsonContext.Default.ListExportedAccountRecord);
        var passwordBytes = Encoding.UTF8.GetBytes(exportPassword);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        byte[]? key = null;

        try
        {
            key = Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);

            var cipher = new byte[plaintextJson.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintextJson, cipher, tag, Encoding.ASCII.GetBytes(FormatVersion));

            var envelope = new EncryptedBackupEnvelope(
                FormatVersion,
                DateTimeOffset.UtcNow,
                Convert.ToBase64String(salt),
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(tag),
                Convert.ToBase64String(cipher));

            return JsonSerializer.Serialize(envelope, AccountBackupJsonContext.Default.EncryptedBackupEnvelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextJson);
            CryptographicOperations.ZeroMemory(passwordBytes);
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    public static IReadOnlyList<AccountProfile> ImportEncrypted(
        string encryptedJsonContent,
        ICredentialVault vault,
        string exportPassword)
    {
        var envelope = JsonSerializer.Deserialize(encryptedJsonContent, AccountBackupJsonContext.Default.EncryptedBackupEnvelope)
                       ?? throw new CryptographicException("Invalid S3Pane account backup file.");

        if (!string.Equals(envelope.Format, FormatVersion, StringComparison.Ordinal))
        {
            throw new CryptographicException($"Unsupported backup format '{envelope.Format}'.");
        }

        var salt = Convert.FromBase64String(envelope.SaltBase64);
        var nonce = Convert.FromBase64String(envelope.NonceBase64);
        var tag = Convert.FromBase64String(envelope.TagBase64);
        var cipher = Convert.FromBase64String(envelope.CiphertextBase64);
        var passwordBytes = Encoding.UTF8.GetBytes(exportPassword);
        byte[]? key = null;
        var plaintext = new byte[cipher.Length];

        try
        {
            key = Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);

            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plaintext, Encoding.ASCII.GetBytes(FormatVersion));

            var records = JsonSerializer.Deserialize(plaintext, AccountBackupJsonContext.Default.ListExportedAccountRecord) ?? [];
            var imported = new List<AccountProfile>(records.Count);

            foreach (var r in records)
            {
                var newId = Guid.NewGuid();
                imported.Add(new AccountProfile
                {
                    Id = newId,
                    DisplayName = r.DisplayName,
                    Alias = r.Alias,
                    ProviderType = r.ProviderType,
                    AuthMode = r.AuthMode,
                    AccentColorHex = r.AccentColorHex,
                    ServiceUrl = r.ServiceUrl,
                    Region = r.Region,
                    ForcePathStyle = r.ForcePathStyle,
                    UseHttps = r.UseHttps,
                    AccessKeyId = r.AccessKeyId,
                    EncryptedSecretKey = string.IsNullOrEmpty(r.SecretAccessKey) ? string.Empty : vault.Protect(r.SecretAccessKey),
                    EncryptedSessionToken = string.IsNullOrEmpty(r.SessionToken) ? string.Empty : vault.Protect(r.SessionToken),
                    AwsProfileName = r.AwsProfileName,
                    RoleArn = r.RoleArn,
                    ExternalId = r.ExternalId,
                    SessionName = r.SessionName,
                    MfaSerialNumber = r.MfaSerialNumber ?? string.Empty,
                    MaxConcurrentTransfers = r.MaxConcurrentTransfers,
                    AutoConnectOnStartup = r.AutoConnectOnStartup,
                    DefaultRequesterPays = r.DefaultRequesterPays,
                    ExternalBuckets = (r.ExternalBuckets ?? []).Select(b => new ExternalBucketEntry
                    {
                        Id = Guid.NewGuid(),
                        AccountId = newId,
                        BucketName = b.BucketName,
                        Prefix = b.Prefix,
                        DisplayLabel = b.DisplayLabel,
                        IsRequesterPays = b.IsRequesterPays
                    }).ToList(),
                    HiddenBuckets = (r.HiddenBuckets ?? [])
                        .Where(b => !string.IsNullOrWhiteSpace(b))
                        .Select(b => b.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                });
            }

            return imported;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(passwordBytes);
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }
}

internal sealed record EncryptedBackupEnvelope(
    string Format,
    DateTimeOffset ExportedAtUtc,
    string SaltBase64,
    string NonceBase64,
    string TagBase64,
    string CiphertextBase64);

internal sealed record ExportedExternalBucket(string BucketName, string Prefix, string DisplayLabel, bool IsRequesterPays);

internal sealed record ExportedAccountRecord(
    string DisplayName,
    string Alias,
    StorageProviderType ProviderType,
    AccountAuthMode AuthMode,
    string AccentColorHex,
    string ServiceUrl,
    string Region,
    bool ForcePathStyle,
    bool UseHttps,
    string AccessKeyId,
    string SecretAccessKey,
    string SessionToken,
    string AwsProfileName,
    string RoleArn,
    string ExternalId,
    string SessionName,
    string? MfaSerialNumber,
    int MaxConcurrentTransfers,
    bool AutoConnectOnStartup,
    bool DefaultRequesterPays,
    List<ExportedExternalBucket>? ExternalBuckets,
    List<string>? HiddenBuckets = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(EncryptedBackupEnvelope))]
[JsonSerializable(typeof(List<ExportedAccountRecord>))]
internal sealed partial class AccountBackupJsonContext : JsonSerializerContext;
