using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;

namespace Sievra.Infrastructure.Sync;

public interface ISievraRuntimeBootstrapper : IDisposable, IAsyncDisposable
{
    bool IsInitialized { get; }
    Task StartAsync(CancellationToken ct = default);
    Task ShutdownAsync(CancellationToken ct = default);
}

public sealed class SievraRuntimeBootstrapper(
    IDatabaseInitializer databaseInitializer,
    IRcloneDaemonService daemonService,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IPeriodicSyncScheduler periodicSyncScheduler,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ILogger<SievraRuntimeBootstrapper> logger) : ISievraRuntimeBootstrapper
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _isInitialized;

    public bool IsInitialized => _isInitialized;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_isInitialized)
            {
                return;
            }

            await databaseInitializer.InitializeAsync(ct).ConfigureAwait(false);
            logBuffer.Add(SievraConstants.LogLevels.Info, "SQLite database initialized (WAL mode, user_version verified).");

            // Start rclone sidecar gracefully — app stays usable even if rclone.exe is missing
            var startResult = await daemonService.StartAsync(ct).ConfigureAwait(false);
            if (startResult.IsFailure)
            {
                logger.LogWarning("rclone sidecar did not start during bootstrap: {Error}", startResult.Error!.Message);
            }

            await syncOrchestrator.StartAsync(ct).ConfigureAwait(false);
            await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);
            await periodicSyncScheduler.StartAsync(ct).ConfigureAwait(false);

            _isInitialized = true;
            stateNotifier.NotifyStateChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await periodicSyncScheduler.StopAsync(ct).ConfigureAwait(false);
            await watcherCoordinator.DisposeAsync().ConfigureAwait(false);
            await syncOrchestrator.StopAsync(ct).ConfigureAwait(false);
            await daemonService.StopAsync(ct).ConfigureAwait(false);
            _isInitialized = false;
            stateNotifier.NotifyStateChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        periodicSyncScheduler.Dispose();
        watcherCoordinator.Dispose();
        syncOrchestrator.Dispose();
        daemonService.Dispose();
        _isInitialized = false;
        _gate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }
}
