using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncPairs;

public sealed class TogglePauseSyncPairHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<TogglePauseSyncPairCommand, Result<SyncPairDto>>
{
    public async Task<Result<SyncPairDto>> HandleAsync(
        TogglePauseSyncPairCommand request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .Include(p => p.StorageRemote)
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.Id, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        pair.IsPaused = !pair.IsPaused;
        if (pair.IsPaused)
        {
            pair.LastStatus = SievraConstants.SyncPairStatuses.Paused;
        }
        else if (pair.RequiresResync && pair.Direction == SievraConstants.SyncDirections.Bisync)
        {
            pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
        }
        else
        {
            pair.LastStatus = pair.LastSyncedUtc.HasValue
                ? SievraConstants.SyncPairStatuses.Synced
                : SievraConstants.SyncPairStatuses.Pending;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (pair.IsPaused)
        {
            await syncOrchestrator.StopPairJobAsync(pair.Id, ct).ConfigureAwait(false);
        }

        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            pair.IsPaused ? $"Paused sync pair '{pair.Name}'." : $"Resumed sync pair '{pair.Name}'.");
        stateNotifier.NotifyStateChanged();

        return Result<SyncPairDto>.Success(SyncPairMappingHelpers.ToDto(pair, filterCompiler));
    }
}
