using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Conflicts;
using Sievra.Features.Remotes;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Conflicts;

public sealed class GetSyncConflictsHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler)
    : IRequestHandler<GetSyncConflictsQuery, Result<ConflictOverviewDto>>
{
    public const int MaxConflictFilesPerPair = 200;

    public async Task<Result<ConflictOverviewDto>> HandleAsync(
        GetSyncConflictsQuery request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var overview = await ScanOverviewAsync(db, filterCompiler, request.SyncPairId, ct).ConfigureAwait(false);
        return Result<ConflictOverviewDto>.Success(overview);
    }

    internal static async Task<ConflictOverviewDto> ScanOverviewAsync(
        AppDbContext db,
        IGitignoreToRcloneCompiler filterCompiler,
        Guid? syncPairId,
        CancellationToken ct)
    {
        var query = db.SyncPairs
            .AsNoTracking()
            .Include(p => p.IgnoreRules)
            .AsQueryable();

        if (syncPairId.HasValue)
        {
            query = query.Where(p => p.Id == syncPairId.Value);
        }
        else
        {
            query = query.Where(p => p.IsEnabled);
        }

        var pairs = await query
            .OrderBy(p => p.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var groups = new List<ConflictGroupDto>();
        var affectedPairIds = new HashSet<Guid>();

        foreach (var pair in pairs)
        {
            ct.ThrowIfCancellationRequested();

            if (!syncPairId.HasValue
                && !string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(pair.LocalPath) || !Directory.Exists(pair.LocalPath))
            {
                continue;
            }

            var (compiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler, useCache: true);
            var conflictRelativePaths = SyncQueueWorker.DetectBisyncConflictFiles(
                pair.LocalPath,
                maxResults: MaxConflictFilesPerPair,
                isPathIgnored: (relPath, isDir) => filterCompiler.EvaluatePath(compiled, relPath, isDir).IsIgnored);

            if (conflictRelativePaths.Count == 0)
            {
                continue;
            }

            var groupedByBase = new Dictionary<string, (string BaseRelativePath, string BaseFileName, List<ConflictFileVariantDto> Variants)>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var relPath in conflictRelativePaths)
            {
                if (!ConflictFileNameParser.TryParse(relPath, out var parsed) || parsed is null)
                {
                    continue;
                }

                var variantFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(pair.LocalPath, parsed.VariantRelativePath);
                if (variantFullPath is null || !File.Exists(variantFullPath))
                {
                    continue;
                }

                FileInfo variantInfo;
                try
                {
                    variantInfo = new FileInfo(variantFullPath);
                    _ = variantInfo.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (!groupedByBase.TryGetValue(parsed.BaseRelativePath, out var bucket))
                {
                    bucket = (parsed.BaseRelativePath, parsed.BaseFileName, []);
                    groupedByBase[parsed.BaseRelativePath] = bucket;
                }

                bucket.Variants.Add(new ConflictFileVariantDto(
                    FileName: parsed.VariantFileName,
                    RelativePath: parsed.VariantRelativePath,
                    FullPath: variantFullPath,
                    SizeBytes: variantInfo.Length,
                    ModifiedUtc: DateTime.SpecifyKind(variantInfo.LastWriteTimeUtc, DateTimeKind.Utc),
                    ConflictNumber: parsed.ConflictNumber));
            }

            foreach (var bucket in groupedByBase.Values)
            {
                bucket.Variants.Sort(static (a, b) =>
                {
                    var numCmp = a.ConflictNumber.CompareTo(b.ConflictNumber);
                    return numCmp != 0
                        ? numCmp
                        : string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
                });

                var baseExists = false;
                long? baseSizeBytes = null;
                DateTime? baseModifiedUtc = null;

                var baseFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(pair.LocalPath, bucket.BaseRelativePath);
                if (baseFullPath is not null && File.Exists(baseFullPath))
                {
                    try
                    {
                        var baseInfo = new FileInfo(baseFullPath);
                        baseExists = true;
                        baseSizeBytes = baseInfo.Length;
                        baseModifiedUtc = DateTime.SpecifyKind(baseInfo.LastWriteTimeUtc, DateTimeKind.Utc);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Leave base metadata unset if unreadable.
                    }
                }

                affectedPairIds.Add(pair.Id);
                groups.Add(new ConflictGroupDto(
                    SyncPairId: pair.Id,
                    PairName: pair.Name,
                    LocalRootPath: pair.LocalPath,
                    BaseRelativePath: bucket.BaseRelativePath,
                    BaseFileName: bucket.BaseFileName,
                    BaseExists: baseExists,
                    BaseSizeBytes: baseSizeBytes,
                    BaseModifiedUtc: baseModifiedUtc,
                    Variants: bucket.Variants));
            }
        }

        groups.Sort(static (a, b) =>
        {
            var pairCmp = string.Compare(a.PairName, b.PairName, StringComparison.OrdinalIgnoreCase);
            return pairCmp != 0
                ? pairCmp
                : string.Compare(a.BaseRelativePath, b.BaseRelativePath, StringComparison.OrdinalIgnoreCase);
        });

        var totalConflictFiles = groups.Sum(g => g.Variants.Count);
        return new ConflictOverviewDto(
            TotalConflictFiles: totalConflictFiles,
            AffectedPairCount: affectedPairIds.Count,
            Groups: groups);
    }
}
