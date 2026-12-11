using Microsoft.UI.Dispatching;
using Velopack;
using WinRT;

namespace Sievra.App.WinUI;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Must execute first so Velopack handles install, update, and uninstall hooks cleanly.
        VelopackApp.Build().Run();

        ComWrappersSupport.InitializeComWrappers();
        global::Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }
}
