using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Disk;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Security;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;

namespace Sievra.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSievraInfrastructure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISystemClock, SystemClock>();
        services.TryAddSingleton<SqlitePragmaInterceptor>();
        services.TryAddSingleton<IDatabaseInitializer, DatabaseInitializer>();
        services.TryAddSingleton<IDpapiKeyStore, DpapiKeyStore>();
        services.TryAddSingleton<IGitignoreToRcloneCompiler, GitignoreToRcloneCompiler>();
        services.TryAddSingleton<IDaemonLogBuffer, DaemonLogBuffer>();
        services.TryAddSingleton<IDirtyPathTracker, DirtyPathTracker>();
        services.TryAddSingleton<IDaemonStateNotifier, DaemonStateNotifier>();
        services.TryAddSingleton<IDiskExplorerService, DiskExplorerService>();
        services.TryAddSingleton<IRcloneDaemonService, RcloneDaemonService>();
        services.TryAddSingleton<IRcloneOAuthService, RcloneOAuthService>();
        services.TryAddSingleton<ISyncOrchestrator, SyncQueueWorker>();
        services.TryAddSingleton<IFileWatcherCoordinator, FileWatcherCoordinator>();
        services.TryAddSingleton<IPeriodicSyncScheduler, PeriodicSyncScheduler>();
        services.TryAddSingleton<ISievraRuntimeBootstrapper, SievraRuntimeBootstrapper>();

        services.AddHttpClient("SievraRcloneWatchdog", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false
        });

        services.AddHttpClient<IRcloneRcClient, RcloneRcClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false
        });

        return services;
    }
}
