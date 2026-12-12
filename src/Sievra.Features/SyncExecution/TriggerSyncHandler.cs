using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncExecution;

public sealed class TriggerSyncHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneDaemonService daemonService,
    ISyncOrchestrator syncOrchestrator,
    IDaemonLogBuffer logBuffer)
    : IRequestHandler<TriggerSyncCommand, Result>,
      IRequestHandler<TriggerSyncAllCommand, Result<int>>
{
    public async Task<Result> HandleAsync(TriggerSyncCommand request, CancellationToken ct = default)
    {
        if (!daemonService.IsRunning)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                daemonService.StartupError ?? "rclone rcd daemon is offline. Start the daemon before syncing.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        if (!pair.IsEnabled)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Sync pair '{pair.Name}' is disabled. Enable it before triggering sync.");
        }

        if (pair.IsPaused)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Sync pair '{pair.Name}' is paused. Resume it before triggering sync.");
        }

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Queued manual sync for [{pair.Name}] (forceResync={request.ForceResync}).");

        return await syncOrchestrator.EnqueueAsync(pair.Id, request.ForceResync, ct).ConfigureAwait(false);
    }

    public async Task<Result<int>> HandleAsync(TriggerSyncAllCommand request, CancellationToken ct = default)
    {
        if (!daemonService.IsRunning)
        {
            return Result<int>.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                daemonService.StartupError ?? "rclone rcd daemon is offline.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var activePairs = await db.SyncPairs
            .AsNoTracking()
            .Where(p => p.IsEnabled && !p.IsPaused)
            .Select(p => new { p.Id, p.Name, p.Direction, p.RequiresResync })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var enqueued = 0;
        foreach (var pair in activePairs)
        {
            if (syncOrchestrator.IsPairQueuedOrRunning(pair.Id))
            {
                logBuffer.Add(
                    SievraConstants.LogLevels.Info,
                    $"Skipped [{pair.Name}] in Sync All: already queued or syncing.");
                continue;
            }

            if (string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase)
                && pair.RequiresResync)
            {
                logBuffer.Add(
                    SievraConstants.LogLevels.Warn,
                    $"Skipped [{pair.Name}] in Sync All: manual --resync confirmation required.");
                continue;
            }

            var res = await syncOrchestrator.EnqueueAsync(pair.Id, forceResync: false, ct).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                enqueued++;
            }
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Queued Sync All ({enqueued} active sync pair(s)).");
        return Result<int>.Success(enqueued);
    }
}
