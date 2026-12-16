using System.Net;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;

namespace S3Desk.Infrastructure.Aws;

public static class AwsCredentialFactory
{
    public static void EnsureAwsNativeAccount(AccountProfile account, string awsServiceName)
    {
        if (account.ProviderType != StorageProviderType.AwsS3)
        {
            throw new InvalidOperationException(
                $"{awsServiceName} is only available for native Amazon AWS S3 accounts. Account '{account.DisplayName}' uses provider '{account.ProviderType}' — refusing to send non-AWS credentials to AWS endpoints.");
        }

        if (account.AuthMode == AccountAuthMode.Anonymous)
        {
            throw new InvalidOperationException(
                $"{awsServiceName} requires authenticated AWS credentials and cannot be used with Anonymous accounts ('{account.DisplayName}').");
        }
    }

    public static AWSCredentials ResolveCredentials(
        AccountProfile profile,
        ICredentialVault vault,
        IMfaCodeProvider? mfaCodeProvider = null,
        IWebProxy? webProxy = null)
    {
        var secretKey = string.IsNullOrEmpty(profile.EncryptedSecretKey)
            ? string.Empty
            : vault.Unprotect(profile.EncryptedSecretKey);

        var sessionToken = string.IsNullOrEmpty(profile.EncryptedSessionToken)
            ? null
            : vault.Unprotect(profile.EncryptedSessionToken);

        return ResolveCredentials(
            profile,
            new AccountSecrets(profile.AccessKeyId, secretKey, sessionToken),
            mfaCodeProvider,
            webProxy);
    }

    public static AWSCredentials ResolveCredentials(
        AccountProfile profile,
        AccountSecrets secrets,
        IMfaCodeProvider? mfaCodeProvider = null,
        IWebProxy? webProxy = null)
    {
        return profile.AuthMode switch
        {
            AccountAuthMode.Anonymous => new AnonymousAWSCredentials(),
            AccountAuthMode.AwsProfile => ResolveAwsProfileCredentials(profile, profile.AwsProfileName, mfaCodeProvider, webProxy),
            AccountAuthMode.AwsSso => ResolveAwsSsoCredentials(profile, profile.AwsProfileName, mfaCodeProvider, webProxy),
            AccountAuthMode.Ec2InstanceMetadata => new InstanceProfileAWSCredentials(),
            AccountAuthMode.AssumeRole => ResolveAssumeRole(profile, secrets, mfaCodeProvider, webProxy),
            AccountAuthMode.AccessKey when !string.IsNullOrWhiteSpace(secrets.SessionToken) =>
                new SessionAWSCredentials(secrets.AccessKeyId, secrets.SecretAccessKey, secrets.SessionToken),
            _ => new BasicAWSCredentials(secrets.AccessKeyId, secrets.SecretAccessKey)
        };
    }

    public static bool TryBuildProxyUri(
        ProxyProtocol protocol,
        string? rawHost,
        int port,
        out Uri? proxyUri,
        out string? errorMessage)
    {
        proxyUri = null;
        errorMessage = null;

        var host = (rawHost ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            errorMessage = "Proxy host is required when proxy is enabled.";
            return false;
        }

        // Strip accidental scheme prefix if user pasted "http://proxy.corp:8080" or "socks5://127.0.0.1"
        if (host.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(host, UriKind.Absolute, out var parsedInput) && !string.IsNullOrWhiteSpace(parsedInput.Host))
            {
                host = parsedInput.Host;
            }
            else
            {
                errorMessage = $"Invalid proxy host '{rawHost}'. Enter a hostname or IP address without extra path/whitespace.";
                return false;
            }
        }

        host = host.TrimEnd('/');
        if (host.Any(char.IsWhiteSpace) || host.Contains('/'))
        {
            errorMessage = $"Invalid proxy host '{rawHost}'. Enter only the hostname or IP address.";
            return false;
        }

        // Bracket unbracketed IPv6 literal addresses (e.g. ::1 -> [::1])
        if (IPAddress.TryParse(host, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
            !host.StartsWith('['))
        {
            host = $"[{host}]";
        }

        var scheme = protocol == ProxyProtocol.Socks5 ? "socks5" : "http";
        var clampedPort = Math.Clamp(port, 1, 65535);
        if (!Uri.TryCreate($"{scheme}://{host}:{clampedPort}", UriKind.Absolute, out var built))
        {
            errorMessage = $"Could not construct a valid proxy URI from host '{rawHost}' and port {clampedPort}.";
            return false;
        }

        proxyUri = built;
        return true;
    }

