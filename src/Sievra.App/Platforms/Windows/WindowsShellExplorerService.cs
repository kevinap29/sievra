using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.App.Platforms.Windows;

public sealed class WindowsShellExplorerService(ILogger<WindowsShellExplorerService> logger) : IShellExplorerService
{
    public Result OpenFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Folder path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(folderPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Invalid path: {ex.Message}");
        }

        var isDirectory = Directory.Exists(fullPath);
        var isFile = !isDirectory && File.Exists(fullPath);

        if (!isDirectory && !isFile)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Path '{fullPath}' does not exist or the drive is disconnected.");
        }

        try
        {
            var startInfo = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };

            if (isFile)
            {
                startInfo.ArgumentList.Add("/select,");
                startInfo.ArgumentList.Add(fullPath);
            }
            else
            {
                startInfo.ArgumentList.Add(fullPath);
            }

            using var process = Process.Start(startInfo);
            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to launch Windows Explorer for '{Path}'.", fullPath);
            return Result.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Unable to open Windows Explorer: {ex.Message}");
        }
    }
}
