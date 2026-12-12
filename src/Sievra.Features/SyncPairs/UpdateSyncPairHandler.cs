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

public sealed class UpdateSyncPairHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<UpdateSyncPairCommand, Result<SyncPairDto>>
{
    public async Task<Result<SyncPairDto>> HandleAsync(
        UpdateSyncPairCommand request,
        CancellationToken ct = default)
    {
        if (!SievraConstants.SyncDirections.All.Contains(request.Direction))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid sync direction '{request.Direction}'.");
        }

        if (!SievraConstants.ConflictPolicies.All.Contains(request.ConflictPolicy))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid conflict policy '{request.ConflictPolicy}'.");
        }

        if (!SievraConstants.ResyncModes.All.Contains(request.InitialResyncMode))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid resync mode '{request.InitialResyncMode}'.");
        }

        if (request.SyncIntervalMinutes < 0)
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Sync interval minutes cannot be negative.");
        }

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

        var normalizedDirection = request.Direction.ToLowerInvariant();
        var wasBisync = string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase);
        var isBisync = normalizedDirection == SievraConstants.SyncDirections.Bisync;
        var switchedToBisync = !wasBisync && isBisync;
        var switchedFromBisync = wasBisync && !isBisync;

        pair.Direction = normalizedDirection;
        pair.ConflictPolicy = request.ConflictPolicy.ToLowerInvariant();
        pair.SyncIntervalMinutes = request.SyncIntervalMinutes;
        pair.InitialResyncMode = request.InitialResyncMode.ToLowerInvariant();

        if (switchedToBisync)
        {
            pair.RequiresResync = true;
            if (!pair.IsPaused && pair.LastStatus != SievraConstants.SyncPairStatuses.Syncing)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
            }
        }
        else if (switchedFromBisync)
        {
            pair.RequiresResync = false;
            if (!pair.IsPaused && pair.LastStatus == SievraConstants.SyncPairStatuses.ResyncRequired)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.Pending;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);
        stateNotifier.NotifyStateChanged();

        return Result<SyncPairDto>.Success(SyncPairMappingHelpers.ToDto(pair, filterCompiler));
    }
}
