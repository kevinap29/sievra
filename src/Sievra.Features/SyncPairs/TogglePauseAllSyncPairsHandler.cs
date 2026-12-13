using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncPairs;

public sealed class TogglePauseAllSyncPairsHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<TogglePauseAllSyncPairsCommand, Result<int>>
{
    public async Task<Result<int>> HandleAsync(
        TogglePauseAllSyncPairsCommand request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pairsToUpdate = await db.SyncPairs
            .Where(p => p.IsEnabled && p.IsPaused != request.PauseAll)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (pairsToUpdate.Count == 0)
        {
            return Result<int>.Success(0);
        }

        foreach (var pair in pairsToUpdate)
        {
            pair.IsPaused = request.PauseAll;
            if (request.PauseAll)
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
                pair.LastStatus = pair.LastSyncedUtc.HasValue
                    ? SievraConstants.SyncPairStatuses.Synced
                    : SievraConstants.SyncPairStatuses.Pending;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        if (request.PauseAll)
        {
            foreach (var pair in pairsToUpdate)
            {
                await syncOrchestrator.StopPairJobAsync(pair.Id, ct).ConfigureAwait(false);
            }
        }

        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            request.PauseAll
                ? $"Paused {pairsToUpdate.Count} sync pair(s)."
                : $"Resumed {pairsToUpdate.Count} sync pair(s).");
        stateNotifier.NotifyStateChanged();

        return Result<int>.Success(pairsToUpdate.Count);
    }
}
