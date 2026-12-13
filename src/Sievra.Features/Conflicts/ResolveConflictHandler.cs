using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Conflicts;
using Sievra.Contracts.Platform;
using Sievra.Features.Remotes;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Conflicts;

public sealed class ResolveConflictHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    IDirtyPathTracker dirtyPathTracker,
    ISyncOrchestrator syncOrchestrator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<ResolveConflictCommand, Result<ConflictOverviewDto>>
{
    public async Task<Result<ConflictOverviewDto>> HandleAsync(
        ResolveConflictCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Action)
            || !SievraConstants.ConflictResolutionActions.All.Contains(request.Action.Trim()))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Unsupported conflict resolution action '{request.Action}'.");
        }

        var action = request.Action.Trim();

        if (string.IsNullOrWhiteSpace(request.BaseRelativePath)
            || PathOverlapValidator.HasTraversalSegments(request.BaseRelativePath))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Base relative path is required and cannot contain traversal segments.");
        }

        var baseRel = request.BaseRelativePath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(baseRel))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Base relative path is invalid.");
        }

        var requiresTargetVariant =
            string.Equals(action, SievraConstants.ConflictResolutionActions.KeepVariant, StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, SievraConstants.ConflictResolutionActions.DeleteVariant, StringComparison.OrdinalIgnoreCase);

        string? targetRel = null;
        if (requiresTargetVariant)
        {
            if (string.IsNullOrWhiteSpace(request.TargetVariantRelativePath)
                || PathOverlapValidator.HasTraversalSegments(request.TargetVariantRelativePath))
            {
                return Result<ConflictOverviewDto>.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    "Target conflict variant path is required and cannot contain traversal segments.");
            }

            targetRel = request.TargetVariantRelativePath.Replace('\\', '/').Trim('/');
            if (!ConflictFileNameParser.TryParse(targetRel, out var parsedTarget)
                || parsedTarget is null
                || !string.Equals(parsedTarget.BaseRelativePath, baseRel, StringComparison.OrdinalIgnoreCase))
            {
                return Result<ConflictOverviewDto>.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    $"Target path '{targetRel}' is not a valid conflict variant for '{baseRel}'.");
            }
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                "Sync pair not found.");
        }

        if (syncOrchestrator.IsPairQueuedOrRunning(pair.Id))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Cannot resolve conflicts while sync pair '{pair.Name}' is queued or actively syncing.");
        }

        if (string.IsNullOrWhiteSpace(pair.LocalPath) || !Directory.Exists(pair.LocalPath))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Local folder '{pair.LocalPath}' does not exist or drive is disconnected.");
        }

        var normalizedRoot = PathOverlapValidator.NormalizePath(pair.LocalPath);
        var baseFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(pair.LocalPath, baseRel);
        if (baseFullPath is null
            || string.Equals(baseFullPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Base conflict path escapes the sync pair folder.");
        }

        var baseCheck = ValidatePathSafety(pair.LocalPath, baseFullPath);
        if (baseCheck.IsFailure)
        {
            return Result<ConflictOverviewDto>.Failure(baseCheck.Error!);
        }

        var parentDir = Path.GetDirectoryName(baseFullPath);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return Result<ConflictOverviewDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Conflict parent directory for '{baseRel}' does not exist.");
        }

        var siblings = FindSiblingVariants(pair.LocalPath, parentDir, baseRel);

        if (string.Equals(action, SievraConstants.ConflictResolutionActions.KeepVariant, StringComparison.OrdinalIgnoreCase))
        {
            var resolveResult = ExecuteKeepVariant(pair.LocalPath, baseRel, baseFullPath, targetRel!, siblings);
            if (resolveResult.IsFailure)
            {
                return Result<ConflictOverviewDto>.Failure(resolveResult.Error!);
            }

            dirtyPathTracker.MarkDirty(pair.Id, baseFullPath);
        }
        else if (string.Equals(action, SievraConstants.ConflictResolutionActions.KeepOriginal, StringComparison.OrdinalIgnoreCase))
        {
            var resolveResult = ExecuteKeepOriginal(pair.LocalPath, baseRel, baseFullPath, siblings);
            if (resolveResult.IsFailure)
            {
                return Result<ConflictOverviewDto>.Failure(resolveResult.Error!);
            }

            dirtyPathTracker.MarkDirty(pair.Id, baseFullPath);
        }
        else
        {
            var resolveResult = ExecuteDeleteVariant(pair.LocalPath, targetRel!);
            if (resolveResult.IsFailure)
            {
                return Result<ConflictOverviewDto>.Failure(resolveResult.Error!);
            }

            var targetFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(pair.LocalPath, targetRel!)!;
            dirtyPathTracker.MarkDirty(pair.Id, File.Exists(baseFullPath) ? baseFullPath : targetFullPath);
        }

        var (compiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler, useCache: false);
        var remainingForPair = SyncQueueWorker.DetectBisyncConflictFiles(
            pair.LocalPath,
            maxResults: 1,
            isPathIgnored: (relPath, isDir) => filterCompiler.EvaluatePath(compiled, relPath, isDir).IsIgnored);

        if (remainingForPair.Count == 0
            && string.Equals(pair.LastStatus, SievraConstants.SyncPairStatuses.Conflict, StringComparison.OrdinalIgnoreCase))
        {
            pair.LastStatus = pair.IsPaused
                ? SievraConstants.SyncPairStatuses.Paused
                : (pair.RequiresResync
                    ? SievraConstants.SyncPairStatuses.ResyncRequired
                    : SievraConstants.SyncPairStatuses.Synced);
            pair.LastError = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Resolved conflict for [{pair.Name}] '{baseRel}' using action '{action}'.");
        stateNotifier.NotifyStateChanged();

        var refreshedOverview = await GetSyncConflictsHandler
            .ScanOverviewAsync(db, filterCompiler, syncPairId: null, ct)
            .ConfigureAwait(false);

        return Result<ConflictOverviewDto>.Success(refreshedOverview);
    }

    private static Result ExecuteKeepVariant(
        string localRootPath,
        string baseRel,
        string baseFullPath,
        string targetRel,
        IReadOnlyList<(string RelativePath, string FullPath)> siblings)
    {
        var targetFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(localRootPath, targetRel);
        if (targetFullPath is null)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Target conflict variant path escapes the sync pair folder.");
        }

        var targetCheck = ValidatePathSafety(localRootPath, targetFullPath);
        if (targetCheck.IsFailure)
        {
            return targetCheck;
        }

        if (!File.Exists(targetFullPath))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Conflict variant '{targetRel}' was not found.");
        }

        // Validate all sibling variants BEFORE mutating disk state.
        foreach (var sibling in siblings)
        {
            var siblingCheck = ValidatePathSafety(localRootPath, sibling.FullPath);
            if (siblingCheck.IsFailure)
            {
                return siblingCheck;
            }
        }

        var baseExisted = File.Exists(baseFullPath);
        string? backupPath = null;
        var promoted = false;

        try
        {
            if (baseExisted)
            {
                backupPath = baseFullPath + $".sievra-backup-{Guid.NewGuid():N}.tmp";
                File.Move(baseFullPath, backupPath);
            }

            File.Move(targetFullPath, baseFullPath);
            promoted = true;

            if (backupPath is not null && File.Exists(backupPath))
            {
                try
                {
                    File.Delete(backupPath);
                }
                catch
                {
                    // Best-effort cleanup of temp backup after promotion succeeded.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!promoted && backupPath is not null && File.Exists(backupPath) && !File.Exists(baseFullPath))
            {
                try
                {
                    File.Move(backupPath, baseFullPath);
                }
                catch
                {
                    // Best-effort rollback on failure.
                }
            }

            return Result.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Could not replace '{baseRel}' with conflict variant '{targetRel}': {ex.Message}");
        }

        foreach (var sibling in siblings)
        {
            if (string.Equals(sibling.FullPath, targetFullPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(sibling.FullPath))
            {
                try
                {
                    File.Delete(sibling.FullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Result.Failure(
                        SievraConstants.ErrorCodes.AccessDenied,
                        $"Replaced '{baseRel}', but could not delete sibling conflict file '{sibling.RelativePath}': {ex.Message}");
                }
            }
        }

        return Result.Success();
    }

    private static Result ExecuteKeepOriginal(
        string localRootPath,
        string baseRel,
        string baseFullPath,
        IReadOnlyList<(string RelativePath, string FullPath)> siblings)
    {
        if (!File.Exists(baseFullPath))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Original file '{baseRel}' does not exist. Choose KeepVariant or DeleteVariant instead.");
        }

        if (siblings.Count == 0)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"No conflict variant files found for '{baseRel}'.");
        }

        foreach (var sibling in siblings)
        {
            var siblingCheck = ValidatePathSafety(localRootPath, sibling.FullPath);
            if (siblingCheck.IsFailure)
            {
                return siblingCheck;
            }
        }

        foreach (var sibling in siblings)
        {
            if (File.Exists(sibling.FullPath))
            {
                try
                {
                    File.Delete(sibling.FullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Result.Failure(
                        SievraConstants.ErrorCodes.AccessDenied,
                        $"Could not delete conflict variant '{sibling.RelativePath}': {ex.Message}");
                }
            }
        }

        return Result.Success();
    }

    private static Result ExecuteDeleteVariant(string localRootPath, string targetRel)
    {
        var targetFullPath = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(localRootPath, targetRel);
        if (targetFullPath is null)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Target conflict variant path escapes the sync pair folder.");
        }

        var targetCheck = ValidatePathSafety(localRootPath, targetFullPath);
        if (targetCheck.IsFailure)
        {
            return targetCheck;
        }

        if (!File.Exists(targetFullPath))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Conflict variant '{targetRel}' was not found.");
        }

        try
        {
            File.Delete(targetFullPath);
            return Result.Success();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Could not delete conflict variant '{targetRel}': {ex.Message}");
        }
    }

    private static List<(string RelativePath, string FullPath)> FindSiblingVariants(
        string localRootPath,
        string parentDir,
        string baseRel)
    {
        var results = new List<(string RelativePath, string FullPath)>();
        string[] files;
        try
        {
            files = Directory.GetFiles(parentDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return results;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (var fullPath in files)
        {
            var relPath = Path.GetRelativePath(localRootPath, fullPath).Replace('\\', '/');
            if (ConflictFileNameParser.TryParse(relPath, out var parsed)
                && parsed is not null
                && string.Equals(parsed.BaseRelativePath, baseRel, StringComparison.OrdinalIgnoreCase))
            {
                results.Add((parsed.VariantRelativePath, fullPath));
            }
        }

        return results;
    }

    public static Result ValidatePathSafety(
        string localRootPath,
        string fullTargetPath,
        Func<string, FileAttributes>? getFileAttributes = null)
    {
        var readAttributes = getFileAttributes ?? File.GetAttributes;
        var normalizedRoot = PathOverlapValidator.NormalizePath(localRootPath);
        var normalizedTarget = PathOverlapValidator.NormalizePath(fullTargetPath);
        var relative = Path.GetRelativePath(normalizedRoot, normalizedTarget);

        if (string.IsNullOrWhiteSpace(relative)
            || relative == "."
            || relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Target conflict path escapes the sync pair folder.");
        }

        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = normalizedRoot;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var isFinalLeaf = i == segments.Length - 1;

            try
            {
                var attrs = readAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return Result.Failure(
                        SievraConstants.ErrorCodes.ValidationFailed,
                        "Symlinks and reparse points are not allowed during conflict resolution.");
                }

                if (isFinalLeaf && (attrs & FileAttributes.Directory) != 0)
                {
                    return Result.Failure(
                        SievraConstants.ErrorCodes.ValidationFailed,
                        "Conflict resolution target must be a file, not a directory.");
                }
            }
            catch (FileNotFoundException)
            {
                // Non-existent leaf (e.g., missing base file during KeepVariant) is allowed here.
            }
            catch (DirectoryNotFoundException)
            {
                // Handled by caller existence checks.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.AccessDenied,
                    $"Could not inspect file attributes for '{relative}': {ex.Message}");
            }
        }

        return Result.Success();
    }
}
