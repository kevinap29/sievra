using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.Remotes;

public sealed record RemoteDto(
    Guid Id,
    string DisplayName,
    string RcloneRemoteName,
    string ProviderType,
    string ProviderLabel,
    string? HostDisplay,
    bool SupportsQuota,
    long? QuotaUsedBytes,
    long? QuotaTotalBytes,
    bool IsEncrypted,
    string Status,
    string? LastError,
    DateTime? LastCheckedUtc,
    int ActivePairCount);

public sealed record RemoteFolderDto(string Name, string Path);

public sealed record OAuthTokenResultDto(string TokenJson, string? AccountEmail);

public sealed record GetRemotesQuery() : IRequest<Result<IReadOnlyList<RemoteDto>>>;

public sealed record AuthorizeGoogleDriveCommand(
    string? CustomClientId,
    string? CustomClientSecret) : IRequest<Result<OAuthTokenResultDto>>;

public sealed record AddOAuthRemoteCommand(
    string DisplayName,
    string TokenJson,
    string? AccountEmail,
    string? CustomClientId,
    string? CustomClientSecret) : IRequest<Result<RemoteDto>>;

public sealed record AddSmbRemoteCommand(
    string DisplayName,
    string Host,
    string ShareName,
    int Port,
    string Username,
    string Password,
    string? Domain) : IRequest<Result<RemoteDto>>;

public sealed record AddLocalRemoteCommand(
    string DisplayName,
    string FolderPath) : IRequest<Result<RemoteDto>>;

public sealed record UpdateRemoteCommand(
    Guid Id,
    string DisplayName) : IRequest<Result<RemoteDto>>;

public sealed record TestRemoteConnectionCommand(Guid Id) : IRequest<Result<RemoteDto>>;

public sealed record BrowseRemoteFoldersQuery(
    Guid RemoteId,
    string SubPath) : IRequest<Result<IReadOnlyList<RemoteFolderDto>>>;

public sealed record CreateRemoteFolderCommand(
    Guid RemoteId,
    string SubPath,
    string FolderName) : IRequest<Result<RemoteFolderDto>>;

public sealed record DeleteRemoteCommand(Guid Id) : IRequest<Result>;
