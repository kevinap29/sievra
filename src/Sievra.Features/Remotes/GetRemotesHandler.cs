using Microsoft.EntityFrameworkCore;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class GetRemotesHandler(IDbContextFactory<AppDbContext> dbContextFactory)
    : IRequestHandler<GetRemotesQuery, Result<IReadOnlyList<RemoteDto>>>
{
    public async Task<Result<IReadOnlyList<RemoteDto>>> HandleAsync(
        GetRemotesQuery request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remotes = await db.StorageRemotes
            .AsNoTracking()
            .OrderBy(r => r.CreatedUtc)
            .Select(r => new
            {
                Remote = r,
                PairCount = r.SyncPairs.Count
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        IReadOnlyList<RemoteDto> dtos = remotes
            .Select(x => RemoteMappingHelpers.ToDto(x.Remote, x.PairCount))
            .ToList();

        return Result<IReadOnlyList<RemoteDto>>.Success(dtos);
    }
}
