using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.DiskExplorer;
using Sievra.Infrastructure.Disk;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.DiskExplorer;

public sealed class GetDirectoryContentsHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IDiskExplorerService diskExplorerService,
    IGitignoreToRcloneCompiler filterCompiler,
    IDirtyPathTracker dirtyPathTracker)
    : IRequestHandler<GetDirectoryContentsQuery, Result<DirectoryContentsDto>>
{
    public async Task<Result<DirectoryContentsDto>> HandleAsync(
        GetDirectoryContentsQuery request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Path is required.");
        }

        string normalizedQueryPath;
        try
        {
            normalizedQueryPath = NormalizePathForComparison(request.Path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Path '{request.Path}' is invalid.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pairs = await db.SyncPairs
            .AsNoTracking()
            .Include(p => p.StorageRemote)
            .Include(p => p.IgnoreRules)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var matchingPair = pairs.FirstOrDefault(p => IsSameOrDescendantPath(normalizedQueryPath, p.LocalPath));

        ActivePairExplorerContext? pairContext = null;
        if (matchingPair is not null)
        {
            var enabledTypes = ParseEnabledIgnoreTypes(matchingPair.EnabledIgnoreTypesJson);
            var presets = matchingPair.IgnoreRules
                .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Preset)
                .Select(r => r.Pattern)
                .ToList();
            var custom = matchingPair.IgnoreRules
                .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Manual)
                .Select(r => r.Pattern)
                .ToList();

            var compiled = filterCompiler.CompileCached(
                matchingPair.LocalPath,
                matchingPair.AutoWatchIgnoreFiles,
                enabledTypes,
                presets,
                custom);

            var remoteFull = RclonePayloadBuilder.BuildRemoteFullPath(
                matchingPair.StorageRemote.RcloneRemoteName,
                matchingPair.StorageRemote.ProviderType,
                matchingPair.StorageRemote.HostDisplay,
                matchingPair.RemoteSubPath);

            var hashChanged = !string.Equals(matchingPair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);
            var requiresResync = matchingPair.RequiresResync
                || (string.Equals(matchingPair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase) && hashChanged);

            pairContext = new ActivePairExplorerContext(
                SyncPairId: matchingPair.Id,
                LocalRootPath: matchingPair.LocalPath,
                RemoteDisplay: remoteFull,
                RequiresResync: requiresResync,
                LastSyncedUtc: matchingPair.LastSyncedUtc,
                EvaluateFilter: (relPath, isDir) => filterCompiler.EvaluatePath(compiled, relPath, isDir),
                IsPathDirty: fullPath => dirtyPathTracker.IsDirty(matchingPair.Id, fullPath));
        }

        return diskExplorerService.ReadDirectory(request.Path, pairContext);
    }

    private static string NormalizePathForComparison(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed + @"\";
        }

        var full = Path.GetFullPath(trimmed);
        return full.Length > 3 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static bool IsSameOrDescendantPath(string candidateNormalized, string pairLocalPath)
    {
        var pairNormalized = NormalizePathForComparison(pairLocalPath);
        if (string.Equals(candidateNormalized, pairNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = pairNormalized.EndsWith(Path.DirectorySeparatorChar)
            ? pairNormalized
            : pairNormalized + Path.DirectorySeparatorChar;

        return candidateNormalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ParseEnabledIgnoreTypes(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [.. SievraConstants.SupportedIgnoreFiles];
        }
        catch
        {
            return SievraConstants.SupportedIgnoreFiles;
        }
    }
}
