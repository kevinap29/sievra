using Microsoft.EntityFrameworkCore;
using Sievra.Contracts.Platform;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncExecution;

public sealed class GetDaemonTelemetryHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneDaemonService daemonService,
    ISyncOrchestrator syncOrchestrator,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<GetDaemonStatusQuery, Result<DaemonStatusDto>>,
      IRequestHandler<GetDaemonLogsQuery, Result<IReadOnlyList<DaemonLogEntryDto>>>,
      IRequestHandler<ClearDaemonLogsCommand, Result>,
      IRequestHandler<GetSyncHistoryQuery, Result<IReadOnlyList<SyncLogSummaryDto>>>
{
    public Task<Result<DaemonStatusDto>> HandleAsync(
        GetDaemonStatusQuery request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var status = BuildStatusDto(daemonService, syncOrchestrator, watcherCoordinator);
        return Task.FromResult(Result<DaemonStatusDto>.Success(status));
    }

    public Task<Result<IReadOnlyList<DaemonLogEntryDto>>> HandleAsync(
        GetDaemonLogsQuery request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var logs = logBuffer.GetLogs(request.LevelFilter, request.Search);
        return Task.FromResult(Result<IReadOnlyList<DaemonLogEntryDto>>.Success(logs));
    }

    public Task<Result> HandleAsync(ClearDaemonLogsCommand request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        logBuffer.Clear();
        stateNotifier.NotifyStateChanged();
        return Task.FromResult(Result.Success());
    }

    public async Task<Result<IReadOnlyList<SyncLogSummaryDto>>> HandleAsync(
        GetSyncHistoryQuery request,
        CancellationToken ct = default)
    {
        var limit = Math.Clamp(request.Limit <= 0 ? 50 : request.Limit, 1, 200);

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.SyncLogs
            .AsNoTracking()
            .Include(l => l.SyncPair)
            .AsQueryable();

        if (request.SyncPairId.HasValue)
        {
            query = query.Where(l => l.SyncPairId == request.SyncPairId.Value);
        }

        var items = await query
            .OrderByDescending(l => l.StartedUtc)
            .Take(limit)
            .Select(l => new SyncLogSummaryDto(
                l.Id,
                l.SyncPairId,
                l.SyncPair.Name,
                l.Direction,
                l.IsResync,
                l.StartedUtc,
                l.FinishedUtc,
                l.Status,
                l.FilesTransferred,
                l.BytesTransferred,
                l.Message))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return Result<IReadOnlyList<SyncLogSummaryDto>>.Success(items);
    }

    internal static DaemonStatusDto BuildStatusDto(
        IRcloneDaemonService daemonService,
        ISyncOrchestrator syncOrchestrator,
        IFileWatcherCoordinator watcherCoordinator)
        => new(
            IsRunning: daemonService.IsRunning,
            IsRcloneBinaryPresent: daemonService.IsRcloneBinaryPresent,
            RcloneVersion: daemonService.RcloneVersion,
            EndpointDisplay: daemonService.EndpointDisplay,
            ProcessId: daemonService.ProcessId,
            DebounceSecondsRemaining: watcherCoordinator.DebounceSecondsRemaining,
            QueueCount: syncOrchestrator.QueueCount,
            ActiveTransfer: syncOrchestrator.ActiveTransfer,
            StartupError: daemonService.StartupError,
            ActiveTransfers: syncOrchestrator.ActiveTransfers);
}
