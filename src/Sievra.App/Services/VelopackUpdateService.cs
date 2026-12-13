using System.Reflection;
using Microsoft.Extensions.Logging;
using Sievra.App.Platforms.Windows;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;
using Velopack;
using Velopack.Sources;

namespace Sievra.App.Services;

public sealed class VelopackUpdateService : IAppUpdateService
{
    private const string FeedEnvVarName = "SIEVRA_UPDATE_FEED_URL";
    private const string FeedMetadataKey = "Sievra.UpdateFeedUrl";

    private readonly ISievraRuntimeBootstrapper _runtimeBootstrapper;
    private readonly IDaemonLogBuffer _logBuffer;
    private readonly ILogger<VelopackUpdateService> _logger;
    private readonly WindowsTrayService? _trayService;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly UpdateFeedClassification _feedClassification;
    private readonly UpdateManager? _updateManager;

    private UpdateInfo? _pendingUpdate;
    private AppUpdateStatusDto _status;

    public VelopackUpdateService(
        ISievraRuntimeBootstrapper runtimeBootstrapper,
        IDaemonLogBuffer logBuffer,
        ILogger<VelopackUpdateService> logger,
        WindowsTrayService? trayService = null)
    {
        _runtimeBootstrapper = runtimeBootstrapper;
        _logBuffer = logBuffer;
        _logger = logger;
        _trayService = trayService;

        var rawFeed = ResolveConfiguredFeedUrl();
        _feedClassification = UpdateFeedClassifier.Classify(rawFeed);
        _updateManager = TryCreateUpdateManager(_feedClassification, logger);

        var isInstalled = _updateManager?.IsInstalled ?? false;
        var currentVersion = ResolveCurrentVersion(_updateManager);
        var pendingAsset = isInstalled ? _updateManager?.UpdatePendingRestart : null;

        var initialMessage = _feedClassification.Kind switch
        {
            UpdateFeedKind.Invalid => _feedClassification.ErrorMessage,
            UpdateFeedKind.None => isInstalled
                ? "Update feed is not configured for this build."
                : "Running in Dev / Portable mode (no update feed configured).",
            _ => !isInstalled
                ? "Running in Dev / Portable mode. Install via Sievra-win-Setup.exe to enable auto-updates."
                : pendingAsset is not null
                    ? $"Update v{pendingAsset.Version} is downloaded and ready to install."
                    : "Ready to check for updates."
        };

        _status = new AppUpdateStatusDto(
            CurrentVersion: currentVersion,
            IsInstalledViaVelopack: isInstalled,
            IsUpdateFeedConfigured: _feedClassification.Kind is UpdateFeedKind.GitHub or UpdateFeedKind.HttpUrl,
            UpdateFeedDisplay: _feedClassification.NormalizedUrl,
            UpdateAvailable: pendingAsset is not null,
            AvailableVersion: pendingAsset?.Version.ToString(),
            IsChecking: false,
            IsDownloading: false,
            DownloadProgressPercent: pendingAsset is not null ? 100 : 0,
            IsReadyToApply: pendingAsset is not null,
            StatusMessage: initialMessage,
            ErrorMessage: _feedClassification.Kind == UpdateFeedKind.Invalid ? _feedClassification.ErrorMessage : null);
    }

    public AppUpdateStatusDto CurrentStatus => _status;

    public event Action? StatusChanged;

