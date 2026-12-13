using System.Runtime.Versioning;
using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.App.Platforms.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsStartupRegistrationService(ILogger<WindowsStartupRegistrationService> logger)
    : IStartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sievra";

    public bool IsSupported => OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(Environment.ProcessPath);

    public bool IsEnabled()
    {
        if (!IsSupported)
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var rawValue = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(rawValue);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            logger.LogWarning(ex, "Unable to read HKCU Run registry key for Start with Windows status.");
            return false;
        }
    }

    public Result SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Start with Windows is only supported on Windows.");
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.AccessDenied,
                    "Unable to open HKCU startup registry key.");
            }

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    return Result.Failure(
                        SievraConstants.ErrorCodes.ValidationFailed,
                        "Unable to determine Sievra executable path for Windows startup registration.");
                }

                var command = $"\"{exePath}\" --autostart";
                key.SetValue(ValueName, command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return Result.Success();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Registry permission denied while updating Start with Windows setting.");
            return Result.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Windows denied access to update startup registration: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update Windows startup registration.");
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Failed to update Start with Windows setting: {ex.Message}");
        }
    }
}
