using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.IgnoreRules;

public sealed class TestFilterPathHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler)
    : IRequestHandler<TestFilterPathQuery, Result<PathTestResultDto>>
{
    public async Task<Result<PathTestResultDto>> HandleAsync(
        TestFilterPathQuery request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.TargetPath))
        {
            return Result<PathTestResultDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Target path is required.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .AsNoTracking()
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<PathTestResultDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        var (compiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);

        // If user passes a path without trailing '/', check if it actually exists as a directory on disk
        bool? isDir = null;
        var trimmed = request.TargetPath.Trim();
        if (!trimmed.EndsWith('/') && !trimmed.EndsWith('\\'))
        {
            try
            {
                var candidateFull = Path.Combine(pair.LocalPath, trimmed.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(candidateFull))
                {
                    isDir = true;
                }
            }
            catch
            {
                // Ignore invalid path characters for dry-run pattern tests.
            }
        }

        var result = filterCompiler.EvaluatePath(compiled, request.TargetPath, isDir);
        return Result<PathTestResultDto>.Success(result);
    }
}