    public static IWebProxy? BuildWebProxy(IBandwidthThrottler? settingsProvider, ICredentialVault vault)
    {
        var settings = settingsProvider?.CurrentSettings;
        if (settings is null || !settings.ProxyEnabled || string.IsNullOrWhiteSpace(settings.ProxyHost))
        {
            return null;
        }

        if (!TryBuildProxyUri(settings.ProxyProtocol, settings.ProxyHost, settings.ProxyPort, out var uri, out var error) || uri is null)
        {
            throw new InvalidOperationException(error ?? "Invalid proxy configuration.");
        }

        var proxy = new WebProxy(uri);
        if (!string.IsNullOrWhiteSpace(settings.ProxyUsername))
        {
            var password = string.IsNullOrEmpty(settings.EncryptedProxyPassword)
                ? string.Empty
                : vault.Unprotect(settings.EncryptedProxyPassword);
            proxy.Credentials = new NetworkCredential(settings.ProxyUsername.Trim(), password);
        }

        return proxy;
    }

    private static AWSCredentials ResolveAssumeRole(
        AccountProfile profile,
        AccountSecrets secrets,
        IMfaCodeProvider? mfaCodeProvider,
        IWebProxy? webProxy)
    {
        if (string.IsNullOrWhiteSpace(profile.RoleArn))
        {
            throw new InvalidOperationException("Role ARN is required for STS AssumeRole authentication.");
        }

        AWSCredentials source = !string.IsNullOrWhiteSpace(profile.AwsProfileName) && string.IsNullOrWhiteSpace(secrets.AccessKeyId)
            ? ResolveAwsProfileCredentials(profile, profile.AwsProfileName, mfaCodeProvider, webProxy)
            : !string.IsNullOrWhiteSpace(secrets.SessionToken)
                ? new SessionAWSCredentials(secrets.AccessKeyId, secrets.SecretAccessKey, secrets.SessionToken)
                : new BasicAWSCredentials(secrets.AccessKeyId, secrets.SecretAccessKey);

        var sessionName = string.IsNullOrWhiteSpace(profile.SessionName) ? "S3DeskSession" : profile.SessionName.Trim();
        var options = new AssumeRoleAWSCredentialsOptions();

        if (!string.IsNullOrWhiteSpace(profile.ExternalId))
        {
            options.ExternalId = profile.ExternalId.Trim();
        }

        if (webProxy is not null)
        {
            options.ProxySettings = webProxy;
        }

        if (!string.IsNullOrWhiteSpace(profile.MfaSerialNumber))
        {
            var serial = profile.MfaSerialNumber.Trim();
            options.MfaSerialNumber = serial;
            options.MfaTokenCodeCallback = CreateMfaCallback(profile, serial, mfaCodeProvider);
        }

        return new AssumeRoleAWSCredentials(source, profile.RoleArn.Trim(), sessionName, options);
    }

    private static AWSCredentials ResolveAwsSsoCredentials(
        AccountProfile profile,
        string profileName,
        IMfaCodeProvider? mfaCodeProvider,
        IWebProxy? webProxy)
    {
        var name = string.IsNullOrWhiteSpace(profileName) ? "default" : profileName.Trim();
        try
        {
            return ResolveAwsProfileCredentials(profile, name, mfaCodeProvider, webProxy);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"AWS IAM Identity Center (SSO) profile '{name}' could not be resolved directly ({ex.Message}). " +
                "Run 'aws sso login' and export temporary credentials into ~/.aws/credentials or configure this account with AWS Profile / AccessKey + SessionToken / AssumeRole.",
                ex);
        }
    }

    private static AWSCredentials ResolveAwsProfileCredentials(
        AccountProfile profile,
        string profileName,
        IMfaCodeProvider? mfaCodeProvider,
        IWebProxy? webProxy)
    {
        var name = string.IsNullOrWhiteSpace(profileName) ? "default" : profileName.Trim();
        var chain = new CredentialProfileStoreChain();
        if (chain.TryGetAWSCredentials(name, out var creds))
        {
            // Wire interactive MFA callback + configured WebProxy onto AssumeRole profiles defined in ~/.aws/config
            if (creds is AssumeRoleAWSCredentials assumeCreds && assumeCreds.Options is not null)
            {
                if (webProxy is not null)
                {
                    assumeCreds.Options.ProxySettings = webProxy;
                }

                if (!string.IsNullOrWhiteSpace(assumeCreds.Options.MfaSerialNumber) &&
                    assumeCreds.Options.MfaTokenCodeCallback is null)
                {
                    assumeCreds.Options.MfaTokenCodeCallback =
                        CreateMfaCallback(profile, assumeCreds.Options.MfaSerialNumber, mfaCodeProvider);
                }
            }

            return creds;
        }

        throw new InvalidOperationException($"AWS profile '{name}' was not found in ~/.aws/credentials or ~/.aws/config.");
    }

    private static Func<string> CreateMfaCallback(
        AccountProfile profile,
        string mfaSerialNumber,
        IMfaCodeProvider? mfaCodeProvider) =>
        () =>
        {
            if (mfaCodeProvider is null)
            {
                throw new InvalidOperationException(
                    $"Account '{profile.DisplayName}' requires AWS STS MFA ({mfaSerialNumber}), but no interactive MFA code provider is configured.");
            }

            var code = mfaCodeProvider.RequestMfaTokenCode(profile, mfaSerialNumber);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new OperationCanceledException("AWS STS MFA authentication was cancelled by user.");
            }

            return code.Trim();
        };
}
