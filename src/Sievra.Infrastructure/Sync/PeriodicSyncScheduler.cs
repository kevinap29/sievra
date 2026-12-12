using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Shared.Kernel.Abstractions;

namespace Sievra.Infrastructure.Sync;

public interface IPeriodicSyncScheduler : IDisposable, IAsyncDisposable
{
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

public sealed class PeriodicSyncScheduler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    ISyncOrchestrator syncOrchestrator,
    IRcloneDaemonService daemonService,
    IDaemonLogBuffer logBuffer,
    ISystemClock clock,
    ILogger<PeriodicSyncScheduler> logger) : IPeriodicSyncScheduler
{
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_loopTask is not null && !_loopTask.IsCompleted)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        _cts?.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!daemonService.IsRunning)
                {
                    continue;
                }

                await CheckAndEnqueueDuePairsAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
    }

    private async Task CheckAndEnqueueDuePairsAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var candidates = await db.SyncPairs
                .AsNoTracking()
                .Where(p => p.IsEnabled && !p.IsPaused && p.SyncIntervalMinutes > 0)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var now = clock.UtcNow;
            foreach (var pair in candidates)
            {
                if (pair.LastStatus == SievraConstants.SyncPairStatuses.Syncing
                    || syncOrchestrator.IsPairActivelySyncing(pair.Id)
                    || syncOrchestrator.IsPairQueuedOrRunning(pair.Id))
                {
                    continue;
                }

                // Never auto-run bisync --resync without user confirmation
                if (pair.RequiresResync
                    && string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isDue = !pair.LastSyncedUtc.HasValue
                    || (now - pair.LastSyncedUtc.Value).TotalMinutes >= pair.SyncIntervalMinutes;

                if (isDue)
                {
                    logBuffer.Add(
                        SievraConstants.LogLevels.Info,
                        $"Periodic sync scheduler triggered [{pair.Name}] (interval {pair.SyncIntervalMinutes}m).");
                    await syncOrchestrator.EnqueueAsync(pair.Id, forceResync: false, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error in PeriodicSyncScheduler tick.");
        }
    }
}
