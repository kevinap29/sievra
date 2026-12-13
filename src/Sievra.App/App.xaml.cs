using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sievra.App.Platforms.Windows;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.UI.Services;

namespace Sievra.App;

public partial class App : Application
{
    private readonly ISievraRuntimeBootstrapper _bootstrapper;
    private readonly IDatabaseInitializer _databaseInitializer;
    private readonly IRcloneDaemonService _daemonService;
    private readonly IFileWatcherCoordinator _watcherCoordinator;
    private readonly IDaemonStateNotifier _daemonStateNotifier;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WorkspaceUiState _uiState;
    private readonly WindowsTrayService _trayService;
    private readonly ILogger<App> _logger;

    private int _shutdownTriggered;

#if WINDOWS
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const long PausedStateRefreshMinIntervalMs = 3000;

    private Microsoft.UI.Xaml.Window? _nativeWindow;
    private Microsoft.UI.Windowing.AppWindow? _appWindow;
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;
    private IntPtr _hwnd;
    private bool _windowConfigured;
    private bool _initialMaximizeApplied;
    private bool _suppressInitialAutoStartActivation = AppLaunchOptions.IsAutoStart;
    private volatile bool _explicitExitRequested;
    private volatile bool _allPairsPaused;
    private int _pausedStateRefreshInFlight;
    private long _lastPausedStateRefreshTickMs;
    private CancellationTokenSource? _activationListenerCts;
#endif

    public App(
        ISievraRuntimeBootstrapper bootstrapper,
        IDatabaseInitializer databaseInitializer,
        IRcloneDaemonService daemonService,
        IFileWatcherCoordinator watcherCoordinator,
        IDaemonStateNotifier daemonStateNotifier,
        IServiceScopeFactory scopeFactory,
        WorkspaceUiState uiState,
        WindowsTrayService trayService,
        ILogger<App> logger)
    {
        InitializeComponent();
        _bootstrapper = bootstrapper;
        _databaseInitializer = databaseInitializer;
        _daemonService = daemonService;
        _watcherCoordinator = watcherCoordinator;
        _daemonStateNotifier = daemonStateNotifier;
        _scopeFactory = scopeFactory;
        _uiState = uiState;
        _trayService = trayService;
        _logger = logger;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage())
        {
            Title = "Sievra",
            Width = 1280,
            Height = 820,
            MinimumWidth = 960,
            MinimumHeight = 640
        };

#if WINDOWS
        window.HandlerChanged += OnWindowHandlerChanged;
#endif
        window.Created += OnWindowCreated;
        window.Destroying += OnWindowDestroying;

        return window;
    }

