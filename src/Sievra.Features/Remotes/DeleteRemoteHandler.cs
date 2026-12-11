using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class DeleteRemoteHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneDaemonService daemonService,
    IRcloneRcClient rcClient,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<DeleteRemoteCommand, Result>
{
    public async Task<Result> HandleAsync(DeleteRemoteCommand request, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remote = await db.StorageRemotes
            .FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result.Failure(SievraConstants.ErrorCodes.NotFound, "Destination remote not found.");
        }

        // Guard: NEVER allow deleting a remote that is still referenced by active SyncPairs,
        // and NEVER call /config/delete before checking this guard.
        var activePairCount = await db.SyncPairs
            .AsNoTracking()
            .CountAsync(p => p.StorageRemoteId == remote.Id, ct)
            .ConfigureAwait(false);

        if (activePairCount > 0)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.RemoteInUse,
                $"Cannot delete '{remote.DisplayName}' while {activePairCount} sync pair(s) still reference it. Delete those sync pairs first.");
        }

        // Local / USB remotes address direct filesystem paths without an rclone.conf section.
        var isLocalProvider = string.Equals(remote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase);

        if (!isLocalProvider)
        {
            var deleteConfigResult = await rcClient.DeleteConfigAsync(remote.RcloneRemoteName, ct).ConfigureAwait(false);
            if (deleteConfigResult.IsFailure
                && deleteConfigResult.Error!.Code != SievraConstants.ErrorCodes.DaemonOffline)
            {
                return deleteConfigResult;
            }

            if (!string.IsNullOrWhiteSpace(remote.BaseRcloneRemoteName))
            {
                await rcClient.DeleteConfigAsync(remote.BaseRcloneRemoteName, ct).ConfigureAwait(false);
            }
        }
        else if (daemonService.IsRunning && !string.IsNullOrWhiteSpace(remote.BaseRcloneRemoteName))
        {
            await rcClient.DeleteConfigAsync(remote.BaseRcloneRemoteName, ct).ConfigureAwait(false);
        }

        db.StorageRemotes.Remove(remote);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Deleted destination remote '{remote.DisplayName}' ({remote.RcloneRemoteName}).");
        stateNotifier.NotifyStateChanged();
        return Result.Success();
    }
}
