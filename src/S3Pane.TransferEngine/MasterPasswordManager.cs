using System.Security.Cryptography;
using System.Text;

namespace S3Pane.TransferEngine;

public static class MasterPasswordManager
{
    private const int Pbkdf2Iterations = 310_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static (string SaltBase64, string HashBase64) HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        byte[]? hash = null;
        try
        {
            hash = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                HashBytes);

            return (Convert.ToBase64String(salt), Convert.ToBase64String(hash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            if (hash is not null)
            {
                CryptographicOperations.ZeroMemory(hash);
            }
        }
    }

    public static bool VerifyPassword(string password, string saltBase64, string expectedHashBase64)
    {
        if (string.IsNullOrEmpty(password) ||
            string.IsNullOrWhiteSpace(saltBase64) ||
            string.IsNullOrWhiteSpace(expectedHashBase64))
        {
            return false;
        }

        byte[]? passwordBytes = null;
        byte[]? actual = null;
        byte[]? expected = null;
        try
        {
            var salt = Convert.FromBase64String(saltBase64);
            expected = Convert.FromBase64String(expectedHashBase64);

            // Reject tampered or truncated salt/hash lengths strictly
            if (salt.Length != SaltBytes || expected.Length != HashBytes)
            {
                return false;
            }

            passwordBytes = Encoding.UTF8.GetBytes(password);
            actual = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                HashBytes);

            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (passwordBytes is not null) CryptographicOperations.ZeroMemory(passwordBytes);
            if (actual is not null) CryptographicOperations.ZeroMemory(actual);
            if (expected is not null) CryptographicOperations.ZeroMemory(expected);
        }
    }
}
