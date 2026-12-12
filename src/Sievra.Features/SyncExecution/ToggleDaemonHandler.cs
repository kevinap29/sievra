using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncExecution;

public sealed class ToggleDaemonHandler(
    IRcloneDaemonService daemonService,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator)
    : IRequestHandler<ToggleDaemonCommand, Result<DaemonStatusDto>>
{
    public async Task<Result<DaemonStatusDto>> HandleAsync(
        ToggleDaemonCommand request,
        CancellationToken ct = default)
    {
        if (request.Start)
        {
            var startResult = await daemonService.StartAsync(ct).ConfigureAwait(false);
            if (startResult.IsFailure)
            {
                return Result<DaemonStatusDto>.Failure(startResult.Error!);
            }

            await syncOrchestrator.StartAsync(ct).ConfigureAwait(false);
            await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await watcherCoordinator.StopAllWatchersAsync(ct).ConfigureAwait(false);
            await syncOrchestrator.StopAsync(ct).ConfigureAwait(false);
            await daemonService.StopAsync(ct).ConfigureAwait(false);
        }

        return Result<DaemonStatusDto>.Success(GetDaemonTelemetryHandler.BuildStatusDto(
            daemonService,
            syncOrchestrator,
            watcherCoordinator));
    }
}
