using System.Collections.Concurrent;
using System.Net;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Infrastructure.Local;

namespace S3Pane.Infrastructure.S3;

public sealed class MultiAccountConnectionPool(
    ICredentialVault vault,
    IActivityLogger logger,
    IBandwidthThrottler? settingsProvider = null,
    IMfaCodeProvider? mfaCodeProvider = null) : IMultiAccountConnectionPool
{
    private readonly ConcurrentDictionary<Guid, IS3AccountSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, AccountConnectionState> _states = new();

    public event EventHandler<AccountSessionStateChangedEventArgs>? SessionStateChanged;

    public async Task<IS3AccountSession> ConnectAsync(AccountProfile profile, CancellationToken ct = default)
    {
        if (_sessions.TryRemove(profile.Id, out var previous))
        {
            await previous.DisposeAsync();
        }

        UpdateState(profile.Id, AccountConnectionState.Connecting);

        try
        {
            IS3AccountSession session;
            if (profile.IsLocalFileSystem)
            {
                session = new LocalFileSystemSession(profile, logger);
                await session.TestConnectionAsync(ct);
            }
            else
            {
                var secrets = DecryptSecrets(profile);
                var proxy = BuildWebProxy();
                session = new AwsS3AccountSession(profile, secrets, logger, proxy, mfaCodeProvider);
                // Execute off UI synchronization context so synchronous STS MFA callback can safely show UI dialog
                await Task.Run(() => session.TestConnectionAsync(ct), ct);
            }

            _sessions[profile.Id] = session;
            UpdateState(profile.Id, AccountConnectionState.Connected);
            return session;
        }
        catch (Exception ex)
        {
            UpdateState(profile.Id, AccountConnectionState.Faulted, ex.Message);
            throw;
        }
    }

    public async Task DisconnectAsync(Guid accountId, CancellationToken ct = default)
    {
        if (_sessions.TryRemove(accountId, out var session))
        {
            var name = session.Profile.DisplayName;
            await session.DisposeAsync();
            logger.LogInfo(accountId, name, "Disconnect", "Disconnected account session.");
        }

        UpdateState(accountId, AccountConnectionState.Disconnected);
    }

    public async Task TestProfileAsync(AccountProfile profile, AccountSecrets secrets, CancellationToken ct = default)
    {
        if (profile.IsLocalFileSystem)
        {
            await using var localSession = new LocalFileSystemSession(profile, logger);
            await localSession.TestConnectionAsync(ct);
            return;
        }

        await using var tempSession = new AwsS3AccountSession(profile, secrets, logger, BuildWebProxy(), mfaCodeProvider);
        await Task.Run(() => tempSession.TestConnectionAsync(ct), ct);
    }

    private IWebProxy? BuildWebProxy() =>
        Aws.AwsCredentialFactory.BuildWebProxy(settingsProvider, vault);

    public IS3AccountSession? GetSession(Guid accountId) =>
        _sessions.TryGetValue(accountId, out var session) ? session : null;

    public AccountConnectionState GetState(Guid accountId) =>
        _states.TryGetValue(accountId, out var state) ? state : AccountConnectionState.Disconnected;

    public IReadOnlyCollection<IS3AccountSession> GetActiveSessions() =>
        _sessions.Values.ToArray();

    private AccountSecrets DecryptSecrets(AccountProfile profile)
    {
        var secretKey = string.IsNullOrEmpty(profile.EncryptedSecretKey)
            ? string.Empty
            : vault.Unprotect(profile.EncryptedSecretKey);

        var sessionToken = string.IsNullOrEmpty(profile.EncryptedSessionToken)
            ? null
            : vault.Unprotect(profile.EncryptedSessionToken);

        return new AccountSecrets(profile.AccessKeyId, secretKey, sessionToken);
    }

    private void UpdateState(Guid accountId, AccountConnectionState state, string? errorMessage = null)
    {
        _states[accountId] = state;
        SessionStateChanged?.Invoke(this, new AccountSessionStateChangedEventArgs(accountId, state, errorMessage));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, session) in _sessions)
        {
            await session.DisposeAsync();
        }

        _sessions.Clear();
        _states.Clear();
    }
}
