using Microsoft.Extensions.DependencyInjection;
using S3Desk.Core.Abstractions;
using S3Desk.Infrastructure.Aws;
using S3Desk.Infrastructure.Logging;
using S3Desk.Infrastructure.Persistence;
using S3Desk.Infrastructure.S3;
using S3Desk.Infrastructure.Security;
using S3Desk.Infrastructure.Storage;

namespace S3Desk.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddS3DeskInfrastructure(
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
        services.AddSingleton<S3Desk.Core.Utilities.SharedObjectCache>();
        return services;
    }
}
