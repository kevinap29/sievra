using Sievra.Contracts.DiskExplorer;
using Sievra.Infrastructure.Disk;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.DiskExplorer;

public sealed class GetDrivesHandler(IDiskExplorerService diskExplorerService)
    : IRequestHandler<GetDrivesQuery, Result<IReadOnlyList<DriveInfoDto>>>
{
    public Task<Result<IReadOnlyList<DriveInfoDto>>> HandleAsync(
        GetDrivesQuery request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var drives = diskExplorerService.GetReadyDrives();
        return Task.FromResult(Result<IReadOnlyList<DriveInfoDto>>.Success(drives));
    }
}
