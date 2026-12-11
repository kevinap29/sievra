using Sievra.Contracts.Platform;

namespace Sievra.Infrastructure.Sync;

public sealed class DaemonStateNotifier : IDaemonStateNotifier
{
    public event Action? StateChanged;

    public void NotifyStateChanged()
    {
        var handlers = StateChanged;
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
                // Ignore UI callback exceptions from disposed components.
            }
        }
    }
}
