using System.Diagnostics;
using Amazon;
using Amazon.IdentityManagement;
using Amazon.IdentityManagement.Model;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.Infrastructure.Aws;

public sealed class AwsIamService(
    ICredentialVault vault,
    IActivityLogger logger,
    IBandwidthThrottler? settingsProvider = null,
    IMfaCodeProvider? mfaCodeProvider = null) : IIamService
{
    public async Task<IReadOnlyList<IamUserSummary>> ListUsersAsync(AccountProfile account, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        var results = new List<IamUserSummary>();
        string? marker = null;

        try
        {
            do
            {
                var res = await client.ListUsersAsync(new ListUsersRequest { Marker = marker }, ct);
                foreach (var u in res.Users ?? [])
                {
                    results.Add(new IamUserSummary(
                        u.UserName ?? string.Empty,
                        u.UserId ?? string.Empty,
                        u.Arn ?? string.Empty,
                        u.Path ?? "/",
                        u.CreateDate is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null));
                }

                marker = res.IsTruncated == true ? res.Marker : null;
            }
            while (!string.IsNullOrEmpty(marker));

            logger.LogSuccess(account.Id, account.DisplayName, "IAM:ListUsers", $"Loaded {results.Count} IAM user(s).", durationMs: sw.ElapsedMilliseconds);
            return results.OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "IAM:ListUsers", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IamUserSummary> CreateUserAsync(AccountProfile account, string userName, string path = "/", CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            var res = await client.CreateUserAsync(new CreateUserRequest
            {
                UserName = userName.Trim(),
                Path = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim()
            }, ct);

            var u = res.User;
            logger.LogSuccess(account.Id, account.DisplayName, "IAM:CreateUser", $"Created IAM user '{u.UserName}'.", statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
            return new IamUserSummary(
                u.UserName ?? userName,
                u.UserId ?? string.Empty,
                u.Arn ?? string.Empty,
                u.Path ?? "/",
                u.CreateDate is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "IAM:CreateUser", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task DeleteUserAsync(AccountProfile account, string userName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        try
        {
            // Clean up non-key dependencies first (managed policies, inline policies, groups, login profile, MFA)
            // with full pagination so DeleteUser never destroys access keys only to fail on DeleteConflict!
            string? attachedMarker = null;
            do
            {
                var attached = await client.ListAttachedUserPoliciesAsync(
                    new ListAttachedUserPoliciesRequest { UserName = userName, Marker = attachedMarker }, ct);
                foreach (var p in attached.AttachedPolicies ?? [])
                {
                    if (!string.IsNullOrEmpty(p.PolicyArn))
                    {
                        await client.DetachUserPolicyAsync(
                            new DetachUserPolicyRequest { UserName = userName, PolicyArn = p.PolicyArn }, ct);
                    }
                }

                attachedMarker = attached.IsTruncated == true ? attached.Marker : null;
            }
            while (!string.IsNullOrEmpty(attachedMarker));

            string? policyMarker = null;
            do
            {
                var policies = await client.ListUserPoliciesAsync(
                    new ListUserPoliciesRequest { UserName = userName, Marker = policyMarker }, ct);
                foreach (var p in policies.PolicyNames ?? [])
                {
                    await client.DeleteUserPolicyAsync(new DeleteUserPolicyRequest { UserName = userName, PolicyName = p }, ct);
                }

                policyMarker = policies.IsTruncated == true ? policies.Marker : null;
            }
            while (!string.IsNullOrEmpty(policyMarker));

            string? groupMarker = null;
            do
            {
                var groups = await client.ListGroupsForUserAsync(
                    new ListGroupsForUserRequest { UserName = userName, Marker = groupMarker }, ct);
                foreach (var g in groups.Groups ?? [])
                {
                    await client.RemoveUserFromGroupAsync(
                        new RemoveUserFromGroupRequest { UserName = userName, GroupName = g.GroupName }, ct);
                }

                groupMarker = groups.IsTruncated == true ? groups.Marker : null;
            }
            while (!string.IsNullOrEmpty(groupMarker));

            // Remove Console Login Profile if one exists
            try
            {
                await client.DeleteLoginProfileAsync(new DeleteLoginProfileRequest { UserName = userName }, ct);
            }
            catch (NoSuchEntityException)
            {
                // User has no console login profile — ignore
            }

            // Deactivate MFA devices if present
            string? mfaMarker = null;
            do
            {
                var mfas = await client.ListMFADevicesAsync(
                    new ListMFADevicesRequest { UserName = userName, Marker = mfaMarker }, ct);
                foreach (var m in mfas.MFADevices ?? [])
                {
                    if (!string.IsNullOrEmpty(m.SerialNumber))
                    {
                        await client.DeactivateMFADeviceAsync(
                            new DeactivateMFADeviceRequest { UserName = userName, SerialNumber = m.SerialNumber }, ct);
                    }
                }

                mfaMarker = mfas.IsTruncated == true ? mfas.Marker : null;
            }
            while (!string.IsNullOrEmpty(mfaMarker));

            // Delete access keys last once other attachments are cleanly detached
            string? keyMarker = null;
            do
            {
                var keys = await client.ListAccessKeysAsync(
                    new ListAccessKeysRequest { UserName = userName, Marker = keyMarker }, ct);
                foreach (var k in keys.AccessKeyMetadata ?? [])
                {
                    await client.DeleteAccessKeyAsync(
                        new DeleteAccessKeyRequest { UserName = userName, AccessKeyId = k.AccessKeyId }, ct);
                }

                keyMarker = keys.IsTruncated == true ? keys.Marker : null;
            }
            while (!string.IsNullOrEmpty(keyMarker));

            var res = await client.DeleteUserAsync(new DeleteUserRequest { UserName = userName }, ct);
            logger.LogSuccess(account.Id, account.DisplayName, "IAM:DeleteUser", $"Deleted IAM user '{userName}'.", statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogError(account.Id, account.DisplayName, "IAM:DeleteUser", ex.Message, durationMs: sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<IamAccessKeySummary>> ListAccessKeysAsync(AccountProfile account, string userName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        var res = await client.ListAccessKeysAsync(new ListAccessKeysRequest { UserName = userName }, ct);
        return (res.AccessKeyMetadata ?? [])
            .Select(k => new IamAccessKeySummary(
                k.AccessKeyId ?? string.Empty,
                k.UserName ?? userName,
                k.Status?.Value ?? "Active",
                k.CreateDate is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null))
            .ToList();
    }

    public async Task<IamCreatedAccessKey> CreateAccessKeyAsync(AccountProfile account, string userName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var client = CreateClient(account);
        var res = await client.CreateAccessKeyAsync(new CreateAccessKeyRequest { UserName = userName }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:CreateAccessKey", $"Created access key '{res.AccessKey.AccessKeyId}' for '{userName}'.", statusCode: (int)res.HttpStatusCode, durationMs: sw.ElapsedMilliseconds);
        return new IamCreatedAccessKey(userName, res.AccessKey.AccessKeyId, res.AccessKey.SecretAccessKey);
    }

    public async Task SetAccessKeyStatusAsync(AccountProfile account, string userName, string accessKeyId, bool active, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.UpdateAccessKeyAsync(new UpdateAccessKeyRequest
        {
            UserName = userName,
            AccessKeyId = accessKeyId,
            Status = active ? StatusType.Active : StatusType.Inactive
        }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:UpdateAccessKey", $"Set key '{accessKeyId}' to {(active ? "Active" : "Inactive")}.");
    }

    public async Task DeleteAccessKeyAsync(AccountProfile account, string userName, string accessKeyId, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.DeleteAccessKeyAsync(new DeleteAccessKeyRequest { UserName = userName, AccessKeyId = accessKeyId }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:DeleteAccessKey", $"Deleted access key '{accessKeyId}' for '{userName}'.");
    }

    public async Task<IReadOnlyList<IamGroupSummary>> ListGroupsAsync(AccountProfile account, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        var results = new List<IamGroupSummary>();
        string? marker = null;

        do
        {
            var res = await client.ListGroupsAsync(new ListGroupsRequest { Marker = marker }, ct);
            foreach (var g in res.Groups ?? [])
            {
                results.Add(new IamGroupSummary(
                    g.GroupName ?? string.Empty,
                    g.GroupId ?? string.Empty,
                    g.Arn ?? string.Empty,
                    g.CreateDate is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null));
            }

            marker = res.IsTruncated == true ? res.Marker : null;
        }
        while (!string.IsNullOrEmpty(marker));

        return results.OrderBy(g => g.GroupName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IamGroupSummary> CreateGroupAsync(AccountProfile account, string groupName, string path = "/", CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        var res = await client.CreateGroupAsync(new CreateGroupRequest
        {
            GroupName = groupName.Trim(),
            Path = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim()
        }, ct);
        var g = res.Group;
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:CreateGroup", $"Created IAM group '{g.GroupName}'.");
        return new IamGroupSummary(g.GroupName, g.GroupId, g.Arn, DateTimeOffset.UtcNow);
    }

    public async Task DeleteGroupAsync(AccountProfile account, string groupName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.DeleteGroupAsync(new DeleteGroupRequest { GroupName = groupName }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:DeleteGroup", $"Deleted IAM group '{groupName}'.");
    }

    public async Task AddUserToGroupAsync(AccountProfile account, string userName, string groupName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.AddUserToGroupAsync(new AddUserToGroupRequest { UserName = userName, GroupName = groupName }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:AddUserToGroup", $"Added user '{userName}' to group '{groupName}'.");
    }

    public async Task<IReadOnlyList<string>> ListUserInlinePolicyNamesAsync(AccountProfile account, string userName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        var results = new List<string>();
        string? marker = null;
        do
        {
            var res = await client.ListUserPoliciesAsync(new ListUserPoliciesRequest { UserName = userName, Marker = marker }, ct);
            results.AddRange(res.PolicyNames ?? []);
            marker = res.IsTruncated == true ? res.Marker : null;
        }
        while (!string.IsNullOrEmpty(marker));

        return results;
    }

    public async Task<string> GetUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        var res = await client.GetUserPolicyAsync(new GetUserPolicyRequest { UserName = userName, PolicyName = policyName }, ct);
        return string.IsNullOrEmpty(res.PolicyDocument) ? string.Empty : Uri.UnescapeDataString(res.PolicyDocument);
    }

    public async Task PutUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, string policyJson, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.PutUserPolicyAsync(new PutUserPolicyRequest
        {
            UserName = userName,
            PolicyName = policyName.Trim(),
            PolicyDocument = policyJson
        }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:PutUserPolicy", $"Saved inline policy '{policyName}' on '{userName}'.");
    }

    public async Task DeleteUserInlinePolicyAsync(AccountProfile account, string userName, string policyName, CancellationToken ct = default)
    {
        using var client = CreateClient(account);
        await client.DeleteUserPolicyAsync(new DeleteUserPolicyRequest { UserName = userName, PolicyName = policyName }, ct);
        logger.LogSuccess(account.Id, account.DisplayName, "IAM:DeleteUserPolicy", $"Deleted inline policy '{policyName}' from '{userName}'.");
    }

    public async Task<BucketShareResult> ShareBucketWithNewSubUserAsync(
        AccountProfile account,
        BucketShareRequest request,
        CancellationToken ct = default)
    {
        var userName = request.UserName.Trim();
        var policyName = $"S3Pane-Share-{S3PathHelper.MakeSafeAlias(request.BucketName)}";
        var policyJson = IamPolicyBuilder.BuildScopedS3BucketPolicy(request.BucketName, request.Prefix, request.AccessLevel);

        await CreateUserAsync(account, userName, "/s3pane-shared/", ct);
        await PutUserInlinePolicyAsync(account, userName, policyName, policyJson, ct);
        var key = await CreateAccessKeyAsync(account, userName, ct);

        logger.LogSuccess(account.Id, account.DisplayName, "IAM:BucketShareWizard",
            $"Shared '{request.BucketName}/{request.Prefix}' ({request.AccessLevel}) with new sub-user '{userName}'.",
            bucket: request.BucketName, key: request.Prefix);

        return new BucketShareResult(
            userName,
            policyName,
            key.AccessKeyId,
            key.SecretAccessKey,
            request.BucketName,
            S3PathHelper.NormalizePrefix(request.Prefix),
            request.AccessLevel,
            policyJson);
    }

    private AmazonIdentityManagementServiceClient CreateClient(AccountProfile account)
    {
        AwsCredentialFactory.EnsureAwsNativeAccount(account, "AWS IAM");
        var proxy = AwsCredentialFactory.BuildWebProxy(settingsProvider, vault);
        var creds = AwsCredentialFactory.ResolveCredentials(account, vault, mfaCodeProvider, proxy);
        var config = new AmazonIdentityManagementServiceConfig
        {
            RegionEndpoint = RegionEndpoint.USEast1,
            DefaultAWSCredentials = creds
        };

        if (proxy is not null)
        {
            config.SetWebProxy(proxy);
        }

        return new AmazonIdentityManagementServiceClient(creds, config);
    }
}
