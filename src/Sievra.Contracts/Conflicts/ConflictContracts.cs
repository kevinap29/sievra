using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.Conflicts;

public sealed record ConflictFileVariantDto(
    string FileName,
    string RelativePath,
    string FullPath,
    long SizeBytes,
    DateTime ModifiedUtc,
    int ConflictNumber);

public sealed record ConflictGroupDto(
    Guid SyncPairId,
    string PairName,
    string LocalRootPath,
    string BaseRelativePath,
    string BaseFileName,
    bool BaseExists,
    long? BaseSizeBytes,
    DateTime? BaseModifiedUtc,
    IReadOnlyList<ConflictFileVariantDto> Variants);

public sealed record ConflictOverviewDto(
    int TotalConflictFiles,
    int AffectedPairCount,
    IReadOnlyList<ConflictGroupDto> Groups);

public sealed record GetSyncConflictsQuery(Guid? SyncPairId = null) : IRequest<Result<ConflictOverviewDto>>;

public sealed record ResolveConflictCommand(
    Guid SyncPairId,
    string BaseRelativePath,
    string Action,
    string? TargetVariantRelativePath = null) : IRequest<Result<ConflictOverviewDto>>;
