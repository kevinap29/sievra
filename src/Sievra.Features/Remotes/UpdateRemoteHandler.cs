using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class UpdateRemoteHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<UpdateRemoteCommand, Result<RemoteDto>>
{
    public async Task<Result<RemoteDto>> HandleAsync(
        UpdateRemoteCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Display name cannot be empty.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remote = await db.StorageRemotes
            .Include(r => r.SyncPairs)
            .FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Destination remote not found.");
        }

        remote.DisplayName = request.DisplayName.Trim();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        stateNotifier.NotifyStateChanged();

        return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(remote, remote.SyncPairs.Count));
    }
}
