using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Platform;

internal sealed class NoOpStartupRegistrationService : IStartupRegistrationService
{
    public bool IsSupported => false;

    public bool IsEnabled() => false;

    public Result SetEnabled(bool enabled) => enabled
        ? Result.Failure(
            SievraConstants.ErrorCodes.ValidationFailed,
            "Start with Windows is not supported in this environment.")
        : Result.Success();
}

internal sealed class NoOpShellExplorerService : IShellExplorerService
{
    public Result OpenFolder(string folderPath) => Result.Failure(
        SievraConstants.ErrorCodes.ValidationFailed,
        "Shell explorer integration is not available in this environment.");
}

internal sealed class NoOpTrayNotificationService : ITrayNotificationService
{
    public void NotifyAlert(string title, string message, bool isError = false)
    {
        // Intentionally no-op outside the Windows desktop host.
    }
}

internal sealed class NoOpAppPreferencesRuntimeSync : IAppPreferencesRuntimeSync
{
    public void ApplyPreferences(AppPreferencesDto preferences)
    {
        // Intentionally no-op outside the Windows desktop host.
    }
}
