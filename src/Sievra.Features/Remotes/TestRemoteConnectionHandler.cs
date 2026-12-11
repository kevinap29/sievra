using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class TestRemoteConnectionHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneDaemonService daemonService,
    IRcloneRcClient rcClient,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ISystemClock clock)
    : IRequestHandler<TestRemoteConnectionCommand, Result<RemoteDto>>
{
    public async Task<Result<RemoteDto>> HandleAsync(
        TestRemoteConnectionCommand request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remote = await db.StorageRemotes
            .Include(r => r.SyncPairs)
            .FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Destination remote not found.");
        }

        var now = clock.UtcNow;

        // Handle Local / USB destination directly if rclone daemon is offline
        if (string.Equals(remote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
            && !daemonService.IsRunning)
        {
            var exists = !string.IsNullOrWhiteSpace(remote.HostDisplay) && Directory.Exists(remote.HostDisplay);
            if (!exists)
            {
                remote.Status = SievraConstants.RemoteStatuses.Disconnected;
                remote.LastError = $"Local/USB folder '{remote.HostDisplay}' is not accessible.";
                remote.LastCheckedUtc = now;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                stateNotifier.NotifyStateChanged();
                return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.RcloneError, remote.LastError);
            }

            var (supportsQuota, total, used) = AddLocalRemoteHandler.TryReadLocalDriveQuota(remote.HostDisplay!);
            remote.SupportsQuota = supportsQuota;
            remote.QuotaTotalBytes = total;
            remote.QuotaUsedBytes = used;
            remote.Status = SievraConstants.RemoteStatuses.Connected;
            remote.LastError = null;
            remote.LastCheckedUtc = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            stateNotifier.NotifyStateChanged();
            return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(remote, remote.SyncPairs.Count));
        }

        var fsSpec = RclonePayloadBuilder.BuildRemoteRootFsSpec(
            remote.RcloneRemoteName,
            remote.ProviderType,
            remote.HostDisplay);

        var aboutResult = await rcClient.GetAboutOrFsInfoAsync(fsSpec, ct).ConfigureAwait(false);
        remote.LastCheckedUtc = now;

        if (aboutResult.IsFailure)
        {
            remote.Status = SievraConstants.RemoteStatuses.Error;
            remote.LastError = aboutResult.Error!.Message;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            logBuffer.Add(SievraConstants.LogLevels.Error, $"Connection test failed for '{remote.DisplayName}': {remote.LastError}");
            stateNotifier.NotifyStateChanged();
            return Result<RemoteDto>.Failure(aboutResult.Error!);
        }

        var info = aboutResult.Value!;
        remote.SupportsQuota = info.SupportsQuota;
        remote.QuotaTotalBytes = info.SupportsQuota ? info.TotalBytes : null;
        remote.QuotaUsedBytes = info.SupportsQuota ? info.UsedBytes : null;
        remote.Status = SievraConstants.RemoteStatuses.Connected;
        remote.LastError = null;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Connection test succeeded for '{remote.DisplayName}' (SupportsQuota={remote.SupportsQuota}).");
        stateNotifier.NotifyStateChanged();

        return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(remote, remote.SyncPairs.Count));
    }
}
