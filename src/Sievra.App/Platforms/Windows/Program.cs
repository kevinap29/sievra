using Microsoft.UI.Dispatching;
using Sievra.App.Platforms.Windows;
using Sievra.Contracts;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Paths;
using Velopack;
using WinRT;

namespace Sievra.App.WinUI;

public static class Program
{
    private const string SingleInstanceMutexName = @"Local\Sievra.Desktop.SingleInstance.v1";
    private const string ActivateWindowEventName = @"Local\Sievra.Desktop.ActivateWindow.v1";

    private static readonly Lazy<RollingFileLogWriter> CrashLogWriter =
        new(() => new RollingFileLogWriter(new AppPaths()));

    [STAThread]
    private static void Main(string[] args)
    {
        // Must execute first so Velopack handles install, update, and uninstall hooks cleanly.
        VelopackApp.Build().Run();

        RegisterGlobalCrashHandlers();

        using var singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: SingleInstanceMutexName,
            out var createdNew);

        if (!createdNew)
        {
            TrySignalExistingInstance();
            return;
        }

        using var activationEvent = new EventWaitHandle(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: ActivateWindowEventName);

        AppLaunchOptions.Initialize(args, activationEvent);

        try
        {
            ComWrappersSupport.InitializeComWrappers();
            global::Microsoft.UI.Xaml.Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(
                    DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        finally
        {
            AppLaunchOptions.ClearActivationEvent();
            try
            {
                singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Mutex was already released or not owned by current thread during teardown.
            }
        }
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivateWindowEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    existingEvent.Set();
                }
            }
        }
        catch
        {
            // Best-effort activation signal when primary instance is starting or exiting.
        }
    }

    private static void RegisterGlobalCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            var detail = ex?.ToString() ?? e.ExceptionObject?.ToString() ?? "Unknown unhandled exception";
            WriteCrashDiagnostic("AppDomain.UnhandledException", detail, e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            var detail = e.Exception?.ToString() ?? "Unknown unobserved task exception";
            WriteCrashDiagnostic("TaskScheduler.UnobservedTaskException", detail, isTerminating: false);
            e.SetObserved();
        };
    }

    private static void WriteCrashDiagnostic(string source, string detail, bool isTerminating)
    {
        try
        {
            var scrubbed = DaemonLogBuffer.ScrubSecrets(detail);
            var message = $"[{source}] (Terminating={isTerminating}) {scrubbed}";
            CrashLogWriter.Value.Write(DateTime.Now, SievraConstants.LogLevels.Error, message);
        }
        catch
        {
            // Strictly best-effort crash logging — never throw from crash handler.
        }
    }
}
