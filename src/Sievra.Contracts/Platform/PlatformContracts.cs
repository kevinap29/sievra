using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Contracts.Platform;

public interface IFolderPickerService
{
    Task<string?> PickFolderAsync(CancellationToken ct = default);
}

public interface IDaemonStateNotifier
{
    event Action? StateChanged;
    void NotifyStateChanged();
}

public sealed record AppUpdateStatusDto(
    string CurrentVersion,
    bool IsInstalledViaVelopack,
    bool IsUpdateFeedConfigured,
    string? UpdateFeedDisplay,
    bool UpdateAvailable,
    string? AvailableVersion,
    bool IsChecking,
    bool IsDownloading,
    int DownloadProgressPercent,
    bool IsReadyToApply,
    string? StatusMessage,
    string? ErrorMessage);

public interface IAppUpdateService
{
    AppUpdateStatusDto CurrentStatus { get; }
    event Action? StatusChanged;
    Task<Result<AppUpdateStatusDto>> CheckForUpdatesAsync(CancellationToken ct = default);
    Task<Result<AppUpdateStatusDto>> DownloadUpdateAsync(CancellationToken ct = default);
    Task<Result> ApplyUpdateAndRestartAsync(CancellationToken ct = default);
}

public interface IExternalLinkService
{
    Task<Result> OpenExternalUrlAsync(string url, CancellationToken ct = default);
}
