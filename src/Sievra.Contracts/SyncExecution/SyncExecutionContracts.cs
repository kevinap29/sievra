using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.SyncExecution;

public sealed record ActiveTransferDto(
    Guid SyncPairId,
    string PairName,
    long JobId,
    int Percentage,
    string SpeedDisplay,
    long BytesTransferred,
    long TotalBytes,
    string? CurrentFile);

public sealed record DaemonStatusDto(
    bool IsRunning,
    bool IsRcloneBinaryPresent,
    string? RcloneVersion,
    string? EndpointDisplay,
    int? ProcessId,
    int DebounceSecondsRemaining,
    int QueueCount,
    ActiveTransferDto? ActiveTransfer,
    string? StartupError,
    IReadOnlyList<ActiveTransferDto>? ActiveTransfers = null);

public sealed record DaemonLogEntryDto(DateTime TimestampLocal, string Level, string Message);

public sealed record SyncLogSummaryDto(
    Guid Id,
    Guid SyncPairId,
    string PairName,
    string Direction,
    bool IsResync,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    string Status,
    int FilesTransferred,
    long BytesTransferred,
    string? Message);

public sealed record TriggerSyncCommand(Guid SyncPairId, bool ForceResync = false) : IRequest<Result>;

public sealed record TriggerSyncAllCommand() : IRequest<Result<int>>;

public sealed record StopSyncJobCommand(Guid SyncPairId) : IRequest<Result>;

public sealed record ToggleDaemonCommand(bool Start) : IRequest<Result<DaemonStatusDto>>;

public sealed record GetDaemonStatusQuery() : IRequest<Result<DaemonStatusDto>>;

public sealed record GetDaemonLogsQuery(
    string? LevelFilter = null,
    string? Search = null) : IRequest<Result<IReadOnlyList<DaemonLogEntryDto>>>;

public sealed record ClearDaemonLogsCommand() : IRequest<Result>;

public sealed record GetSyncHistoryQuery(
    Guid? SyncPairId = null,
    int Limit = 50) : IRequest<Result<IReadOnlyList<SyncLogSummaryDto>>>;
