namespace Sievra.App.Platforms.Windows;

public static class AppLaunchOptions
{
    private static readonly Lock SyncRoot = new();
    private static EventWaitHandle? _activationEvent;

    public static bool IsAutoStart { get; private set; }

    public static EventWaitHandle? ActivationEvent
    {
        get
        {
            lock (SyncRoot)
            {
                return _activationEvent;
            }
        }
    }

    public static bool ParseIsAutoStart(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return false;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "/autostart", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void Initialize(string[]? args, EventWaitHandle? activationEvent)
    {
        lock (SyncRoot)
        {
            IsAutoStart = ParseIsAutoStart(args);
            _activationEvent = activationEvent;
        }
    }

    public static void ClearActivationEvent()
    {
        lock (SyncRoot)
        {
            _activationEvent = null;
        }
    }
}
