namespace Sievra.UI.Services;

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record ToastItem(
    Guid Id,
    string Title,
    string Message,
    ToastKind Kind,
    DateTime CreatedUtc);

public sealed class ToastService : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<ToastItem> _toasts = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _timers = [];
    private bool _disposed;

    public event Action? OnChange;

    public IReadOnlyList<ToastItem> Items
    {
        get
        {
            lock (_lock)
            {
                return [.. _toasts];
            }
        }
    }

    public void ShowInfo(string title, string message, int durationMs = 4000)
        => Show(title, message, ToastKind.Info, durationMs);

    public void ShowSuccess(string title, string message, int durationMs = 4000)
        => Show(title, message, ToastKind.Success, durationMs);

    public void ShowWarning(string title, string message, int durationMs = 5000)
        => Show(title, message, ToastKind.Warning, durationMs);

    public void ShowError(string title, string message, int durationMs = 6000)
        => Show(title, message, ToastKind.Error, durationMs);

    public void Show(string title, string message, ToastKind kind = ToastKind.Info, int durationMs = 4000)
    {
        if (_disposed)
        {
            return;
        }

        var item = new ToastItem(Guid.NewGuid(), title, message, kind, DateTime.UtcNow);
        var cts = new CancellationTokenSource();

        lock (_lock)
        {
            if (_disposed)
            {
                cts.Dispose();
                return;
            }

            // Cap visible stack to 5 toasts
            while (_toasts.Count >= 5)
            {
                var oldest = _toasts[0];
                _toasts.RemoveAt(0);
                CancelTimerLocked(oldest.Id);
            }

            _toasts.Add(item);
            _timers[item.Id] = cts;
        }

        NotifyChanged();

        if (durationMs > 0)
        {
            _ = AutoDismissAsync(item.Id, durationMs, cts.Token);
        }
    }

    public void Dismiss(Guid id)
    {
        var removed = false;
        lock (_lock)
        {
            var idx = _toasts.FindIndex(t => t.Id == id);
            if (idx >= 0)
            {
                _toasts.RemoveAt(idx);
                removed = true;
            }

            CancelTimerLocked(id);
        }

        if (removed)
        {
            NotifyChanged();
        }
    }

    private async Task AutoDismissAsync(Guid id, int durationMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(durationMs, ct).ConfigureAwait(false);
            Dismiss(id);
        }
        catch (OperationCanceledException)
        {
            // Dismissed manually or disposed.
        }
    }

    private void CancelTimerLocked(Guid id)
    {
        if (_timers.Remove(id, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private void NotifyChanged()
    {
        var handlers = OnChange;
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
                // Ignore disposed listener exceptions during teardown.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var cts in _timers.Values)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    cts.Dispose();
                }
            }

            _timers.Clear();
            _toasts.Clear();
        }
    }
}
