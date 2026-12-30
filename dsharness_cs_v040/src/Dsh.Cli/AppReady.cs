namespace Dsh.Cli;

public interface IAppReady
{
    IDisposable OnReady(Action listener);
}

/// <summary>Launcher-owned post-boot readiness gate; listeners fire at most once.</summary>
public sealed class AppReadyGate : IAppReady
{
    private readonly Lock _gate = new();
    private readonly List<Action> _listeners = [];
    private bool _ready;

    public IDisposable OnReady(Action listener)
    {
        bool fireNow;
        lock (_gate)
        {
            fireNow = _ready;
            if (!fireNow) _listeners.Add(listener);
        }

        if (fireNow)
        {
            Invoke(listener);
            return Noop.Instance;
        }

        return new Token(this, listener);
    }

    public void Commit()
    {
        Action[] snapshot;
        lock (_gate)
        {
            if (_ready) return;
            _ready = true;
            snapshot = [.. _listeners];
            _listeners.Clear();
        }

        foreach (var listener in snapshot)
            Invoke(listener);
    }

    private static void Invoke(Action listener)
    {
        try { listener(); } catch { }
    }

    private void Remove(Action listener)
    {
        lock (_gate) _listeners.Remove(listener);
    }

    private sealed class Token(AppReadyGate gate, Action listener) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                gate.Remove(listener);
        }
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}