    public async Task<Result<AppUpdateStatusDto>> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_feedClassification.Kind == UpdateFeedKind.Invalid)
            {
                var err = _feedClassification.ErrorMessage ?? "Invalid update feed configuration.";
                SetStatus(_status with
                {
                    IsChecking = false,
                    ErrorMessage = err,
                    StatusMessage = null
                });
                return Result<AppUpdateStatusDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, err);
            }

            if (_feedClassification.Kind == UpdateFeedKind.None || _updateManager is null)
            {
                SetStatus(_status with
                {
                    IsChecking = false,
                    ErrorMessage = null,
                    StatusMessage = "Update feed URL is not configured for this build."
                });
                return Result<AppUpdateStatusDto>.Success(_status);
            }

            if (!_updateManager.IsInstalled)
            {
                SetStatus(_status with
                {
                    IsChecking = false,
                    ErrorMessage = null,
                    StatusMessage = "Running in Dev / Portable mode. Install via Sievra-win-Setup.exe to check & install updates."
                });
                return Result<AppUpdateStatusDto>.Success(_status);
            }

            SetStatus(_status with
            {
                IsChecking = true,
                ErrorMessage = null,
                StatusMessage = "Checking for updates..."
            });

            var updateInfo = await _updateManager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
            _pendingUpdate = updateInfo;

            if (updateInfo is null)
            {
                SetStatus(_status with
                {
                    IsChecking = false,
                    UpdateAvailable = false,
                    AvailableVersion = null,
                    IsReadyToApply = false,
                    DownloadProgressPercent = 0,
                    StatusMessage = $"You are up to date (v{_status.CurrentVersion}).",
                    ErrorMessage = null
                });
                _logBuffer.Add(SievraConstants.LogLevels.Info, $"Velopack update check: up to date (v{_status.CurrentVersion}).");
                return Result<AppUpdateStatusDto>.Success(_status);
            }

            var targetVersion = updateInfo.TargetFullRelease.Version.ToString();
            var alreadyDownloaded = _updateManager.UpdatePendingRestart is { } pending
                && pending.Version == updateInfo.TargetFullRelease.Version;

            SetStatus(_status with
            {
                IsChecking = false,
                UpdateAvailable = true,
                AvailableVersion = targetVersion,
                IsReadyToApply = alreadyDownloaded,
                DownloadProgressPercent = alreadyDownloaded ? 100 : 0,
                StatusMessage = alreadyDownloaded
                    ? $"Update v{targetVersion} is already downloaded and ready to install."
                    : $"Update v{targetVersion} is available.",
                ErrorMessage = null
            });

            _logBuffer.Add(SievraConstants.LogLevels.Info, $"Velopack update available: v{targetVersion} (current v{_status.CurrentVersion}).");
            return Result<AppUpdateStatusDto>.Success(_status);
        }
        catch (OperationCanceledException)
        {
            SetStatus(_status with
            {
                IsChecking = false,
                StatusMessage = "Update check cancelled."
            });
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Velopack update check failed.");
            _logBuffer.Add(SievraConstants.LogLevels.Warn, $"Update check failed: {ex.Message}");
            SetStatus(_status with
            {
                IsChecking = false,
                ErrorMessage = $"Update check failed: {ex.Message}"
            });
            return Result<AppUpdateStatusDto>.Failure("UpdateCheckFailed", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result<AppUpdateStatusDto>> DownloadUpdateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_updateManager is null || !_updateManager.IsInstalled)
            {
                return Result<AppUpdateStatusDto>.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    "Auto-update download is only available in Velopack-installed builds.");
            }

            if (_pendingUpdate is null)
            {
                return Result<AppUpdateStatusDto>.Failure(
                    SievraConstants.ErrorCodes.NotFound,
                    "No pending update found. Check for updates first.");
            }

            var targetVersion = _pendingUpdate.TargetFullRelease.Version.ToString();
            SetStatus(_status with
            {
                IsDownloading = true,
                DownloadProgressPercent = 0,
                ErrorMessage = null,
                StatusMessage = $"Downloading update v{targetVersion}..."
            });

            var lastReportedProgress = -1;
            await _updateManager.DownloadUpdatesAsync(
                _pendingUpdate,
                progress =>
                {
                    var clamped = Math.Clamp(progress, 0, 100);
                    if (clamped != lastReportedProgress)
                    {
                        lastReportedProgress = clamped;
                        SetStatus(_status with
                        {
                            IsDownloading = true,
                            DownloadProgressPercent = clamped,
                            StatusMessage = $"Downloading update v{targetVersion}... {clamped}%"
                        });
                    }
                },
                ct).ConfigureAwait(false);

            SetStatus(_status with
            {
                IsDownloading = false,
                DownloadProgressPercent = 100,
                IsReadyToApply = true,
                UpdateAvailable = true,
                AvailableVersion = targetVersion,
                StatusMessage = $"Update v{targetVersion} downloaded. Ready to restart and install.",
                ErrorMessage = null
            });

            _logBuffer.Add(SievraConstants.LogLevels.Info, $"Downloaded Velopack update v{targetVersion}.");
            return Result<AppUpdateStatusDto>.Success(_status);
        }
        catch (OperationCanceledException)
        {
            SetStatus(_status with
            {
                IsDownloading = false,
                DownloadProgressPercent = 0,
                StatusMessage = "Update download cancelled."
            });
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Velopack update download failed.");
            _logBuffer.Add(SievraConstants.LogLevels.Error, $"Update download failed: {ex.Message}");
            SetStatus(_status with
            {
                IsDownloading = false,
                ErrorMessage = $"Download failed: {ex.Message}"
            });
            return Result<AppUpdateStatusDto>.Failure("UpdateDownloadFailed", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result> ApplyUpdateAndRestartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_updateManager is null || !_updateManager.IsInstalled)
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.ValidationFailed,
                    "Auto-update installation is only available in Velopack-installed builds.");
            }

            var assetToApply = _pendingUpdate?.TargetFullRelease ?? _updateManager.UpdatePendingRestart;
            if (assetToApply is null)
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.NotFound,
                    "No downloaded update is ready to apply.");
            }

            SetStatus(_status with
            {
                StatusMessage = "Stopping rclone daemon and background sync before restarting...",
                ErrorMessage = null
            });

            _logBuffer.Add(
                SievraConstants.LogLevels.Info,
                $"Shutting down rclone sidecar before applying Velopack update v{assetToApply.Version}...");

            // CRITICAL: Always shut down rclone rcd, FileSystemWatcher, queue worker, and remove tray icon BEFORE Velopack swaps files.
            _trayService?.Dispose();
            await _runtimeBootstrapper.ShutdownAsync(ct).ConfigureAwait(false);

            _updateManager.ApplyUpdatesAndRestart(assetToApply);
            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply Velopack update.");
            _logBuffer.Add(SievraConstants.LogLevels.Error, $"Apply update failed: {ex.Message}");
            SetStatus(_status with
            {
                ErrorMessage = $"Failed to apply update: {ex.Message}"
            });
            return Result.Failure("UpdateApplyFailed", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetStatus(AppUpdateStatusDto next)
    {
        _status = next;
        var handlers = StatusChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch
            {
                // Ignore disposed UI subscribers during teardown.
            }
        }
    }

    private static string? ResolveConfiguredFeedUrl()
    {
        var envUrl = Environment.GetEnvironmentVariable(FeedEnvVarName);
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl.Trim();
        }

        var assembly = Assembly.GetEntryAssembly() ?? typeof(VelopackUpdateService).Assembly;
        var metadata = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, FeedMetadataKey, StringComparison.OrdinalIgnoreCase));

        return string.IsNullOrWhiteSpace(metadata?.Value) ? null : metadata.Value.Trim();
    }

    private static UpdateManager? TryCreateUpdateManager(
        UpdateFeedClassification classification,
        ILogger logger)
    {
        try
        {
            return classification.Kind switch
            {
                UpdateFeedKind.GitHub => new UpdateManager(
                    new GithubSource(classification.NormalizedUrl!, accessToken: null, prerelease: false)),
                UpdateFeedKind.HttpUrl => new UpdateManager(classification.NormalizedUrl!),
                _ => null
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to initialize Velopack UpdateManager for feed '{Feed}'.", classification.NormalizedUrl);
            return null;
        }
    }

    private static string ResolveCurrentVersion(UpdateManager? updateManager)
    {
        if (updateManager is { IsInstalled: true, CurrentVersion: not null })
        {
            return updateManager.CurrentVersion.ToString();
        }

        var assembly = Assembly.GetEntryAssembly() ?? typeof(VelopackUpdateService).Assembly;
        var infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plusIdx = infoVersion.IndexOf('+');
            return plusIdx > 0 ? infoVersion[..plusIdx] : infoVersion;
        }

        var version = assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }
}
