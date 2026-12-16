using Microsoft.Extensions.DependencyInjection;
using S3Pane.Core.Abstractions;

namespace S3Pane.TransferEngine;

public static class TransferEngineServiceCollectionExtensions
{
    public static IServiceCollection AddS3PaneTransferEngine(this IServiceCollection services)
    {
        services.AddSingleton<IBandwidthThrottler, BandwidthThrottler>();
        services.AddSingleton<ICrossAccountStreamCopier, CrossAccountStreamCopier>();
        services.AddSingleton<ITransferQueueService, TransferQueueService>();
        services.AddSingleton<ISyncEngine, SyncEngine>();
        return services;
    }
}
