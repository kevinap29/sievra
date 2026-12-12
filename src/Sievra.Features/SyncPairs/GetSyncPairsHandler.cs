using Microsoft.EntityFrameworkCore;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncPairs;

public sealed class GetSyncPairsHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler)
    : IRequestHandler<GetSyncPairsQuery, Result<IReadOnlyList<SyncPairDto>>>
{
    public async Task<Result<IReadOnlyList<SyncPairDto>>> HandleAsync(
        GetSyncPairsQuery request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pairs = await db.SyncPairs
            .AsNoTracking()
            .Include(p => p.StorageRemote)
            .Include(p => p.IgnoreRules)
            .OrderBy(p => p.CreatedUtc)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        IReadOnlyList<SyncPairDto> dtos = pairs
            .Select(p => SyncPairMappingHelpers.ToDto(p, filterCompiler, useCache: true))
            .ToList();

        return Result<IReadOnlyList<SyncPairDto>>.Success(dtos);
    }
}
