namespace S3Pane.Core.Utilities;

public readonly record struct ParsedS3CliUri(
    bool IsS3,
    string AccountAlias,
    string BucketName,
    string KeyOrPrefix,
    string LocalPath);

public static class S3CliUriParser
{
    public static ParsedS3CliUri Parse(string input)
    {
        var trimmed = input.Trim();
        if (!trimmed.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
        {
            return new ParsedS3CliUri(false, string.Empty, string.Empty, string.Empty, Path.GetFullPath(trimmed));
        }

        var body = trimmed["s3://".Length..].TrimStart('/');
        var parts = body.Split('/', 3);
        var alias = parts.Length >= 1 ? parts[0].Trim() : string.Empty;
        var bucket = parts.Length >= 2 ? parts[1].Trim() : string.Empty;
        var key = parts.Length >= 3 ? parts[2].TrimStart('/') : string.Empty;

        return new ParsedS3CliUri(true, alias, bucket, key, string.Empty);
    }
}
