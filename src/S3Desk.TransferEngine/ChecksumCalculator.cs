using System.Security.Cryptography;
using S3Desk.Core.Models;

namespace S3Desk.TransferEngine;

public static class ChecksumCalculator
{
    private static readonly uint[] Crc32Table = BuildCrcTable(0xEDB88320u);
    private static readonly uint[] Crc32CTable = BuildCrcTable(0x82F63B78u);

    public static string ComputeHex(ReadOnlySpan<byte> data, ChecksumMode mode) => mode switch
    {
        ChecksumMode.Md5 => Convert.ToHexStringLower(MD5.HashData(data)),
        ChecksumMode.Sha1 => Convert.ToHexStringLower(SHA1.HashData(data)),
        ChecksumMode.Sha256 => Convert.ToHexStringLower(SHA256.HashData(data)),
        ChecksumMode.Crc32 => ComputeCrc(data, Crc32Table).ToString("x8"),
        ChecksumMode.Crc32C => ComputeCrc(data, Crc32CTable).ToString("x8"),
        _ => Convert.ToHexStringLower(MD5.HashData(data))
    };

    public static async Task<string> ComputeFileHashHexAsync(
        string filePath,
        ChecksumMode mode = ChecksumMode.Md5,
        CancellationToken ct = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true);
        return await ComputeStreamHashHexAsync(fs, mode, ct);
    }

    public static async Task<string> ComputeStreamHashHexAsync(
        Stream stream,
        ChecksumMode mode = ChecksumMode.Md5,
        CancellationToken ct = default)
    {
        switch (mode)
        {
            case ChecksumMode.Md5:
                return Convert.ToHexStringLower(await MD5.HashDataAsync(stream, ct));
            case ChecksumMode.Sha1:
                return Convert.ToHexStringLower(await SHA1.HashDataAsync(stream, ct));
            case ChecksumMode.Sha256:
                return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            case ChecksumMode.Crc32:
            case ChecksumMode.Crc32C:
            {
                var table = mode == ChecksumMode.Crc32 ? Crc32Table : Crc32CTable;
                uint crc = 0xFFFFFFFFu;
                var buffer = new byte[65536];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        crc = (crc >> 8) ^ table[(crc ^ buffer[i]) & 0xFF];
                    }
                }

                return (crc ^ 0xFFFFFFFFu).ToString("x8");
            }
            default:
                return Convert.ToHexStringLower(await MD5.HashDataAsync(stream, ct));
        }
    }

    /// <summary>
    /// Computes the exact AWS S3 multipart ETag format: MD5(concat(part_md5_raw_bytes))-partCount.
    /// </summary>
    public static string ComputeAwsMultipartETag(IReadOnlyList<string> partMd5HexValues)
    {
        if (partMd5HexValues.Count == 0)
        {
            return string.Empty;
        }

        var combined = new byte[partMd5HexValues.Count * 16];
        for (var i = 0; i < partMd5HexValues.Count; i++)
        {
            var raw = Convert.FromHexString(partMd5HexValues[i].Trim().Trim('"'));
            if (raw.Length != 16)
            {
                throw new FormatException($"Part #{i + 1} MD5 hex must decode to exactly 16 bytes, got {raw.Length} bytes.");
            }

            Buffer.BlockCopy(raw, 0, combined, i * 16, 16);
        }

        var finalHash = Convert.ToHexStringLower(MD5.HashData(combined));
        return $"{finalHash}-{partMd5HexValues.Count}";
    }

    /// <summary>
    /// Verifies a local file against an S3 ETag (supports single-part 32-char MD5 ETags and multipart hash-N ETags).
    /// Fails closed whenever a standard/configured part layout matches the part count but the computed hash differs!
    /// </summary>
    public static async Task<(bool IsVerified, string Summary)> VerifyLocalFileAgainstETagAsync(
        string localFilePath,
        string? remoteETag,
        int multipartPartSizeBytes = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        var cleanETag = (remoteETag ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrEmpty(cleanETag))
        {
            return (true, "No remote ETag");
        }

        // Standard single-part MD5 ETag (strictly 32 hex characters, no dash)
        if (cleanETag.Length == 32 && IsHexString(cleanETag))
        {
            var localMd5 = await ComputeFileHashHexAsync(localFilePath, ChecksumMode.Md5, ct);
            return localMd5.Equals(cleanETag, StringComparison.OrdinalIgnoreCase)
                ? (true, "Verified (MD5)")
                : (false, $"MD5 mismatch (local={localMd5[..8]}.. vs remote={cleanETag[..8]}..)");
        }

        // Multipart ETag: <32-hex>-<partCount>
        var dashIdx = cleanETag.IndexOf('-');
        if (dashIdx == 32 &&
            IsHexString(cleanETag.AsSpan(0, 32)) &&
            int.TryParse(cleanETag[(dashIdx + 1)..], out var partCount) &&
            partCount > 0)
        {
            var fileLen = new FileInfo(localFilePath).Length;
            var safeConfiguredPartSize = multipartPartSizeBytes > 0 ? multipartPartSizeBytes : 16 * 1024 * 1024;
            int[] candidateSizes =
            [
                safeConfiguredPartSize,
                5 * 1024 * 1024,
                8 * 1024 * 1024,
                16 * 1024 * 1024,
                32 * 1024 * 1024,
                64 * 1024 * 1024,
                128 * 1024 * 1024
            ];

            var testedMatchingLayouts = 0;
            foreach (var partSize in candidateSizes.Distinct())
            {
                var expectedParts = fileLen == 0 ? 1 : (int)((fileLen + partSize - 1) / partSize);
                if (expectedParts != partCount)
                {
                    continue;
                }

                testedMatchingLayouts++;
                var computed = await ComputeFileMultipartETagAsync(localFilePath, partSize, ct);
                if (computed.Equals(cleanETag, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, $"Verified (Multipart ETag, {partCount} parts)");
                }
            }

            // If at least one standard/configured part layout matched partCount and NONE matched the ETag, report corruption!
            if (testedMatchingLayouts > 0)
            {
                return (false, $"Multipart ETag mismatch ({partCount} parts, tested {testedMatchingLayouts} matching layout(s))");
            }

            // Remote used an unusual non-standard or unequal part layout (e.g., 13 MB parts from a third-party uploader)
            return (true, $"Multipart ETag ({partCount} parts — custom part layout)");
        }

        return (true, "ETag opaque (SSE-KMS/custom)");
    }

    /// <summary>
    /// Computes the AWS S3 multipart ETag using a fixed 64 KB streaming buffer (IncrementalHash)
    /// so verifying 512 MB-part files never allocates large LOH arrays!
    /// </summary>
    public static async Task<string> ComputeFileMultipartETagAsync(
        string filePath,
        int partSizeBytes,
        CancellationToken ct = default)
    {
        if (partSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partSizeBytes), "Part size must be greater than zero.");
        }

        var partHashes = new List<string>();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072, useAsync: true);
        var streamBuf = new byte[65_536];

        while (true)
        {
            using var partMd5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            long partBytesRead = 0;

            while (partBytesRead < partSizeBytes)
            {
                var toRead = (int)Math.Min(streamBuf.Length, partSizeBytes - partBytesRead);
                var read = await fs.ReadAsync(streamBuf.AsMemory(0, toRead), ct);
                if (read == 0)
                {
                    break;
                }

                partMd5.AppendData(streamBuf, 0, read);
                partBytesRead += read;
            }

            if (partBytesRead == 0)
            {
                break;
            }

            partHashes.Add(Convert.ToHexStringLower(partMd5.GetHashAndReset()));
        }

        // Valid 0-byte 1-part multipart upload ETag
        if (partHashes.Count == 0)
        {
            partHashes.Add(Convert.ToHexStringLower(MD5.HashData([])));
        }

        return ComputeAwsMultipartETag(partHashes);
    }

    private static bool IsHexString(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (var c in value)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> data, uint[] table)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = (crc >> 8) ^ table[(crc ^ b) & 0xFF];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable(uint polynomial)
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? polynomial ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
