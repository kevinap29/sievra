using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncExecution;

public sealed class StopSyncJobHandler(ISyncOrchestrator syncOrchestrator)
    : IRequestHandler<StopSyncJobCommand, Result>
{
    public Task<Result> HandleAsync(StopSyncJobCommand request, CancellationToken ct = default)
        => syncOrchestrator.StopPairJobAsync(request.SyncPairId, ct);
}