#if WINDOWS
    private void OnWindowHandlerChanged(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            TryConfigureWindowsShell(window);
        }
    }

    private void TryConfigureWindowsShell(Window window)
    {
        if (_windowConfigured)
        {
            return;
        }

        try
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
            {
                return;
            }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            if (appWindow is null)
            {
                return;
            }

            _nativeWindow = nativeWindow;
            _appWindow = appWindow;
            _hwnd = hwnd;
            _dispatcherQueue = nativeWindow.DispatcherQueue;

            var iconPath = Path.Combine(AppContext.BaseDirectory, "Platforms", "Windows", "appicon.ico");
            if (File.Exists(iconPath))
            {
                appWindow.SetIcon(iconPath);
            }
            else
            {
                _logger.LogDebug("Windows app icon not found at '{IconPath}'. Skipping AppWindow.SetIcon.", iconPath);
            }

            appWindow.Closing += OnAppWindowClosing;
            appWindow.Changed += OnAppWindowChanged;
            nativeWindow.Activated += OnNativeWindowActivated;
            _daemonStateNotifier.StateChanged += HandlePairsStateChanged;
            _uiState.DataMutated += HandlePairsDataMutated;

            _trayService.Initialize(
                onOpen: RestoreAndActivateWindow,
                onTogglePauseAll: HandleTrayTogglePauseAll,
                onOpenPreferences: HandleTrayOpenPreferences,
                onQuit: RequestExplicitQuit,
                onSystemResumed: HandleSystemResumed,
                isAllPausedProvider: () => _allPairsPaused);

            if (AppLaunchOptions.IsAutoStart)
            {
                appWindow.Hide();
                _trayService.SetWindowVisible(false);

                // MAUI calls winuiWnd.Activate() after Created; also schedule a post-launch hide guard
                // on the UI dispatcher in case Activated fires before or alongside initial show.
                _dispatcherQueue?.TryEnqueue(() =>
                {
                    if (_suppressInitialAutoStartActivation && _appWindow is not null)
                    {
                        _appWindow.Hide();
                        _trayService.SetWindowVisible(false);
                    }
                });
            }
            else
            {
                _trayService.SetWindowVisible(appWindow.IsVisible);
            }

            StartSingleInstanceActivationListener();

            _windowConfigured = true;
            window.HandlerChanged -= OnWindowHandlerChanged;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to configure Windows desktop shell integration.");
        }
    }

    private void OnNativeWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (!_suppressInitialAutoStartActivation)
        {
            return;
        }

        _suppressInitialAutoStartActivation = false;

        if (_nativeWindow is not null)
        {
            _nativeWindow.Activated -= OnNativeWindowActivated;
        }

        if (_appWindow is not null)
        {
            _appWindow.Hide();
        }

        _trayService.SetWindowVisible(false);
    }

    private void OnAppWindowChanged(
        Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange)
        {
            _trayService.SetWindowVisible(sender.IsVisible);
        }
    }

    private void OnAppWindowClosing(
        Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (!_explicitExitRequested && _trayService.CurrentPreferences.MinimizeToTray)
        {
            args.Cancel = true;
            sender.Hide();
            _trayService.SetWindowVisible(false);
        }
    }

    private void StartSingleInstanceActivationListener()
    {
        var activationEvent = AppLaunchOptions.ActivationEvent;
        if (activationEvent is null || _activationListenerCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _activationListenerCts = cts;
        var cancelWaitHandle = cts.Token.WaitHandle;

        _ = Task.Factory.StartNew(
            () =>
            {
                var handles = new WaitHandle[] { activationEvent, cancelWaitHandle };
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        var signaledIndex = WaitHandle.WaitAny(handles);
                        if (signaledIndex == 0)
                        {
                            RestoreAndActivateWindow();
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Normal shutdown path.
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Single-instance activation listener exited.");
                }
            },
            cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void RestoreAndActivateWindow()
    {
        var dispatcher = _dispatcherQueue;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.TryEnqueue(() =>
        {
            try
            {
                _suppressInitialAutoStartActivation = false;

                var appWindow = _appWindow;
                var nativeWindow = _nativeWindow;
                if (appWindow is null || nativeWindow is null)
                {
                    return;
                }

                nativeWindow.Activated -= OnNativeWindowActivated;

                appWindow.Show();

                if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                {
                    if (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                    {
                        presenter.Restore();
                    }

                    if (!_initialMaximizeApplied && _trayService.CurrentPreferences.StartMaximized)
                    {
                        presenter.Maximize();
                        _initialMaximizeApplied = true;
                    }
                }

                nativeWindow.Activate();

                if (_hwnd != IntPtr.Zero)
                {
                    ShowWindow(_hwnd, IsIconic(_hwnd) ? SwRestore : SwShow);
                    SetForegroundWindow(_hwnd);
                }

                _trayService.SetWindowVisible(true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to restore and activate main Sievra window.");
            }
        });
    }

    private void TryMaximizeMainWindow()
    {
        var dispatcher = _dispatcherQueue;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.TryEnqueue(() =>
        {
            try
            {
                if (_initialMaximizeApplied || !_trayService.IsWindowVisible)
                {
                    return;
                }

                if (_appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                {
                    presenter.Maximize();
                    _initialMaximizeApplied = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to auto-maximize Sievra window on startup.");
            }
        });
    }

    private void HandleTrayOpenPreferences()
    {
        RestoreAndActivateWindow();
        _uiState.RequestOpenPreferences();
    }

    private void HandleTrayTogglePauseAll()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

                var pairsRes = await mediator.SendAsync(new GetSyncPairsQuery()).ConfigureAwait(false);
                var shouldPause = true;
                if (pairsRes.IsSuccess && pairsRes.Value is not null)
                {
                    var enabledPairs = pairsRes.Value.Where(p => p.IsEnabled).ToList();
                    shouldPause = enabledPairs.Count > 0 && enabledPairs.Any(p => !p.IsPaused);
                }

                var toggleRes = await mediator
                    .SendAsync(new TogglePauseAllSyncPairsCommand(shouldPause))
                    .ConfigureAwait(false);

                if (toggleRes.IsSuccess)
                {
                    _allPairsPaused = shouldPause;
                    Interlocked.Exchange(ref _lastPausedStateRefreshTickMs, Environment.TickCount64);
                    _uiState.NotifyDataMutated();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to toggle pause all sync pairs from system tray.");
            }
        });
    }

    private void HandleSystemResumed()
    {
        try
        {
            _daemonService.NotifySystemResume(TimeSpan.FromSeconds(30));
            _ = Task.Run(async () =>
            {
                try
                {
                    await _watcherCoordinator.RefreshWatchersAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to refresh FileSystemWatchers after Windows resume.");
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while handling Windows power resume event.");
        }
    }

    private void HandlePairsStateChanged()
    {
        _ = Task.Run(() => RefreshAllPausedStateAsync(force: false));
    }

    private void HandlePairsDataMutated()
    {
        _ = Task.Run(() => RefreshAllPausedStateAsync(force: true));
    }

    private async Task RefreshAllPausedStateAsync(bool force)
    {
        if (!force)
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastPausedStateRefreshTickMs);
            if (last != 0 && now - last < PausedStateRefreshMinIntervalMs)
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _pausedStateRefreshInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref _lastPausedStateRefreshTickMs, Environment.TickCount64);

            using var scope = _scopeFactory.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            var res = await mediator.SendAsync(new GetSyncPairsQuery()).ConfigureAwait(false);
            if (res.IsSuccess && res.Value is not null)
            {
                var enabled = res.Value.Where(p => p.IsEnabled).ToList();
                _allPairsPaused = enabled.Count > 0 && enabled.All(p => p.IsPaused);
            }
        }
        catch
        {
            // Ignore transient refresh failures during startup/shutdown.
        }
        finally
        {
            Interlocked.Exchange(ref _pausedStateRefreshInFlight, 0);
        }
    }

    private void RequestExplicitQuit()
    {
        _explicitExitRequested = true;
        CleanupWindowsShell();

        var dispatcher = _dispatcherQueue;
        _ = Task.Run(() =>
        {
            ShutdownRuntimeOnce();

            if (dispatcher is not null)
            {
                if (!dispatcher.TryEnqueue(QuitSafely))
                {
                    QuitSafely();
                }
            }
            else
            {
                QuitSafely();
            }
        });
    }

    private void QuitSafely()
    {
        try
        {
            Quit();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Application.Quit threw during explicit tray exit.");
        }
    }

    private void CleanupWindowsShell()
    {
        _daemonStateNotifier.StateChanged -= HandlePairsStateChanged;
        _uiState.DataMutated -= HandlePairsDataMutated;

        if (_nativeWindow is not null)
        {
            try
            {
                _nativeWindow.Activated -= OnNativeWindowActivated;
            }
            catch
            {
                // Ignore if window is already destroyed.
            }
        }

        if (_appWindow is not null)
        {
            try
            {
                _appWindow.Closing -= OnAppWindowClosing;
                _appWindow.Changed -= OnAppWindowChanged;
            }
            catch
            {
                // Ignore if window is already destroyed.
            }
        }

        if (_activationListenerCts is not null)
        {
            try
            {
                _activationListenerCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                _activationListenerCts.Dispose();
                _activationListenerCts = null;
            }
        }

        _trayService.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
#endif

    private void OnWindowCreated(object? sender, EventArgs e)
    {
#if WINDOWS
        if (sender is Window window)
        {
            TryConfigureWindowsShell(window);
        }
#endif

        // Non-blocking async startup: initialize SQLite + apply desktop preferences fast,
        // then start rclone rcd + Watcher + Scheduler.
        _ = Task.Run(async () =>
        {
            try
            {
                await _databaseInitializer.InitializeAsync().ConfigureAwait(false);

#if WINDOWS
                using (var prefsScope = _scopeFactory.CreateScope())
                {
                    var mediator = prefsScope.ServiceProvider.GetRequiredService<IMediator>();
                    var prefsRes = await mediator.SendAsync(new GetAppPreferencesQuery()).ConfigureAwait(false);
                    if (prefsRes.IsSuccess && prefsRes.Value is not null)
                    {
                        _trayService.ApplyPreferences(prefsRes.Value);

                        if (!AppLaunchOptions.IsAutoStart && prefsRes.Value.StartMaximized)
                        {
                            TryMaximizeMainWindow();
                        }
                    }
                    else if (!AppLaunchOptions.IsAutoStart && _trayService.CurrentPreferences.StartMaximized)
                    {
                        TryMaximizeMainWindow();
                    }
                }

                await RefreshAllPausedStateAsync(force: true).ConfigureAwait(false);
#endif

                await _bootstrapper.StartAsync().ConfigureAwait(false);

#if WINDOWS
                await RefreshAllPausedStateAsync(force: true).ConfigureAwait(false);
#endif
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sievra runtime bootstrapper encountered an error during startup.");
            }
        });
    }

    private void OnWindowDestroying(object? sender, EventArgs e)
    {
#if WINDOWS
        CleanupWindowsShell();
#endif
        ShutdownRuntimeOnce();
    }

    private void ShutdownRuntimeOnce()
    {
        if (Interlocked.Exchange(ref _shutdownTriggered, 1) != 0)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task.Run(() => _bootstrapper.ShutdownAsync(cts.Token)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Graceful shutdown of Sievra runtime bootstrapper did not complete cleanly.");
        }
    }
}
