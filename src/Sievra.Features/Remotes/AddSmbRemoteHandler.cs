using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class AddSmbRemoteHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneRcClient rcClient,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ISystemClock clock)
    : IRequestHandler<AddSmbRemoteCommand, Result<RemoteDto>>
{
    public async Task<Result<RemoteDto>> HandleAsync(
        AddSmbRemoteCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Display name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Host))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "SMB host or IP address is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ShareName))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "SMB share name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Username))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "SMB username is required.");
        }

        if (request.Port is < 0 or > 65535)
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "SMB port must be between 1 and 65535.");
        }

        var port = request.Port > 0 ? request.Port : 445;
        var host = request.Host.Trim().Trim('\\', '/');
        var share = request.ShareName.Trim().Trim('\\', '/');
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(share))
        {
            return Result<RemoteDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Valid SMB host and share name are required.");
        }

        var hostDisplay = $@"\\{host}\{share}";
        var remoteName = RemoteMappingHelpers.GenerateRcloneRemoteName(SievraConstants.ProviderTypes.Smb, request.DisplayName);

        var payload = RclonePayloadBuilder.BuildSmbConfigCreatePayload(
            remoteName,
            host,
            port,
            request.Username,
            request.Password ?? string.Empty,
            request.Domain);

        var createResult = await rcClient.CreateConfigAsync(payload, ct).ConfigureAwait(false);
        if (createResult.IsFailure)
        {
            return Result<RemoteDto>.Failure(createResult.Error!);
        }

        var now = clock.UtcNow;
        var fsSpec = RclonePayloadBuilder.BuildRemoteRootFsSpec(remoteName, SievraConstants.ProviderTypes.Smb, hostDisplay);
        var aboutResult = await rcClient.GetAboutOrFsInfoAsync(fsSpec, ct).ConfigureAwait(false);

        var entity = new StorageRemote
        {
            Id = Guid.NewGuid(),
            DisplayName = request.DisplayName.Trim(),
            RcloneRemoteName = remoteName,
            ProviderType = SievraConstants.ProviderTypes.Smb,
            HostDisplay = hostDisplay,
            SupportsQuota = aboutResult.IsSuccess && aboutResult.Value!.SupportsQuota,
            QuotaTotalBytes = aboutResult.IsSuccess ? aboutResult.Value!.TotalBytes : null,
            QuotaUsedBytes = aboutResult.IsSuccess ? aboutResult.Value!.UsedBytes : null,
            IsEncrypted = false,
            Status = aboutResult.IsSuccess ? SievraConstants.RemoteStatuses.Connected : SievraConstants.RemoteStatuses.Error,
            LastError = aboutResult.IsFailure ? aboutResult.Error!.Message : null,
            LastCheckedUtc = now,
            CreatedUtc = now
        };

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.StorageRemotes.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { await rcClient.DeleteConfigAsync(remoteName, CancellationToken.None).ConfigureAwait(false); } catch { /* best-effort rollback */ }
            throw;
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Added NAS SMB destination '{entity.DisplayName}' ({hostDisplay}).");
        stateNotifier.NotifyStateChanged();

        return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(entity, 0));
    }
}
