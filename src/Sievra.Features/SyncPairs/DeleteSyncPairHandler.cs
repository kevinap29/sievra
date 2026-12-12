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

public sealed class DeleteSyncPairHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IDirtyPathTracker dirtyPathTracker,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<DeleteSyncPairCommand, Result>
{
    public async Task<Result> HandleAsync(DeleteSyncPairCommand request, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .FirstOrDefaultAsync(p => p.Id == request.Id, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        watcherCoordinator.RemoveWatcher(pair.Id);

        db.SyncPairs.Remove(pair);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        await syncOrchestrator.StopPairJobAsync(pair.Id, ct).ConfigureAwait(false);
        dirtyPathTracker.ClearPair(pair.Id);
        filterCompiler.DeleteFilterFileIfExists(pair.Id);
        filterCompiler.InvalidatePathCache(pair.LocalPath);

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Deleted sync pair '{pair.Name}' ({pair.LocalPath}).");
        stateNotifier.NotifyStateChanged();
        return Result.Success();
    }
}
