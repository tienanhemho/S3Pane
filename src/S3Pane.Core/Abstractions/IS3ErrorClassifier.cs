using System.Net;

namespace S3Pane.Core.Abstractions;

public readonly record struct S3ExceptionMetadata(HttpStatusCode? StatusCode, string? ErrorCode);

/// <summary>
/// Trim-safe, zero-reflection classifier for extracting HTTP status code and provider error code
/// from S3/AWS SDK exceptions without coupling TransferEngine directly to AWSSDK assemblies.
/// </summary>
public interface IS3ErrorClassifier
{
    bool TryClassify(Exception ex, out S3ExceptionMetadata metadata);
}
