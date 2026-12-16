using System.Diagnostics;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;

namespace S3Desk.TransferEngine;

public sealed class BandwidthThrottler : IBandwidthThrottler, IDisposable
{
    private readonly object _tokenLock = new();
    private volatile TransferSettings _settings = new();
    private double _availableTokens;
    private long _lastRefillTimestamp = Stopwatch.GetTimestamp();

    public TransferSettings CurrentSettings => _settings;

    public void UpdateSettings(TransferSettings settings)
    {
        _settings = settings;
    }

    public async ValueTask WaitForBudgetAsync(int bytesRequested, CancellationToken ct = default)
    {
        if (bytesRequested <= 0)
        {
            return;
        }

        var limitPerSec = _settings.GetActiveBandwidthLimitBytesPerSecond(DateTime.Now);
        if (limitPerSec <= 0)
        {
            return; // Unlimited
        }

        // Token-bucket reservation (GCRA): hold lock only for nanoseconds (never across Task.Delay!)
        // Eliminates head-of-line starvation while enforcing exact aggregate bandwidth across concurrent transfers.
        double waitTotalMs;
        lock (_tokenLock)
        {
            limitPerSec = _settings.GetActiveBandwidthLimitBytesPerSecond(DateTime.Now);
            if (limitPerSec <= 0)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var elapsedSeconds = Stopwatch.GetElapsedTime(_lastRefillTimestamp, now).TotalSeconds;
            _lastRefillTimestamp = now;

            var bucketCapacity = (double)limitPerSec;
            _availableTokens = Math.Min(bucketCapacity, _availableTokens + elapsedSeconds * limitPerSec);
            _availableTokens -= bytesRequested;

            waitTotalMs = _availableTokens >= 0
                ? 0
                : (-_availableTokens / limitPerSec) * 1000.0;
        }

        if (waitTotalMs <= 0)
        {
            return;
        }

        // Sleep outside lock in bounded slices so raising/disabling the limit takes effect within <= 250ms
        var deadlineTick = Stopwatch.GetTimestamp() + (long)(waitTotalMs / 1000.0 * Stopwatch.Frequency);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_settings.GetActiveBandwidthLimitBytesPerSecond(DateTime.Now) <= 0)
            {
                return;
            }

            var remainingMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadlineTick).TotalMilliseconds;
            if (remainingMs <= 1.0)
            {
                return;
            }

            var sliceMs = (int)Math.Clamp(Math.Ceiling(remainingMs), 5, 250);
            await Task.Delay(sliceMs, ct);
        }
    }

    public void Dispose()
    {
        // No unmanaged handles (pure lock-based GCRA)
    }
}

public sealed class ThrottledStream(
    Stream inner,
    IBandwidthThrottler? throttler,
    IProgress<long>? progress = null,
    long initialProgressBytes = 0,
    bool leaveOpen = true) : Stream
{
    private readonly long _initialProgressBytes = initialProgressBytes;
    private long _totalBytes = initialProgressBytes;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set
        {
            inner.Position = value;
            _totalBytes = _initialProgressBytes + inner.Position;
        }
    }

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            if (throttler is not null)
            {
                throttler.WaitForBudgetAsync(read).AsTask().GetAwaiter().GetResult();
            }

            _totalBytes += read;
            progress?.Report(_totalBytes);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        if (read > 0)
        {
            if (throttler is not null)
            {
                await throttler.WaitForBudgetAsync(read, cancellationToken);
            }

            _totalBytes += read;
            progress?.Report(_totalBytes);
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (throttler is not null && count > 0)
        {
            throttler.WaitForBudgetAsync(count).AsTask().GetAwaiter().GetResult();
        }

        inner.Write(buffer, offset, count);
        if (count > 0)
        {
            _totalBytes += count;
            progress?.Report(_totalBytes);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (throttler is not null && buffer.Length > 0)
        {
            await throttler.WaitForBudgetAsync(buffer.Length, cancellationToken);
        }

        await inner.WriteAsync(buffer, cancellationToken);
        if (buffer.Length > 0)
        {
            _totalBytes += buffer.Length;
            progress?.Report(_totalBytes);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        var pos = inner.Seek(offset, origin);
        _totalBytes = _initialProgressBytes + pos;
        return pos;
    }
    public override void SetLength(long value) => inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen)
        {
            await inner.DisposeAsync();
        }

        await base.DisposeAsync();
    }
}
