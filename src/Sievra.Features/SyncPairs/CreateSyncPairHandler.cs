using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncPairs;

public sealed class CreateSyncPairHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitignoreToRcloneCompiler filterCompiler,
    IFileWatcherCoordinator watcherCoordinator,
    ISyncOrchestrator syncOrchestrator,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ISystemClock clock)
    : IRequestHandler<CreateSyncPairCommand, Result<SyncPairDto>>
{
    public async Task<Result<SyncPairDto>> HandleAsync(
        CreateSyncPairCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.LocalPath))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Local folder path is required.");
        }

        if (!SievraConstants.SyncDirections.All.Contains(request.Direction))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid sync direction '{request.Direction}'.");
        }

        if (!SievraConstants.ConflictPolicies.All.Contains(request.ConflictPolicy))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid conflict policy '{request.ConflictPolicy}'.");
        }

        if (!SievraConstants.ResyncModes.All.Contains(request.InitialResyncMode))
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, $"Invalid initial resync mode '{request.InitialResyncMode}'.");
        }

        if (request.SyncIntervalMinutes < 0)
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Sync interval minutes cannot be negative.");
        }

        if (PathOverlapValidator.HasTraversalSegments(request.RemoteSubPath))
        {
            return Result<SyncPairDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Remote subfolder path must be relative and cannot contain traversal segments, drive qualifiers, or invalid characters.");
        }

        if (!PathOverlapValidator.TryNormalizePath(request.LocalPath, out var normalizedLocalPath))
        {
            return Result<SyncPairDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Local folder path '{request.LocalPath}' is invalid.");
        }

        if (!Directory.Exists(normalizedLocalPath))
        {
            return Result<SyncPairDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Local folder '{normalizedLocalPath}' does not exist.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var remote = await db.StorageRemotes
            .FirstOrDefaultAsync(r => r.Id == request.StorageRemoteId, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result<SyncPairDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Selected storage destination was not found.");
        }

        var normalizedRemoteSubPath = (request.RemoteSubPath ?? string.Empty).Replace('\\', '/').Trim('/');
        string? targetRemoteFullPath = null;
        if (string.Equals(remote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(remote.HostDisplay))
        {
            targetRemoteFullPath = RclonePayloadBuilder.BuildRemoteFullPath(
                remote.RcloneRemoteName,
                remote.ProviderType,
                remote.HostDisplay,
                normalizedRemoteSubPath);
            var selfOverlap = PathOverlapValidator.ValidateNoOverlap(
                normalizedLocalPath,
                [(remote.DisplayName, targetRemoteFullPath)]);
            if (selfOverlap.IsFailure)
            {
                return Result<SyncPairDto>.Failure(
                    SievraConstants.ErrorCodes.ConflictOverlap,
                    $"Local folder '{normalizedLocalPath}' cannot overlap its own Local/USB destination '{targetRemoteFullPath}'.");
            }
        }

        var existingPairs = await db.SyncPairs
            .AsNoTracking()
            .Select(p => new
            {
                p.Name,
                p.LocalPath,
                p.RemoteSubPath,
                ProviderType = p.StorageRemote.ProviderType,
                HostDisplay = p.StorageRemote.HostDisplay,
                RcloneRemoteName = p.StorageRemote.RcloneRemoteName
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var protectedExistingPaths = new List<(string Name, string LocalPath)>(existingPairs.Count * 2);
        foreach (var existing in existingPairs)
        {
            protectedExistingPaths.Add((existing.Name, existing.LocalPath));

            if (string.Equals(existing.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(existing.HostDisplay)
                && !PathOverlapValidator.HasTraversalSegments(existing.RemoteSubPath))
            {
                var existingDestPath = RclonePayloadBuilder.BuildRemoteFullPath(
                    existing.RcloneRemoteName,
                    existing.ProviderType,
                    existing.HostDisplay,
                    existing.RemoteSubPath);
                protectedExistingPaths.Add(($"{existing.Name} (Local/USB destination)", existingDestPath));
            }
        }

        var overlapValidation = PathOverlapValidator.ValidateNoOverlap(normalizedLocalPath, protectedExistingPaths);
        if (overlapValidation.IsFailure)
        {
            return Result<SyncPairDto>.Failure(overlapValidation.Error!);
        }

        if (targetRemoteFullPath is not null)
        {
            var remoteDestOverlap = PathOverlapValidator.ValidateNoOverlap(targetRemoteFullPath, protectedExistingPaths);
            if (remoteDestOverlap.IsFailure)
            {
                return Result<SyncPairDto>.Failure(
                    SievraConstants.ErrorCodes.ConflictOverlap,
                    $"Local/USB destination '{targetRemoteFullPath}' cannot overlap existing sync pair path: {remoteDestOverlap.Error!.Message}");
            }
        }

        var folderName = Path.GetFileName(normalizedLocalPath);
        if (string.IsNullOrWhiteSpace(folderName))
        {
            folderName = normalizedLocalPath.TrimEnd('\\', ':');
        }

        var normalizedDirection = request.Direction.ToLowerInvariant();
        var isBisync = normalizedDirection == SievraConstants.SyncDirections.Bisync;

        var entity = new SyncPair
        {
            Id = Guid.NewGuid(),
            StorageRemoteId = remote.Id,
            StorageRemote = remote,
            Name = folderName,
            LocalPath = normalizedLocalPath,
            RemoteSubPath = (request.RemoteSubPath ?? string.Empty).Replace('\\', '/').Trim('/'),
            Direction = normalizedDirection,
            ConflictPolicy = request.ConflictPolicy.ToLowerInvariant(),
            InitialResyncMode = request.InitialResyncMode.ToLowerInvariant(),
            AutoWatchIgnoreFiles = true,
            EnabledIgnoreTypesJson = JsonSerializer.Serialize(SievraConstants.SupportedIgnoreFiles),
            SyncIntervalMinutes = request.SyncIntervalMinutes,
            IsEnabled = true,
            IsPaused = false,
            RequiresResync = isBisync,
            SavedFilterHash = null,
            LastStatus = SievraConstants.SyncPairStatuses.Pending,
            CreatedUtc = clock.UtcNow
        };

        db.SyncPairs.Add(entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var (compiled, _) = SyncPairMappingHelpers.BuildFilterSnapshot(entity, filterCompiler);
        await filterCompiler.WriteFilterFileAtomicallyAsync(entity.Id, compiled.FilterText, ct).ConfigureAwait(false);

        await watcherCoordinator.RefreshWatchersAsync(ct).ConfigureAwait(false);

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Created sync pair '{entity.Name}' ({entity.LocalPath} -> {remote.DisplayName}:{entity.RemoteSubPath}, mode={entity.Direction}).");

        if (request.TriggerInitialSync)
        {
            await syncOrchestrator.EnqueueAsync(entity.Id, forceResync: isBisync, ct).ConfigureAwait(false);
        }

        stateNotifier.NotifyStateChanged();
        return Result<SyncPairDto>.Success(SyncPairMappingHelpers.ToDto(entity, filterCompiler));
    }
}
