using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Rclone;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class AuthorizeGoogleDriveHandler(IRcloneOAuthService oauthService)
    : IRequestHandler<AuthorizeGoogleDriveCommand, Result<OAuthTokenResultDto>>
{
    public Task<Result<OAuthTokenResultDto>> HandleAsync(
        AuthorizeGoogleDriveCommand request,
        CancellationToken ct = default)
        => oauthService.AuthorizeGoogleDriveAsync(request.CustomClientId, request.CustomClientSecret, ct);
}
