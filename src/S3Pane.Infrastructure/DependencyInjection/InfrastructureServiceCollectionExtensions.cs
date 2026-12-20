using Microsoft.Extensions.DependencyInjection;
using S3Pane.Core.Abstractions;
using S3Pane.Infrastructure.Aws;
using S3Pane.Infrastructure.Logging;
using S3Pane.Infrastructure.Persistence;
using S3Pane.Infrastructure.Platform;
using S3Pane.Infrastructure.S3;
using S3Pane.Infrastructure.Security;
using S3Pane.Infrastructure.Storage;

namespace S3Pane.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddS3PaneInfrastructure(
        this IServiceCollection services,
        string? databasePath = null,
        string? appDataDirectory = null)
    {
        services.AddSingleton<ICredentialVault>(_ => new CredentialVault(appDataDirectory));
        services.AddSingleton<IActivityLogger, ActivityLogger>();
        services.AddSingleton<IAccountRepository>(_ => new SqliteAccountRepository(databasePath));
        services.AddSingleton(_ => new SqliteTransferAndSettingsRepository(databasePath));
        services.AddSingleton<ITransferRepository>(sp => sp.GetRequiredService<SqliteTransferAndSettingsRepository>());
        services.AddSingleton<ISettingsRepository>(sp => sp.GetRequiredService<SqliteTransferAndSettingsRepository>());
        services.AddSingleton<IMultiAccountConnectionPool, MultiAccountConnectionPool>();
        services.AddSingleton<ICloudFrontService, AwsCloudFrontService>();
        services.AddSingleton<IIamService, AwsIamService>();
        services.AddSingleton<ISecureTempFileManager>(sp =>
            new SecureTempFileManager(sp.GetRequiredService<IActivityLogger>(), appDataDirectory));
        services.AddSingleton<IThumbnailDiskStore>(_ => new ThumbnailDiskStore(appDataDirectory));
        services.AddSingleton<ICliTerminalLauncher>(_ => new CliTerminalLauncher(appDataDirectory: appDataDirectory));
        services.AddSingleton<IS3ErrorClassifier, AwsS3ErrorClassifier>();
        services.AddSingleton<S3Pane.Core.Utilities.SharedObjectCache>();
        return services;
    }
}
