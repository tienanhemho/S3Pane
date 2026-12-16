namespace S3Pane.Core.Models;

public sealed record CloudFrontDistributionSummary(
    string Id,
    string DomainName,
    string Status,
    bool Enabled,
    string Comment,
    IReadOnlyList<string> Origins,
    IReadOnlyList<string> Aliases,
    string DefaultRootObject,
    DateTimeOffset? LastModifiedUtc,
    string PriceClass);

public sealed record CreateCloudFrontDistributionRequest
{
    public required string OriginDomainName { get; init; }
    public string Comment { get; init; } = string.Empty;
    public string DefaultRootObject { get; init; } = "index.html";
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string? AcmCertificateArn { get; init; }
    public bool Enabled { get; init; } = true;
    public bool RedirectHttpToHttps { get; init; } = true;
    public string? OriginAccessControlId { get; init; }
}

public sealed record CloudFrontInvalidationSummary(
    string Id,
    string Status,
    DateTimeOffset? CreateTimeUtc,
    IReadOnlyList<string> Paths);

public sealed record IamUserSummary(
    string UserName,
    string UserId,
    string Arn,
    string Path,
    DateTimeOffset? CreateDateUtc);

public sealed record IamAccessKeySummary(
    string AccessKeyId,
    string UserName,
    string Status,
    DateTimeOffset? CreateDateUtc);

public sealed record IamCreatedAccessKey(
    string UserName,
    string AccessKeyId,
    string SecretAccessKey);

public sealed record IamGroupSummary(
    string GroupName,
    string GroupId,
    string Arn,
    DateTimeOffset? CreateDateUtc);

public sealed record IamUserPolicyEntry(
    string PolicyName,
    string PolicyDocumentJson);

public enum BucketShareAccessLevel
{
    ReadOnly = 0,
    ReadWrite = 1,
    ReadWriteDelete = 2,
    FullBucketAdmin = 3
}

public sealed record BucketShareRequest
{
    public required string UserName { get; init; }
    public required string BucketName { get; init; }
    public string Prefix { get; init; } = string.Empty;
    public BucketShareAccessLevel AccessLevel { get; init; } = BucketShareAccessLevel.ReadOnly;
}

public sealed record BucketShareResult(
    string UserName,
    string PolicyName,
    string AccessKeyId,
    string SecretAccessKey,
    string BucketName,
    string Prefix,
    BucketShareAccessLevel AccessLevel,
    string PolicyJson);
