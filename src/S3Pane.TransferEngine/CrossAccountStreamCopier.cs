using System.Buffers;
using System.IO.Pipelines;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;

namespace S3Pane.TransferEngine;

/// <summary>
/// Streams objects directly from one cloud account session to another through a bounded
/// in-memory System.IO.Pipelines ring buffer without writing temporary files to local disk.
/// </summary>
public sealed class CrossAccountStreamCopier(IBandwidthThrottler? throttler = null) : ICrossAccountStreamCopier
{
    private const long PauseWriterThresholdBytes = 16 * 1024 * 1024;
    private const long ResumeWriterThresholdBytes = 8 * 1024 * 1024;
    private const int ReadChunkSizeBytes = 128 * 1024;

    public async Task CopyDirectAsync(
        IS3AccountSession sourceSession,
        ObjectAddress source,
        IS3AccountSession destinationSession,
        ObjectAddress destination,
        IProgress<long>? bytesTransferredProgress = null,
        CancellationToken ct = default)
    {
        var metadata = await sourceSession.GetObjectMetadataAsync(source, ct: ct);

        var pipe = new Pipe(new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            pauseWriterThreshold: PauseWriterThresholdBytes,
            resumeWriterThreshold: ResumeWriterThresholdBytes,
            minimumSegmentSize: ReadChunkSizeBytes,
            useSynchronizationContext: false));

        // Linked CTS guarantees immediate cancellation of the peer task when either reader or writer fails
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var fillTask = FillPipeFromSourceAsync(sourceSession, source, metadata.ContentLength, pipe.Writer, throttler, linkedCts);
        var drainTask = DrainPipeToDestinationAsync(
            destinationSession,
            destination,
            metadata,
            pipe.Reader,
            bytesTransferredProgress,
            linkedCts);

        await Task.WhenAll(fillTask, drainTask);
    }

    private static async Task FillPipeFromSourceAsync(
        IS3AccountSession sourceSession,
        ObjectAddress source,
        long expectedContentLength,
        PipeWriter writer,
        IBandwidthThrottler? throttler,
        CancellationTokenSource linkedCts)
    {
        var ct = linkedCts.Token;
        Exception? readException = null;
        long totalBytesRead = 0;

        try
        {
            await using var sourceStream = await sourceSession.OpenReadStreamAsync(source, ct: ct);
            while (true)
            {
                var memory = writer.GetMemory(ReadChunkSizeBytes);
                var bytesRead = await sourceStream.ReadAsync(memory, ct);
                if (bytesRead == 0)
                {
                    break;
                }

                totalBytesRead += bytesRead;

                // Charge bandwidth budget AFTER ReadAsync using ACTUAL bytesRead (prevents 8x-128x TLS over-throttling)
                if (throttler is not null)
                {
                    await throttler.WaitForBudgetAsync(bytesRead, ct);
                }

                writer.Advance(bytesRead);
                var flushResult = await writer.FlushAsync(ct);
                if (flushResult.IsCompleted || flushResult.IsCanceled)
                {
                    break;
                }
            }

            // CRITICAL DATA-SAFETY GUARD: verify full expected byte length was received so a truncated stream
            // NEVER completes and triggers CrossAccountStreamMove source deletion!
            if (expectedContentLength >= 0 && totalBytesRead != expectedContentLength && !ct.IsCancellationRequested)
            {
                throw new EndOfStreamException(
                    $"Premature EOF during cross-account copy of '{source.BucketName}/{source.Key}': expected {expectedContentLength:N0} bytes, received {totalBytesRead:N0} bytes.");
            }
        }
        catch (Exception ex)
        {
            readException = ex;
            try { await linkedCts.CancelAsync(); } catch { /* ignore */ }
            throw;
        }
        finally
        {
            await writer.CompleteAsync(readException);
        }
    }

    private static async Task DrainPipeToDestinationAsync(
        IS3AccountSession destinationSession,
        ObjectAddress destination,
        ObjectDetailedMetadata metadata,
        PipeReader reader,
        IProgress<long>? bytesTransferredProgress,
        CancellationTokenSource linkedCts)
    {
        var ct = linkedCts.Token;
        Exception? writeException = null;

        try
        {
            // leaveOpen: true so finally's reader.CompleteAsync(writeException) actually propagates the error to PipeWriter!
            await using var readStream = reader.AsStream(leaveOpen: true);

            var preservedHeaders = new UploadSecurityOptions
            {
                CacheControl = metadata.CacheControl,
                ContentDisposition = metadata.ContentDisposition,
                ContentEncoding = metadata.ContentEncoding
            };

            if (preservedHeaders.HasCustomHeaders)
            {
                await destinationSession.UploadStreamWithSecurityAsync(
                    destination.BucketName,
                    destination.Key,
                    readStream,
                    contentLength: metadata.ContentLength,
                    contentType: metadata.ContentType,
                    userMetadata: metadata.UserMetadata,
                    securityOptions: preservedHeaders,
                    progress: bytesTransferredProgress,
                    ct: ct);
            }
            else
            {
                await destinationSession.UploadStreamAsync(
                    destination.BucketName,
                    destination.Key,
                    readStream,
                    contentLength: metadata.ContentLength,
                    contentType: metadata.ContentType,
                    userMetadata: metadata.UserMetadata,
                    progress: bytesTransferredProgress,
                    ct: ct);
            }
        }
        catch (Exception ex)
        {
            writeException = ex;
            try { await linkedCts.CancelAsync(); } catch { /* ignore */ }
            throw;
        }
        finally
        {
            await reader.CompleteAsync(writeException);
        }
    }
}
