using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.DiskExplorer;

public sealed record DriveInfoDto(
    string Id,
    string Label,
    string FileSystem,
    long FreeBytes,
    long TotalBytes,
    bool IsRemovable);

public sealed record FileSystemEntryDto(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsProtected,
    long? SizeBytes,
    DateTime? ModifiedUtc,
    string Status,
    string? IgnoredBySource,
    string? Extension);

public sealed record DirectoryContentsDto(
    string CurrentPath,
    Guid? ActivePairId,
    string? ActivePairRemoteDisplay,
    bool PairRequiresResync,
    IReadOnlyList<FileSystemEntryDto> Entries);

public sealed record GetDrivesQuery() : IRequest<Result<IReadOnlyList<DriveInfoDto>>>;

public sealed record GetDirectoryContentsQuery(string Path) : IRequest<Result<DirectoryContentsDto>>;
