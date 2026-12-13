using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.SyncPairs;

public sealed record SyncPairDto(
    Guid Id,
    Guid StorageRemoteId,
    string RemoteDisplayName,
    string RemoteFullPath,
    string Name,
    string LocalPath,
    string RemoteSubPath,
    string Direction,
    string ConflictPolicy,
    string InitialResyncMode,
    bool AutoWatchIgnoreFiles,
    IReadOnlyList<string> EnabledIgnoreTypes,
    int SyncIntervalMinutes,
    bool IsEnabled,
    bool IsPaused,
    bool RequiresResync,
    string? SavedFilterHash,
    string CurrentFilterHash,
    bool FilterHashChanged,
    string LastStatus,
    string? LastError,
    DateTime? LastSyncedUtc,
    int ActiveRuleCount,
    IReadOnlyList<string> DetectedIgnoreFileNames);

public sealed record GetSyncPairsQuery() : IRequest<Result<IReadOnlyList<SyncPairDto>>>;

public sealed record CreateSyncPairCommand(
    Guid StorageRemoteId,
    string LocalPath,
    string RemoteSubPath,
    string Direction,
    string ConflictPolicy,
    string InitialResyncMode,
    int SyncIntervalMinutes,
    bool TriggerInitialSync) : IRequest<Result<SyncPairDto>>;

public sealed record UpdateSyncPairCommand(
    Guid Id,
    string ConflictPolicy,
    string Direction,
    int SyncIntervalMinutes,
    string InitialResyncMode) : IRequest<Result<SyncPairDto>>;

public sealed record TogglePauseSyncPairCommand(Guid Id) : IRequest<Result<SyncPairDto>>;

public sealed record TogglePauseAllSyncPairsCommand(bool PauseAll) : IRequest<Result<int>>;

public sealed record DeleteSyncPairCommand(Guid Id) : IRequest<Result>;
