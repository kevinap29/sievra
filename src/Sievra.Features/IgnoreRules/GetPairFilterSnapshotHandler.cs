using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.IgnoreRules;

public sealed class GetPairFilterSnapshotHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler)
    : IRequestHandler<GetPairFilterSnapshotQuery, Result<CompiledFilterSnapshotDto>>
{
    public async Task<Result<CompiledFilterSnapshotDto>> HandleAsync(
        GetPairFilterSnapshotQuery request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .AsNoTracking()
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<CompiledFilterSnapshotDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        var (_, snapshot) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
        return Result<CompiledFilterSnapshotDto>.Success(snapshot);
    }
}
