using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class AddLocalRemoteHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ISystemClock clock)
    : IRequestHandler<AddLocalRemoteCommand, Result<RemoteDto>>
{
    public async Task<Result<RemoteDto>> HandleAsync(
        AddLocalRemoteCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Display name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.FolderPath))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Destination folder path is required.");
        }

        var rawFolderPath = request.FolderPath.Trim();
        if (rawFolderPath.Length == 2 && char.IsLetter(rawFolderPath[0]) && rawFolderPath[1] == ':')
        {
            rawFolderPath += Path.DirectorySeparatorChar;
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(rawFolderPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<RemoteDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Destination folder path '{request.FolderPath}' is invalid.");
        }

        if (!Directory.Exists(normalizedPath))
        {
            return Result<RemoteDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Folder '{normalizedPath}' does not exist or the drive is not connected.");
        }

        var remoteName = RemoteMappingHelpers.GenerateRcloneRemoteName(SievraConstants.ProviderTypes.Local, request.DisplayName);

        var (supportsQuota, totalBytes, usedBytes) = TryReadLocalDriveQuota(normalizedPath);
        var now = clock.UtcNow;

        var entity = new StorageRemote
        {
            Id = Guid.NewGuid(),
            DisplayName = request.DisplayName.Trim(),
            RcloneRemoteName = remoteName,
            ProviderType = SievraConstants.ProviderTypes.Local,
            HostDisplay = normalizedPath,
            SupportsQuota = supportsQuota,
            QuotaTotalBytes = totalBytes,
            QuotaUsedBytes = usedBytes,
            IsEncrypted = false,
            Status = SievraConstants.RemoteStatuses.Connected,
            LastError = null,
            LastCheckedUtc = now,
            CreatedUtc = now
        };

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.StorageRemotes.Add(entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Added Local / USB destination '{entity.DisplayName}' ({normalizedPath}).");
        stateNotifier.NotifyStateChanged();

        return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(entity, 0));
    }

    internal static (bool SupportsQuota, long? TotalBytes, long? UsedBytes) TryReadLocalDriveQuota(string folderPath)
    {
        try
        {
            var root = Path.GetPathRoot(folderPath);
            if (string.IsNullOrWhiteSpace(root))
            {
                return (false, null, null);
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return (false, null, null);
            }

            var total = drive.TotalSize;
            var used = Math.Max(0, total - drive.AvailableFreeSpace);
            return (true, total, used);
        }
        catch
        {
            return (false, null, null);
        }
    }
}
