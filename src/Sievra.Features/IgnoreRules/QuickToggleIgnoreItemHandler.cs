using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.Platform;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.IgnoreRules;

public sealed class QuickToggleIgnoreItemHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<QuickToggleIgnoreItemCommand, Result<CompiledFilterSnapshotDto>>
{
    public async Task<Result<CompiledFilterSnapshotDto>> HandleAsync(
        QuickToggleIgnoreItemCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.ItemName))
        {
            return Result<CompiledFilterSnapshotDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Item name is required.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<CompiledFilterSnapshotDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        var itemName = request.ItemName.Trim().Trim('/', '\\');
        var excludePattern = request.IsDirectory ? $"{itemName}/" : itemName;
        var includePattern = $"!{excludePattern}";

        var (beforeCompiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
        var currentEval = filterCompiler.EvaluatePath(beforeCompiled, itemName, request.IsDirectory);

        if (currentEval.IsIgnored)
        {
            // Try removing manual exclude rule first
            var removedManual = pair.IgnoreRules
                .Where(r => r.Source == SievraConstants.IgnoreRuleSources.Manual
                            && (r.Pattern.Equals(excludePattern, StringComparison.OrdinalIgnoreCase)
                                || r.Pattern.Equals(itemName, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (removedManual.Count > 0)
            {
                db.IgnoreRules.RemoveRange(removedManual);
                foreach (var r in removedManual)
                {
                    pair.IgnoreRules.Remove(r);
                }
            }

            // Re-evaluate: if still ignored (e.g. from .gitignore or preset), add explicit include override
            var (midCompiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
            var midEval = filterCompiler.EvaluatePath(midCompiled, itemName, request.IsDirectory);
            if (midEval.IsIgnored)
            {
                db.IgnoreRules.Add(new IgnoreRule
                {
                    Id = Guid.NewGuid(),
                    SyncPairId = pair.Id,
                    Pattern = includePattern,
                    Source = SievraConstants.IgnoreRuleSources.Manual,
                    IsActive = true
                });
            }
        }
        else
        {
            // Remove any manual include override first
            var removedIncludes = pair.IgnoreRules
                .Where(r => r.Source == SievraConstants.IgnoreRuleSources.Manual
                            && (r.Pattern.Equals(includePattern, StringComparison.OrdinalIgnoreCase)
                                || r.Pattern.Equals($"!{itemName}", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (removedIncludes.Count > 0)
            {
                db.IgnoreRules.RemoveRange(removedIncludes);
                foreach (var r in removedIncludes)
                {
                    pair.IgnoreRules.Remove(r);
                }
            }

            var (midCompiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
            var midEval = filterCompiler.EvaluatePath(midCompiled, itemName, request.IsDirectory);
            if (!midEval.IsIgnored)
            {
                db.IgnoreRules.Add(new IgnoreRule
                {
                    Id = Guid.NewGuid(),
                    SyncPairId = pair.Id,
                    Pattern = excludePattern,
                    Source = SievraConstants.IgnoreRuleSources.Manual,
                    IsActive = true
                });
            }
        }

        filterCompiler.InvalidatePathCache(pair.LocalPath);
        var (afterCompiled, snapshot) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
        await filterCompiler.WriteFilterFileAtomicallyAsync(pair.Id, afterCompiled.FilterText, ct).ConfigureAwait(false);

        if (snapshot.HashChanged && string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
        {
            pair.RequiresResync = true;
            if (!pair.IsPaused && pair.LastStatus != SievraConstants.SyncPairStatuses.Syncing)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Quick-toggled ignore state for '{itemName}' in [{pair.Name}].");
        stateNotifier.NotifyStateChanged();

        return Result<CompiledFilterSnapshotDto>.Success(snapshot);
    }
}
