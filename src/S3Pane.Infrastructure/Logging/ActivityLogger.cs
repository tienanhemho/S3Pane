using System.Collections.Concurrent;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;

namespace S3Pane.Infrastructure.Logging;

public sealed class ActivityLogger : IActivityLogger
{
    private const int MaxEntries = 2_000;
    private readonly ConcurrentQueue<DiagnosticLogEntry> _entries = new();

    public event EventHandler<DiagnosticLogEntry>? EntryLogged;

    public void Log(DiagnosticLogEntry entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries && _entries.TryDequeue(out _))
        {
        }

        EntryLogged?.Invoke(this, entry);
    }

    public void LogInfo(
        Guid? accountId,
        string accountName,
        string operation,
        string message,
        string? bucket = null,
        string? key = null,
        long durationMs = 0) =>
        Log(new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            accountId,
            accountName,
            operation,
            bucket,
            key,
            null,
            durationMs,
            DiagnosticLogLevel.Info,
            message));

    public void LogSuccess(
        Guid? accountId,
        string accountName,
        string operation,
        string message,
        string? bucket = null,
        string? key = null,
        int? statusCode = 200,
        long durationMs = 0) =>
        Log(new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            accountId,
            accountName,
            operation,
            bucket,
            key,
            statusCode,
            durationMs,
            DiagnosticLogLevel.Success,
            message));

    public void LogWarning(
        Guid? accountId,
        string accountName,
        string operation,
        string message,
        string? bucket = null,
        string? key = null) =>
        Log(new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            accountId,
            accountName,
            operation,
            bucket,
            key,
            null,
            0,
            DiagnosticLogLevel.Warning,
            message));

    public void LogError(
        Guid? accountId,
        string accountName,
        string operation,
        string message,
        string? bucket = null,
        string? key = null,
        int? statusCode = null,
        long durationMs = 0) =>
        Log(new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            accountId,
            accountName,
            operation,
            bucket,
            key,
            statusCode,
            durationMs,
            DiagnosticLogLevel.Error,
            message));

    public IReadOnlyList<DiagnosticLogEntry> GetRecentEntries() => [.. _entries];

    public void Clear()
    {
        while (_entries.TryDequeue(out _))
        {
        }
    }
}
