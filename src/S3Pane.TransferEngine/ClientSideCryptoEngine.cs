using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using S3Pane.Core.Models;

namespace S3Pane.TransferEngine;

/// <summary>
/// Streaming chunked AES-256-GCM Client-Side Encryption with optional GZip/Brotli compression.
/// Uses per-chunk derived nonces and authenticated sequence numbers (AAD) to prevent tampering,
/// chunk reordering, or truncation on arbitrarily large files.
/// </summary>
public static class ClientSideCryptoEngine
{
    public const string MetaCseKey = "s3pane-cse";
    public const string MetaCseVersion = "aes256gcm-v1";
    public const string MetaCompKey = "s3pane-comp";
    public const string AwsMetaPrefix = "x-amz-meta-";

    public static bool TryGetUserMetadataValue(
        IReadOnlyDictionary<string, string>? userMetadata,
        string key,
        out string? value)
    {
        if (userMetadata is null || userMetadata.Count == 0 || string.IsNullOrWhiteSpace(key))
        {
            value = null;
            return false;
        }

        var bareKey = key.StartsWith(AwsMetaPrefix, StringComparison.OrdinalIgnoreCase)
            ? key[AwsMetaPrefix.Length..]
            : key;

        if (userMetadata.TryGetValue(bareKey, out value))
        {
            return true;
        }

        if (userMetadata.TryGetValue(AwsMetaPrefix + bareKey, out value))
        {
            return true;
        }

        // Case-insensitive fallback if dictionary uses ordinal comparer
        foreach (var kv in userMetadata)
        {
            if (kv.Key.Equals(bareKey, StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals(AwsMetaPrefix + bareKey, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public static bool IsClientSideEncrypted(IReadOnlyDictionary<string, string>? userMetadata) =>
        TryGetUserMetadataValue(userMetadata, MetaCseKey, out var cseVal) &&
        string.Equals(cseVal, MetaCseVersion, StringComparison.OrdinalIgnoreCase);

    public static bool RequiresClientRestore(IReadOnlyDictionary<string, string>? userMetadata) =>
        IsClientSideEncrypted(userMetadata) ||
        (TryGetUserMetadataValue(userMetadata, MetaCompKey, out var compVal) &&
         compVal is not null &&
         (compVal.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
          compVal.Equals("brotli", StringComparison.OrdinalIgnoreCase)));

    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("S3PANECSE1"); // 10 bytes
    private const int DefaultChunkSize = 65_536; // 64 KB
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static string GenerateRandomAes256KeyBase64() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static byte[] ParseAes256Key(string base64Key)
    {
        var bytes = Convert.FromBase64String(base64Key.Trim());
        if (bytes.Length != 32)
        {
            throw new CryptographicException($"AES-256 key must be exactly 32 bytes (256 bits), got {bytes.Length} bytes.");
        }

        return bytes;
    }

    public static async Task<Dictionary<string, string>> TransformForUploadAsync(
        Stream sourcePlaintext,
        Stream destinationOutput,
        bool encrypt,
        byte[]? aes256Key,
        ClientSideCompressionMode compression,
        ClientCompressionStrength strength,
        CancellationToken ct = default)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var compLevel = strength switch
        {
            ClientCompressionStrength.Fastest => CompressionLevel.Fastest,
            ClientCompressionStrength.SmallestSize => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };

        if (!encrypt && compression == ClientSideCompressionMode.None)
        {
            await sourcePlaintext.CopyToAsync(destinationOutput, ct);
            return metadata;
        }

        if (compression != ClientSideCompressionMode.None)
        {
            metadata[MetaCompKey] = compression == ClientSideCompressionMode.Brotli ? "brotli" : "gzip";
        }

        if (encrypt)
        {
            if (aes256Key is null || aes256Key.Length != 32)
            {
                throw new CryptographicException("A valid 256-bit Client-Side Encryption key is required.");
            }

            metadata[MetaCseKey] = MetaCseVersion;
        }

        // Direct single-stage streaming paths (zero intermediate buffer)
        if (!encrypt)
        {
            await using Stream compStream = compression == ClientSideCompressionMode.Brotli
                ? new BrotliStream(destinationOutput, compLevel, leaveOpen: true)
                : new GZipStream(destinationOutput, compLevel, leaveOpen: true);
            await sourcePlaintext.CopyToAsync(compStream, ct);
            return metadata;
        }

        if (compression == ClientSideCompressionMode.None)
        {
            await EncryptStreamAsync(sourcePlaintext, destinationOutput, aes256Key!, ct);
            return metadata;
        }

        // Dual-stage bounded pipe: Compress -> Bounded Channel (<= ~512 KB RAM) -> AES-256-GCM Encrypt
        var channel = Channel.CreateBounded<PooledChunk>(new BoundedChannelOptions(8)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? producerError = null;

        var producerTask = Task.Run(async () =>
        {
            try
            {
                await using (var writerStream = new ChannelWriterStream(channel.Writer))
                {
                    await using Stream compStream = compression == ClientSideCompressionMode.Brotli
                        ? new BrotliStream(writerStream, compLevel, leaveOpen: true)
                        : new GZipStream(writerStream, compLevel, leaveOpen: true);
                    await sourcePlaintext.CopyToAsync(compStream, linkedCts.Token);
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                producerError = ex;
                channel.Writer.TryComplete(ex);
                await linkedCts.CancelAsync();
            }
        }, CancellationToken.None);

        try
        {
            await using var readerStream = new ChannelReaderStream(channel.Reader);
            await EncryptStreamAsync(readerStream, destinationOutput, aes256Key!, linkedCts.Token);
        }
        catch
        {
            await linkedCts.CancelAsync();
            try
            {
                await producerTask;
            }
            catch
            {
                // Observed below
            }

            if (producerError is not null && producerError is not OperationCanceledException)
            {
                throw producerError;
            }

            throw;
        }

        await producerTask;
        if (producerError is not null)
        {
            throw producerError;
        }

        return metadata;
    }

    public static async Task RestoreAfterDownloadAsync(
        Stream downloadedInput,
        Stream finalPlaintextOutput,
        IReadOnlyDictionary<string, string> userMetadata,
        byte[]? aes256Key,
        CancellationToken ct = default)
    {
        var isEncrypted = IsClientSideEncrypted(userMetadata);

        TryGetUserMetadataValue(userMetadata, MetaCompKey, out var compVal);
        var compression = compVal?.ToLowerInvariant() switch
        {
            "gzip" => ClientSideCompressionMode.GZip,
            "brotli" => ClientSideCompressionMode.Brotli,
            _ => ClientSideCompressionMode.None
        };

        if (!isEncrypted && compression == ClientSideCompressionMode.None)
        {
            await downloadedInput.CopyToAsync(finalPlaintextOutput, ct);
            return;
        }

        if (isEncrypted && (aes256Key is null || aes256Key.Length != 32))
        {
            throw new CryptographicException("Object is Client-Side Encrypted (AES-256-GCM) but no matching CSE key is configured.");
        }

        // Direct single-stage streaming paths (zero intermediate buffer)
        if (!isEncrypted)
        {
            await using Stream decomp = compression == ClientSideCompressionMode.Brotli
                ? new BrotliStream(downloadedInput, CompressionMode.Decompress, leaveOpen: true)
                : new GZipStream(downloadedInput, CompressionMode.Decompress, leaveOpen: true);
            await decomp.CopyToAsync(finalPlaintextOutput, ct);
            return;
        }

        if (compression == ClientSideCompressionMode.None)
        {
            await DecryptStreamAsync(downloadedInput, finalPlaintextOutput, aes256Key!, ct);
            return;
        }

        // Dual-stage bounded pipe: AES-256-GCM Decrypt -> Bounded Channel (<= ~512 KB RAM) -> Decompress
        var channel = Channel.CreateBounded<PooledChunk>(new BoundedChannelOptions(8)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? producerError = null;

        var producerTask = Task.Run(async () =>
        {
            try
            {
                await using (var writerStream = new ChannelWriterStream(channel.Writer))
                {
                    await DecryptStreamAsync(downloadedInput, writerStream, aes256Key!, linkedCts.Token);
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                producerError = ex;
                channel.Writer.TryComplete(ex);
                await linkedCts.CancelAsync();
            }
        }, CancellationToken.None);

        try
        {
            await using var readerStream = new ChannelReaderStream(channel.Reader);
            await using Stream decomp = compression == ClientSideCompressionMode.Brotli
                ? new BrotliStream(readerStream, CompressionMode.Decompress, leaveOpen: true)
                : new GZipStream(readerStream, CompressionMode.Decompress, leaveOpen: true);
            await decomp.CopyToAsync(finalPlaintextOutput, linkedCts.Token);
        }
        catch
        {
            await linkedCts.CancelAsync();
            try
            {
                await producerTask;
            }
            catch
            {
                // Observed below
            }

            if (producerError is not null && producerError is not OperationCanceledException)
            {
                throw producerError;
            }

            throw;
        }

        await producerTask;
        if (producerError is not null)
        {
            throw producerError;
        }
    }

    public static async Task EncryptStreamAsync(Stream plaintext, Stream ciphertextOut, byte[] key, CancellationToken ct = default)
    {
        var baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var header = new byte[MagicHeader.Length + NonceSize + 4];
        Buffer.BlockCopy(MagicHeader, 0, header, 0, MagicHeader.Length);
        Buffer.BlockCopy(baseNonce, 0, header, MagicHeader.Length, NonceSize);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(MagicHeader.Length + NonceSize, 4), DefaultChunkSize);
        await ciphertextOut.WriteAsync(header, ct);

        using var aes = new AesGcm(key, TagSize);
        var plainBuf = new byte[DefaultChunkSize];
        var cipherBuf = new byte[DefaultChunkSize];
        var tagBuf = new byte[TagSize];
        var lenPrefix = new byte[4];
        var nonce = new byte[NonceSize];
        var aad = new byte[8];
        ulong chunkIndex = 0;

        while (true)
        {
            var read = await ReadFullChunkAsync(plaintext, plainBuf, ct);
            if (read == 0)
            {
                break;
            }

            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            BinaryPrimitives.WriteUInt64BigEndian(aad, chunkIndex);
            aes.Encrypt(nonce, plainBuf.AsSpan(0, read), cipherBuf.AsSpan(0, read), tagBuf, aad);

            BinaryPrimitives.WriteInt32BigEndian(lenPrefix, read);
            await ciphertextOut.WriteAsync(lenPrefix, ct);
            await ciphertextOut.WriteAsync(tagBuf, ct);
            await ciphertextOut.WriteAsync(cipherBuf.AsMemory(0, read), ct);
            chunkIndex++;
        }

        // Write EOF sentinel (len = 0) authenticated with final chunkIndex to detect truncation
        BinaryPrimitives.WriteInt32BigEndian(lenPrefix, 0);
        DeriveChunkNonce(baseNonce, ulong.MaxValue, nonce);
        BinaryPrimitives.WriteUInt64BigEndian(aad, chunkIndex);
        aes.Encrypt(nonce, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, tagBuf, aad);

        await ciphertextOut.WriteAsync(lenPrefix, ct);
        await ciphertextOut.WriteAsync(tagBuf, ct);
    }

    public static async Task DecryptStreamAsync(Stream ciphertextIn, Stream plaintextOut, byte[] key, CancellationToken ct = default)
    {
        var header = new byte[MagicHeader.Length + NonceSize + 4];
        await ReadExactOrThrowAsync(ciphertextIn, header, ct);

        if (!header.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
        {
            throw new CryptographicException("Invalid S3Pane CSE header magic.");
        }

        var baseNonce = header.AsSpan(MagicHeader.Length, NonceSize).ToArray();
        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(MagicHeader.Length + NonceSize, 4));
        if (chunkSize is <= 0 or > 16 * 1024 * 1024)
        {
            throw new CryptographicException("Invalid S3Pane CSE chunk size.");
        }

        using var aes = new AesGcm(key, TagSize);
        var cipherBuf = new byte[chunkSize];
        var plainBuf = new byte[chunkSize];
        var tagBuf = new byte[TagSize];
        var lenPrefix = new byte[4];
        var nonce = new byte[NonceSize];
        var aad = new byte[8];
        ulong chunkIndex = 0;

        while (true)
        {
            await ReadExactOrThrowAsync(ciphertextIn, lenPrefix, ct);
            var len = BinaryPrimitives.ReadInt32BigEndian(lenPrefix);

            if (len == 0)
            {
                await ReadExactOrThrowAsync(ciphertextIn, tagBuf, ct);
                DeriveChunkNonce(baseNonce, ulong.MaxValue, nonce);
                BinaryPrimitives.WriteUInt64BigEndian(aad, chunkIndex);
                aes.Decrypt(nonce, ReadOnlySpan<byte>.Empty, tagBuf, Span<byte>.Empty, aad);
                return;
            }

            if (len < 0 || len > chunkSize)
            {
                throw new CryptographicException("Corrupted CSE chunk length.");
            }

            await ReadExactOrThrowAsync(ciphertextIn, tagBuf, ct);
            await ReadExactOrThrowAsync(ciphertextIn, cipherBuf.AsMemory(0, len), ct);

            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            BinaryPrimitives.WriteUInt64BigEndian(aad, chunkIndex);
            aes.Decrypt(nonce, cipherBuf.AsSpan(0, len), tagBuf, plainBuf.AsSpan(0, len), aad);

            await plaintextOut.WriteAsync(plainBuf.AsMemory(0, len), ct);
            chunkIndex++;
        }
    }

    private static void DeriveChunkNonce(byte[] baseNonce, ulong chunkIndex, byte[] destination)
    {
        Buffer.BlockCopy(baseNonce, 0, destination, 0, NonceSize);
        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(counterBytes, chunkIndex);
        for (var i = 0; i < 8; i++)
        {
            destination[4 + i] ^= counterBytes[i];
        }
    }

    private static async Task<int> ReadFullChunkAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static async Task ReadExactOrThrowAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], ct);
            if (read == 0)
            {
                throw new CryptographicException("Unexpected end of encrypted stream (possible truncation).");
            }

            total += read;
        }
    }

    private readonly record struct PooledChunk(byte[] Buffer, int Length);

    private sealed class ChannelWriterStream(ChannelWriter<PooledChunk> writer) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            buffer.Span.CopyTo(rented);
            try
            {
                await writer.WriteAsync(new PooledChunk(rented, buffer.Length), cancellationToken);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }
    }

    private sealed class ChannelReaderStream(ChannelReader<PooledChunk> reader) : Stream
    {
        private byte[]? _currentBuffer;
        private int _currentOffset;
        private int _currentLength;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            while (_currentBuffer is null || _currentOffset >= _currentLength)
            {
                ReleaseCurrentBuffer();
                if (!await reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }

                if (reader.TryRead(out var chunk))
                {
                    _currentBuffer = chunk.Buffer;
                    _currentOffset = 0;
                    _currentLength = chunk.Length;
                }
            }

            var toCopy = Math.Min(buffer.Length, _currentLength - _currentOffset);
            _currentBuffer.AsSpan(_currentOffset, toCopy).CopyTo(buffer.Span);
            _currentOffset += toCopy;

            if (_currentOffset >= _currentLength)
            {
                ReleaseCurrentBuffer();
            }

            return toCopy;
        }

        private void ReleaseCurrentBuffer()
        {
            if (_currentBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_currentBuffer);
                _currentBuffer = null;
                _currentOffset = 0;
                _currentLength = 0;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseCurrentBuffer();
                while (reader.TryRead(out var remaining))
                {
                    ArrayPool<byte>.Shared.Return(remaining.Buffer);
                }
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            return ValueTask.CompletedTask;
        }
    }
}
