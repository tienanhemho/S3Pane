using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using S3Desk.Core.Models;
using S3Desk.Core.Utilities;
using S3Desk.Infrastructure.Persistence;
using S3Desk.Infrastructure.Security;
using S3Desk.TransferEngine;
using Xunit;

namespace S3Desk.Tests;

public sealed class Phase4SecurityAndLockTests
{
    [Theory]
    [InlineData(ClientSideCompressionMode.None)]
    [InlineData(ClientSideCompressionMode.GZip)]
    [InlineData(ClientSideCompressionMode.Brotli)]
    public async Task ClientSideCryptoEngine_EncryptsCompressesAndDecryptsRoundTrip_AndDetectsTampering(ClientSideCompressionMode compMode)
    {
        // 300 KB repetitive + random payload spanning multiple 64 KB GCM chunks
        var original = new byte[300_000];
        var repeated = Encoding.UTF8.GetBytes("S3Desk-AES256-GCM-Authenticated-Stream-Test-Payload-2026!");
        for (var i = 0; i < 200_000; i++)
        {
            original[i] = repeated[i % repeated.Length];
        }

        RandomNumberGenerator.Fill(original.AsSpan(200_000));

        var keyB64 = ClientSideCryptoEngine.GenerateRandomAes256KeyBase64();
        var key = ClientSideCryptoEngine.ParseAes256Key(keyB64);

        using var input = new MemoryStream(original, writable: false);
        using var encrypted = new MemoryStream();
        var meta = await ClientSideCryptoEngine.TransformForUploadAsync(
            input,
            encrypted,
            encrypt: true,
            key,
            compMode,
            ClientCompressionStrength.Optimal);

        Assert.Equal(ClientSideCryptoEngine.MetaCseVersion, meta[ClientSideCryptoEngine.MetaCseKey]);
        if (compMode != ClientSideCompressionMode.None)
        {
            // Verify compression actually shrunk the 200 KB repetitive portion
            Assert.True(encrypted.Length < original.Length);
        }

        // Valid decryption round-trip
        encrypted.Position = 0;
        using var decrypted = new MemoryStream();
        await ClientSideCryptoEngine.RestoreAfterDownloadAsync(encrypted, decrypted, meta, key);
        Assert.Equal(original, decrypted.ToArray());

        // Tamper detection: flip 1 bit in the middle of ciphertext -> must throw CryptographicException!
        var tampered = encrypted.ToArray();
        tampered[tampered.Length / 2] ^= 0x01;
        using var tamperedStream = new MemoryStream(tampered, writable: false);
        using var outFail = new MemoryStream();
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            ClientSideCryptoEngine.RestoreAfterDownloadAsync(tamperedStream, outFail, meta, key));
    }

    [Fact]
    public void MasterPasswordManager_HashesVerifiesAndRejectsWrongPassword()
    {
        var (salt, hash) = MasterPasswordManager.HashPassword("S3Desk#UltraStrong2026");

        Assert.True(MasterPasswordManager.VerifyPassword("S3Desk#UltraStrong2026", salt, hash));
        Assert.False(MasterPasswordManager.VerifyPassword("WrongPassword", salt, hash));
        Assert.False(MasterPasswordManager.VerifyPassword("", salt, hash));
    }

    [Fact]
    public void AccountExportService_ExportsAndImportsAccountsEncryptedWithoutLeakingSecrets()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "s3desk-p4-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var vault = new CredentialVault(tempDir, preferDpapi: false);
            const string awsSecret = "TOP_SECRET_AWS_KEY_998877";
            const string r2Secret = "TOP_SECRET_R2_KEY_554433";

            var accounts = new List<AccountProfile>
            {
                new()
                {
                    DisplayName = "AWS Prod",
                    Alias = "aws-prod",
                    ProviderType = StorageProviderType.AwsS3,
                    AuthMode = AccountAuthMode.AssumeRole,
                    RoleArn = "arn:aws:iam::123456789012:role/AdminS3",
                    AccessKeyId = "AKIA_PROD",
                    EncryptedSecretKey = vault.Protect(awsSecret),
                    ExternalBuckets =
                    [
                        new ExternalBucketEntry { BucketName = "partner-data", Prefix = "drop/", IsRequesterPays = true }
                    ]
                },
                new()
                {
                    DisplayName = "Cloudflare R2",
                    Alias = "cf-r2",
                    ProviderType = StorageProviderType.CloudflareR2,
                    ServiceUrl = "https://acc123.r2.cloudflarestorage.com",
                    AccessKeyId = "R2_KEY",
                    EncryptedSecretKey = vault.Protect(r2Secret)
                }
            };

            var backupJson = AccountExportService.ExportEncrypted(accounts, vault, "BackupPass!2026");

            // Plaintext secrets must NEVER appear in the backup file
            Assert.DoesNotContain(awsSecret, backupJson, StringComparison.Ordinal);
            Assert.DoesNotContain(r2Secret, backupJson, StringComparison.Ordinal);

            // Wrong password must fail with CryptographicException
            Assert.ThrowsAny<CryptographicException>(() =>
                AccountExportService.ImportEncrypted(backupJson, vault, "WrongBackupPass"));

            // Correct password restores all accounts, RoleArn, ExternalBuckets, and secrets
            var restored = AccountExportService.ImportEncrypted(backupJson, vault, "BackupPass!2026");
            Assert.Equal(2, restored.Count);
            Assert.Equal("arn:aws:iam::123456789012:role/AdminS3", restored[0].RoleArn);
            Assert.Single(restored[0].ExternalBuckets);
            Assert.Equal(awsSecret, vault.Unprotect(restored[0].EncryptedSecretKey));
            Assert.Equal(r2Secret, vault.Unprotect(restored[1].EncryptedSecretKey));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ObjectLockRuleEngine_ResolvesWormRetentionLegalHoldAndSse()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var config = new SecurityAndEncryptionConfig
        {
            DefaultSseMode = ServerSideEncryptionMode.SseKms,
            DefaultKmsKeyId = "arn:aws:kms:ap-southeast-1:111122223333:key/abc",
            UseS3BucketKey = true,
            ObjectLockAutoRules =
            [
                new ObjectLockAutoRule
                {
                    Pattern = "*.pdf;invoices/*",
                    BucketFilter = "finance-*",
                    Mode = ObjectLockRetentionMode.Compliance,
                    RetentionDays = 365,
                    ApplyLegalHold = true,
                    IsEnabled = true
                }
            ]
        };

        var matched = ObjectLockRuleEngine.ResolveUploadSecurity(config, "finance-2026", "q4/report.pdf", utcNow: fixedNow);
        Assert.Equal(ServerSideEncryptionMode.SseKms, matched.SseMode);
        Assert.Equal(ObjectLockRetentionMode.Compliance, matched.ObjectLockMode);
        Assert.Equal(fixedNow.AddDays(365), matched.ObjectLockRetainUntilUtc);
        Assert.True(matched.ObjectLockLegalHold);

        var unmatched = ObjectLockRuleEngine.ResolveUploadSecurity(config, "media-bucket", "q4/report.pdf", utcNow: fixedNow);
        Assert.Equal(ObjectLockRetentionMode.None, unmatched.ObjectLockMode);
        Assert.False(unmatched.ObjectLockLegalHold);
    }

    [Fact]
    public async Task SqliteTransferAndSettingsRepository_RoundTripsSecurityConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "s3desk-p4-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "s3desk.db");

        try
        {
            var repo1 = new SqliteTransferAndSettingsRepository(dbPath);
            var (salt, hash) = MasterPasswordManager.HashPassword("VaultMaster123");
            var cfg = new SecurityAndEncryptionConfig
            {
                DefaultSseMode = ServerSideEncryptionMode.SseS3,
                EnableClientSideEncryption = true,
                CompressionMode = ClientSideCompressionMode.Brotli,
                CompressionStrength = ClientCompressionStrength.SmallestSize,
                MasterPasswordEnabled = true,
                MasterPasswordSaltBase64 = salt,
                MasterPasswordHashBase64 = hash,
                ObjectLockAutoRules =
                [
                    new ObjectLockAutoRule { Pattern = "*.audit", Mode = ObjectLockRetentionMode.Governance, RetentionDays = 90 }
                ]
            };

            await repo1.SaveSecurityConfigAsync(cfg);

            var repo2 = new SqliteTransferAndSettingsRepository(dbPath);
            var loaded = await repo2.LoadSecurityConfigAsync();

            Assert.Equal(ServerSideEncryptionMode.SseS3, loaded.DefaultSseMode);
            Assert.True(loaded.EnableClientSideEncryption);
            Assert.Equal(ClientSideCompressionMode.Brotli, loaded.CompressionMode);
            Assert.True(loaded.MasterPasswordEnabled);
            Assert.True(MasterPasswordManager.VerifyPassword("VaultMaster123", loaded.MasterPasswordSaltBase64, loaded.MasterPasswordHashBase64));
            Assert.Single(loaded.ObjectLockAutoRules);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
