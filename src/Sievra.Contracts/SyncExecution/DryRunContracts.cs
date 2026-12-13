using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.SyncExecution;

public sealed record DryRunChangeItemDto(
    string RelativePath,
    string Action,
    long? SizeBytes,
    string Detail);

public sealed record DryRunPreviewDto(
    Guid SyncPairId,
    string PairName,
    string Direction,
    bool IsResync,
    int TotalCopies,
    int TotalUpdates,
    int TotalDeletes,
    int TotalOther,
    long TotalBytes,
    bool ItemsTruncated,
    IReadOnlyList<DryRunChangeItemDto> Items,
    IReadOnlyList<string> Warnings,
    double DurationSeconds);

public sealed record RunDryRunPreviewCommand(
    Guid SyncPairId,
    bool ForceResync = false) : IRequest<Result<DryRunPreviewDto>>;
