using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.Settings;

public sealed record AppPreferencesDto(
    bool MinimizeToTray,
    bool StartWithWindows,
    bool StartMaximized,
    bool IsStartupRegistrationSupported);

public sealed record GetAppPreferencesQuery() : IRequest<Result<AppPreferencesDto>>;

public sealed record UpdateAppPreferencesCommand(
    bool MinimizeToTray,
    bool StartWithWindows,
    bool StartMaximized) : IRequest<Result<AppPreferencesDto>>;
