using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Infrastructure.Sync;

public interface ISievraRuntimeBootstrapper : IDisposable, IAsyncDisposable
{
    bool IsInitialized { get; }
    Task StartAsync(CancellationToken ct = default);
    Task ShutdownAsync(CancellationToken ct = default);
}

public sealed class SievraRuntimeBootstrapper(
    IDatabaseInitializer databaseInitializer,
    IDbContextFactory<AppDbContext> dbContextFactory,
    ISystemClock clock,
    IRcloneDaemonService daemonService,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IPeriodicSyncScheduler periodicSyncScheduler,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ILogger<SievraRuntimeBootstrapper> logger,
    AppPaths? appPaths = null) : ISievraRuntimeBootstrapper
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

            await RecoverInterruptedSyncStateAsync(ct).ConfigureAwait(false);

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

    private async Task RecoverInterruptedSyncStateAsync(CancellationToken ct)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var stuckPairs = await db.SyncPairs
            .Where(p => p.LastStatus == SievraConstants.SyncPairStatuses.Syncing)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var pair in stuckPairs)
        {
            if (pair.IsPaused)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.Paused;
            }
            else if (pair.RequiresResync
                && string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
            }
            else
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.Error;
            }

            pair.LastError = "Previous sync was interrupted by an unexpected shutdown.";
        }

        var incompleteLogs = await db.SyncLogs
            .Where(l => l.FinishedUtc == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var now = clock.UtcNow;
        foreach (var log in incompleteLogs)
        {
            log.FinishedUtc = now;
            log.Status = SievraConstants.SyncLogStatuses.Failed;
            log.Message = "Interrupted by unexpected application shutdown.";
        }

        if (stuckPairs.Count > 0 || incompleteLogs.Count > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var summary = $"Recovered {stuckPairs.Count} interrupted sync pair(s) and {incompleteLogs.Count} incomplete sync log(s) from a previous shutdown.";
            logger.LogWarning("{RecoverySummary}", summary);
            logBuffer.Add(SievraConstants.LogLevels.Warn, summary);
        }

        CleanupStaleBisyncLockFiles(appPaths?.BisyncWorkDir, logger, logBuffer);
    }

    public static int CleanupStaleBisyncLockFiles(
        string? bisyncWorkDir,
        ILogger logger,
        IDaemonLogBuffer logBuffer,
        Func<string, FileAttributes>? getAttributes = null)
    {
        if (string.IsNullOrWhiteSpace(bisyncWorkDir) || !Directory.Exists(bisyncWorkDir))
        {
            return 0;
        }

        string[] lockFiles;
        try
        {
            lockFiles = Directory.GetFiles(bisyncWorkDir, "*.lck", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not scan bisync workdir '{WorkDir}' for stale lock files.", bisyncWorkDir);
            return 0;
        }

        var readAttributes = getAttributes ?? File.GetAttributes;
        var removedCount = 0;
        foreach (var lockFile in lockFiles)
        {
            try
            {
                var attrs = readAttributes(lockFile);
                if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
                {
                    continue;
                }

                File.Delete(lockFile);
                removedCount++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove stale bisync lock file '{LockFile}'.", Path.GetFileName(lockFile));
            }
        }

        if (removedCount > 0)
        {
            var summary = $"Removed {removedCount} stale bisync lock file(s) from a previous interrupted run.";
            logger.LogWarning("{LockCleanupSummary}", summary);
            logBuffer.Add(SievraConstants.LogLevels.Warn, summary);
        }

        return removedCount;
    }
}
