using Microsoft.Extensions.DependencyInjection;
using S3Desk.Core.Abstractions;

namespace S3Desk.TransferEngine;

public static class TransferEngineServiceCollectionExtensions
{
    public static IServiceCollection AddS3DeskTransferEngine(this IServiceCollection services)
    {
        services.AddSingleton<IBandwidthThrottler, BandwidthThrottler>();
        services.AddSingleton<ICrossAccountStreamCopier, CrossAccountStreamCopier>();
        services.AddSingleton<ITransferQueueService, TransferQueueService>();
        services.AddSingleton<ISyncEngine, SyncEngine>();
        return services;
    }
}
