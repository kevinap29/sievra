using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.IgnoreRules;

public sealed record ConvertedRuleDto(string RawPattern, string RcloneRule, bool IsInclude);

public sealed record DetectedIgnoreFileDto(
    string FileName,
    bool IsTypeEnabled,
    IReadOnlyList<ConvertedRuleDto> Rules);

public sealed record CompiledFilterSnapshotDto(
    Guid SyncPairId,
    bool AutoWatchIgnoreFiles,
    IReadOnlyList<string> EnabledIgnoreTypes,
    IReadOnlyList<DetectedIgnoreFileDto> DetectedFiles,
    IReadOnlyList<string> EnabledPresets,
    string CustomRulesText,
    string CompiledFilterText,
    string CurrentFilterHash,
    string? SavedFilterHash,
    bool HashChanged,
    int ActiveRuleCount);

public sealed record FolderIgnoreScanDto(
    string LocalPath,
    IReadOnlyList<DetectedIgnoreFileDto> DetectedFiles,
    string PreviewFilterText,
    int TotalRuleCount);

public sealed record PathTestResultDto(
    string TestedPath,
    bool IsIgnored,
    string? MatchedRule,
    string? MatchedSource);

public sealed record ScanFolderIgnoreFilesQuery(string LocalPath) : IRequest<Result<FolderIgnoreScanDto>>;

public sealed record GetPairFilterSnapshotQuery(Guid SyncPairId) : IRequest<Result<CompiledFilterSnapshotDto>>;

public sealed record UpdateIgnoreRulesCommand(
    Guid SyncPairId,
    bool AutoWatchIgnoreFiles,
    IReadOnlyList<string> EnabledIgnoreTypes,
    IReadOnlyList<string> EnabledPresets,
    string CustomRulesText) : IRequest<Result<CompiledFilterSnapshotDto>>;

public sealed record QuickToggleIgnoreItemCommand(
    Guid SyncPairId,
    string ItemName,
    bool IsDirectory) : IRequest<Result<CompiledFilterSnapshotDto>>;

public sealed record TestFilterPathQuery(
    Guid SyncPairId,
    string TargetPath) : IRequest<Result<PathTestResultDto>>;
