using Microsoft.Extensions.Logging;
using Sievra.Infrastructure.Sync;

namespace Sievra.App;

public partial class App : Application
{
    private readonly ISievraRuntimeBootstrapper _bootstrapper;
    private readonly ILogger<App> _logger;
    private int _shutdownTriggered;
#if WINDOWS
    private bool _windowIconApplied;
#endif

    public App(ISievraRuntimeBootstrapper bootstrapper, ILogger<App> logger)
    {
        InitializeComponent();
        _bootstrapper = bootstrapper;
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
            TryApplyWindowsAppIcon(window);
        }
    }

    private void TryApplyWindowsAppIcon(Window window)
    {
        if (_windowIconApplied)
        {
            return;
        }

        try
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
            {
                return;
            }

            var iconPath = Path.Combine(AppContext.BaseDirectory, "Platforms", "Windows", "appicon.ico");
            if (!File.Exists(iconPath))
            {
                _logger.LogDebug("Windows app icon not found at '{IconPath}'. Skipping AppWindow.SetIcon.", iconPath);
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

            appWindow.SetIcon(iconPath);
            _windowIconApplied = true;
            window.HandlerChanged -= OnWindowHandlerChanged;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to apply custom Windows titlebar/taskbar icon.");
        }
    }
#endif

    private void OnWindowCreated(object? sender, EventArgs e)
    {
#if WINDOWS
        if (sender is Window window)
        {
            TryApplyWindowsAppIcon(window);
        }
#endif

        // Non-blocking async runtime bootstrap (SQLite WAL + rclone rcd + Watcher + Scheduler)
        _ = Task.Run(async () =>
        {
            try
            {
                await _bootstrapper.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sievra runtime bootstrapper encountered an error during startup.");
            }
        });
    }

    private void OnWindowDestroying(object? sender, EventArgs e)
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
