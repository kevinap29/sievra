using System.Text.Json;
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

public sealed class AddOAuthRemoteHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneRcClient rcClient,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ISystemClock clock)
    : IRequestHandler<AddOAuthRemoteCommand, Result<RemoteDto>>
{
    public async Task<Result<RemoteDto>> HandleAsync(
        AddOAuthRemoteCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Display name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.TokenJson) || !IsValidJsonObject(request.TokenJson))
        {
            return Result<RemoteDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Valid OAuth2 token JSON is required.");
        }

        var remoteName = RemoteMappingHelpers.GenerateRcloneRemoteName(SievraConstants.ProviderTypes.Drive, request.DisplayName);
        var payload = RclonePayloadBuilder.BuildDriveConfigCreatePayload(
            remoteName,
            request.TokenJson.Trim(),
            request.CustomClientId,
            request.CustomClientSecret);

        var createResult = await rcClient.CreateConfigAsync(payload, ct).ConfigureAwait(false);
        if (createResult.IsFailure)
        {
            return Result<RemoteDto>.Failure(createResult.Error!);
        }

        var now = clock.UtcNow;
        var aboutResult = await rcClient.GetAboutOrFsInfoAsync($"{remoteName}:", ct).ConfigureAwait(false);

        var entity = new StorageRemote
        {
            Id = Guid.NewGuid(),
            DisplayName = request.DisplayName.Trim(),
            RcloneRemoteName = remoteName,
            ProviderType = SievraConstants.ProviderTypes.Drive,
            HostDisplay = string.IsNullOrWhiteSpace(request.AccountEmail) ? "Google Drive" : request.AccountEmail.Trim(),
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

        logBuffer.Add(SievraConstants.LogLevels.Info, $"Added Google Drive destination '{entity.DisplayName}' ({entity.RcloneRemoteName}).");
        stateNotifier.NotifyStateChanged();

        return Result<RemoteDto>.Success(RemoteMappingHelpers.ToDto(entity, 0));
    }

    private static bool IsValidJsonObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }
}
