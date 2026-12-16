using System.Security.Cryptography;
using System.Text;
using S3Desk.Core.Abstractions;

namespace S3Desk.Infrastructure.Security;

public sealed class CredentialVault : ICredentialVault
{
    private const string DpapiPrefix = "dpapi:";
    private const string AesGcmPrefix = "aesgcm:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("S3Desk.CredentialVault.v1");

    private readonly string _keyFilePath;
    private readonly bool _preferDpapi;
    private readonly object _keyLock = new();
    private byte[]? _cachedAesKey;

    public CredentialVault(string? appDataDirectory = null, bool preferDpapi = true)
    {
        var baseDir = appDataDirectory ?? AppDataPathProvider.GetAppDataDirectory();
        Directory.CreateDirectory(baseDir);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(baseDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best-effort Unix 0700 restriction
            }
        }

        _keyFilePath = Path.Combine(baseDir, "vault.key");
        _preferDpapi = preferDpapi;
    }

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        var rawBytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            if (_preferDpapi && OperatingSystem.IsWindows())
            {
                var protectedBytes = ProtectedData.Protect(rawBytes, Entropy, DataProtectionScope.CurrentUser);
                return DpapiPrefix + Convert.ToBase64String(protectedBytes);
            }

            var key = GetOrCreateAesKey(allowCreate: true);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[rawBytes.Length];
            var tag = new byte[16];

            using var aes = new AesGcm(key, tagSizeInBytes: 16);
            aes.Encrypt(nonce, rawBytes, cipher, tag, Entropy);

            var combined = new byte[nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, combined, nonce.Length + tag.Length, cipher.Length);
            return AesGcmPrefix + Convert.ToBase64String(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
        }
    }

    public string Unprotect(string protectedPayload)
    {
        if (string.IsNullOrEmpty(protectedPayload))
        {
            return string.Empty;
        }

        if (protectedPayload.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI-protected credentials can only be decrypted on Windows.");
            }

            var bytes = Convert.FromBase64String(protectedPayload[DpapiPrefix.Length..]);
            var plain = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        if (protectedPayload.StartsWith(AesGcmPrefix, StringComparison.Ordinal))
        {
            var combined = Convert.FromBase64String(protectedPayload[AesGcmPrefix.Length..]);
            if (combined.Length < 28)
            {
                throw new CryptographicException("Invalid encrypted payload format.");
            }

            var nonce = combined.AsSpan(0, 12);
            var tag = combined.AsSpan(12, 16);
            var cipher = combined.AsSpan(28);
            var plain = new byte[cipher.Length];

            try
            {
                using var aes = new AesGcm(GetOrCreateAesKey(allowCreate: false), tagSizeInBytes: 16);
                aes.Decrypt(nonce, cipher, tag, plain, Entropy);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        // Backwards safety: reject unrecognized formats rather than silently treating as plaintext
        throw new CryptographicException("Unrecognized credential vault payload format.");
    }

    private byte[] GetOrCreateAesKey(bool allowCreate)
    {
        var cached = Volatile.Read(ref _cachedAesKey);
        if (cached is not null)
        {
            return cached;
        }

        lock (_keyLock)
        {
            if (_cachedAesKey is not null)
            {
                return _cachedAesKey;
            }

            if (File.Exists(_keyFilePath))
            {
                var existing = ReadValidatedKeyOrThrow(_keyFilePath);
                Volatile.Write(ref _cachedAesKey, existing);
                return existing;
            }

            if (!allowCreate)
            {
                throw new CryptographicException("Credential vault key file ('vault.key') is missing; stored credentials cannot be decrypted.");
            }

            var newKey = RandomNumberGenerator.GetBytes(32);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using var fs = new FileStream(_keyFilePath, options);
                fs.Write(newKey);
                fs.Flush(flushToDisk: true);
                Volatile.Write(ref _cachedAesKey, newKey);
                return newKey;
            }
            catch (IOException) when (File.Exists(_keyFilePath))
            {
                // Another process created vault.key atomically first -> zeroize our loser key and read winner's key
                CryptographicOperations.ZeroMemory(newKey);
                var existing = ReadValidatedKeyOrThrow(_keyFilePath);
                Volatile.Write(ref _cachedAesKey, existing);
                return existing;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(newKey);
                throw;
            }
        }
    }

    private static byte[] ReadValidatedKeyOrThrow(string keyFilePath)
    {
        byte[]? existing = null;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                existing = File.ReadAllBytes(keyFilePath);
                if (existing.Length == 32)
                {
                    return existing;
                }

                // If another process just created the file and is mid-flush (0 bytes), give it a brief moment before failing
                if (existing.Length == 0 && attempt < 14)
                {
                    Thread.Sleep(20);
                    continue;
                }

                CryptographicOperations.ZeroMemory(existing);
                throw new CryptographicException($"Credential vault key file is corrupted (expected 32 bytes, found {existing.Length}). Refusing to overwrite.");
            }
            catch (IOException) when (attempt < 14)
            {
                // Sibling process is currently flushing CreateNew handle on Windows -> brief retry
                Thread.Sleep(20);
            }
        }

        throw new CryptographicException("Could not read credential vault key file ('vault.key') after retries.");
    }
}

public static class AppDataPathProvider
{
    public static string GetAppDataDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        var path = Path.Combine(localAppData, "S3Desk");
        Directory.CreateDirectory(path);
        return path;
    }

    public static string GetDefaultDatabasePath() =>
        Path.Combine(GetAppDataDirectory(), "s3desk.db");
}
