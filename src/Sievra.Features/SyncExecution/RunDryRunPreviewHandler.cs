using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.SyncExecution;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncExecution;

public sealed class RunDryRunPreviewHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    AppPaths appPaths,
    IGitignoreToRcloneCompiler filterCompiler,
    ISyncOrchestrator syncOrchestrator,
    IRcloneDryRunService dryRunService,
    IDaemonLogBuffer logBuffer)
    : IRequestHandler<RunDryRunPreviewCommand, Result<DryRunPreviewDto>>
{
    private const string RcloneCheckAccessMarkerFile = "RCLONE_TEST";

    public async Task<Result<DryRunPreviewDto>> HandleAsync(
        RunDryRunPreviewCommand request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .AsNoTracking()
            .Include(p => p.StorageRemote)
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == request.SyncPairId, ct)
            .ConfigureAwait(false);

        if (pair is null)
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                "Sync pair not found.");
        }

        if (!File.Exists(appPaths.BundledRclonePath))
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                $"Bundled rclone.exe not found at '{appPaths.BundledRclonePath}'. Run scripts/fetch-rclone.ps1 first.");
        }

        if (syncOrchestrator.IsPairQueuedOrRunning(pair.Id))
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Sync pair '{pair.Name}' is currently queued or syncing. Wait for the active sync to finish before running a dry-run preview.");
        }

        if (!Directory.Exists(pair.LocalPath))
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Local folder '{pair.LocalPath}' does not exist or drive is disconnected.");
        }

        var isLocal = string.Equals(
            pair.StorageRemote.ProviderType,
            SievraConstants.ProviderTypes.Local,
            StringComparison.OrdinalIgnoreCase);

        string remoteFullPath;
        try
        {
            remoteFullPath = RclonePayloadBuilder.BuildRemoteFullPath(
                pair.StorageRemote.RcloneRemoteName,
                pair.StorageRemote.ProviderType,
                pair.StorageRemote.HostDisplay,
                pair.RemoteSubPath);
        }
        catch (ArgumentException ex)
        {
            return Result<DryRunPreviewDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, ex.Message);
        }

        var checkAccess = false;
        if (isLocal)
        {
            if (string.IsNullOrWhiteSpace(pair.StorageRemote.HostDisplay)
                || !Directory.Exists(pair.StorageRemote.HostDisplay))
            {
                return Result<DryRunPreviewDto>.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    $"Local/USB destination '{pair.StorageRemote.HostDisplay}' is unavailable or disconnected.");
            }

            var root = Path.GetPathRoot(remoteFullPath);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
            {
                return Result<DryRunPreviewDto>.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    "Local / USB target drive is disconnected or unavailable.");
            }

            checkAccess = Directory.Exists(remoteFullPath)
                && File.Exists(Path.Combine(pair.LocalPath, RcloneCheckAccessMarkerFile))
                && File.Exists(Path.Combine(remoteFullPath, RcloneCheckAccessMarkerFile));
        }

        var (compiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(pair, filterCompiler, useCache: false);
        var filterFilePath = await filterCompiler
            .WriteFilterFileAtomicallyAsync(pair.Id, compiled.FilterText, ct)
            .ConfigureAwait(false);

        var isBisync = string.Equals(
            pair.Direction,
            SievraConstants.SyncDirections.Bisync,
            StringComparison.OrdinalIgnoreCase);
        var hashChanged = !string.Equals(pair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);
        var isResync = isBisync && (request.ForceResync || pair.RequiresResync || hashChanged);

        var options = new SyncPayloadOptions(
            SyncPairId: pair.Id,
            LocalPath: pair.LocalPath,
            RcloneRemoteName: pair.StorageRemote.RcloneRemoteName,
            ProviderType: pair.StorageRemote.ProviderType,
            HostDisplay: pair.StorageRemote.HostDisplay,
            RemoteSubPath: pair.RemoteSubPath,
            Direction: pair.Direction,
            ConflictPolicy: pair.ConflictPolicy,
            InitialResyncMode: pair.InitialResyncMode,
            IsResync: isResync,
            FilterFilePath: filterFilePath,
            BisyncWorkDir: appPaths.BisyncWorkDir,
            CheckAccess: checkAccess);

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Executing dry-run preview for [{pair.Name}] (direction={pair.Direction}, isResync={isResync}).");

        return await dryRunService.RunDryRunAsync(pair.Name, options, ct).ConfigureAwait(false);
    }
}
