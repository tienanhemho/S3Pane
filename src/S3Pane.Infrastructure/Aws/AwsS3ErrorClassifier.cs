using Amazon.Runtime;
using S3Pane.Core.Abstractions;

namespace S3Pane.Infrastructure.Aws;

public sealed class AwsS3ErrorClassifier : IS3ErrorClassifier
{
    public bool TryClassify(Exception ex, out S3ExceptionMetadata metadata)
    {
        if (ex is AmazonServiceException awsEx)
        {
            metadata = new S3ExceptionMetadata(awsEx.StatusCode, awsEx.ErrorCode);
            return true;
        }

        metadata = default;
        return false;
    }
}
