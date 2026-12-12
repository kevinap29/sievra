using System.Text.Json;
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

public sealed class UpdateIgnoreRulesHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    IFileWatcherCoordinator watcherCoordinator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<UpdateIgnoreRulesCommand, Result<CompiledFilterSnapshotDto>>
{
    public async Task<Result<CompiledFilterSnapshotDto>> HandleAsync(
        UpdateIgnoreRulesCommand request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<CompiledFilterSnapshotDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Sync pair not found.");
        }

        var supportedSet = new HashSet<string>(SievraConstants.SupportedIgnoreFiles, StringComparer.OrdinalIgnoreCase);
        var normalizedTypes = (request.EnabledIgnoreTypes ?? [])
            .Where(t => supportedSet.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        pair.AutoWatchIgnoreFiles = request.AutoWatchIgnoreFiles;
        pair.EnabledIgnoreTypesJson = JsonSerializer.Serialize(normalizedTypes);

        // Replace IgnoreRules atomically within the same SaveChanges transaction
        db.IgnoreRules.RemoveRange(pair.IgnoreRules);
        pair.IgnoreRules.Clear();

        foreach (var preset in (request.EnabledPresets ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            db.IgnoreRules.Add(new IgnoreRule
            {
                Id = Guid.NewGuid(),
                SyncPairId = pair.Id,
                Pattern = preset.Trim(),
                Source = SievraConstants.IgnoreRuleSources.Preset,
                IsActive = true
            });
        }

        var customLines = (request.CustomRulesText ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        foreach (var line in customLines)
        {
            db.IgnoreRules.Add(new IgnoreRule
            {
                Id = Guid.NewGuid(),
                SyncPairId = pair.Id,
                Pattern = line,
                Source = SievraConstants.IgnoreRuleSources.Manual,
                IsActive = true
            });
        }

        filterCompiler.InvalidatePathCache(pair.LocalPath);
        var (compiled, snapshot) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler);
        await filterCompiler.WriteFilterFileAtomicallyAsync(pair.Id, compiled.FilterText, ct).ConfigureAwait(false);

        if (snapshot.HashChanged && string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
        {
            pair.RequiresResync = true;
            if (!pair.IsPaused && pair.LastStatus != SievraConstants.SyncPairStatuses.Syncing)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
            }

            logBuffer.Add(
                SievraConstants.LogLevels.Warn,
                $"Ignore rules updated for [{pair.Name}]. Filter hash changed — --resync required.");
        }
        else
        {
            logBuffer.Add(SievraConstants.LogLevels.Info, $"Updated ignore rules for [{pair.Name}] ({compiled.Rules.Count} active rules).");
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);
        stateNotifier.NotifyStateChanged();

        return Result<CompiledFilterSnapshotDto>.Success(snapshot);
    }
}
