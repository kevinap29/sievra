using Microsoft.Extensions.Logging;
using Sievra.Infrastructure.Sync;

namespace Sievra.App;

public partial class App : Application
{
    private readonly ISievraRuntimeBootstrapper _bootstrapper;
    private readonly ILogger<App> _logger;
    private int _shutdownTriggered;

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

        window.Created += OnWindowCreated;
        window.Destroying += OnWindowDestroying;

        return window;
    }

    private void OnWindowCreated(object? sender, EventArgs e)
    {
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
