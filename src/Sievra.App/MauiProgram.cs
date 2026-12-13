using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Sievra.App.Platforms.Windows;
using Sievra.App.Services;
using Sievra.Contracts.Platform;
using Sievra.Features.DiskExplorer;
using Sievra.Infrastructure;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Paths;
using Sievra.UI.Services;

namespace Sievra.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        builder.UseMauiApp<App>();

        builder.Services.AddMauiBlazorWebView();

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif

        // 1. Unified AppPaths (%LocalAppData%\Sievra)
        var paths = new AppPaths();
        paths.EnsureDirectoriesExist();
        builder.Services.AddSingleton(paths);

        // 2. EF Core 10 + SQLite with IDbContextFactory & per-connection pragma interceptor
        builder.Services.AddSingleton<SqlitePragmaInterceptor>();
        builder.Services.AddDbContextFactory<AppDbContext>((sp, opt) =>
        {
            var interceptor = sp.GetRequiredService<SqlitePragmaInterceptor>();
            opt.UseSqlite($"Data Source={paths.DatabasePath};Mode=ReadWriteCreate;Pooling=True")
               .AddInterceptors(interceptor);
        });

        // 3. Custom Mediator + Scan Vertical Slice Handlers from Sievra.Features
        builder.Services.AddCustomMediator(typeof(GetDrivesHandler).Assembly);

        // 4. Infrastructure Services (SQL Bootstrap, DPAPI, rclone sidecar, Filter Compiler, Watcher, Queue, Scheduler)
        builder.Services.AddSievraInfrastructure();

        // 5. Platform Native Services (override Infrastructure no-op defaults) & UI Services
        builder.Services.AddSingleton<IFolderPickerService, WindowsFolderPickerService>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IStartupRegistrationService, WindowsStartupRegistrationService>());
        builder.Services.Replace(ServiceDescriptor.Singleton<IShellExplorerService, WindowsShellExplorerService>());
        builder.Services.AddSingleton<WindowsTrayService>();
        builder.Services.Replace(ServiceDescriptor.Singleton<ITrayNotificationService>(
            sp => sp.GetRequiredService<WindowsTrayService>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IAppPreferencesRuntimeSync>(
            sp => sp.GetRequiredService<WindowsTrayService>()));
        builder.Services.AddSingleton<IAppUpdateService, VelopackUpdateService>();
        builder.Services.AddSingleton<IExternalLinkService, WindowsExternalLinkService>();
        builder.Services.AddScoped<ToastService>();
        builder.Services.AddSingleton<WorkspaceUiState>();

        return builder.Build();
    }
}
