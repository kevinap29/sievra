using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.App.Services;

public sealed class WindowsExternalLinkService : IExternalLinkService
{
    private readonly ILogger<WindowsExternalLinkService> _logger;

    public WindowsExternalLinkService(ILogger<WindowsExternalLinkService> logger)
    {
        _logger = logger;
    }

    public async Task<Result> OpenExternalUrlAsync(string url, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!ExternalLinkValidator.TryValidateHttpsUrl(url, out var uri))
        {
            _logger.LogWarning("Blocked attempt to open invalid or non-HTTPS external URL.");
            return Result.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Only valid HTTPS URLs can be opened in the external browser.");
        }

        try
        {
            var opened = await MainThread.InvokeOnMainThreadAsync(() => Launcher.Default.OpenAsync(uri))
                .ConfigureAwait(false);

            if (!opened)
            {
                _logger.LogWarning("OS launcher returned false when opening external URL '{Host}'.", uri.Host);
                return Result.Failure(
                    "ExternalLinkFailed",
                    "Windows could not launch your default browser for this link.");
            }

            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open external URL '{Host}' in default browser.", uri.Host);
            return Result.Failure(
                "ExternalLinkFailed",
                $"Unable to open external link: {ex.Message}");
        }
    }
}
