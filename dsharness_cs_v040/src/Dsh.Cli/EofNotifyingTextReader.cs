namespace Dsh.Cli;

/// <summary>
/// Pull-based stdin decorator: protocol transports read verbatim while EOF is observed
/// exactly once, without stealing bytes from ACP or SDK JSON-RPC frames.
/// </summary>
public sealed class EofNotifyingTextReader(TextReader inner) : TextReader
{
    private readonly Lock _gate = new();
    private readonly List<Action> _listeners = [];
    private bool _eofReached;

    public bool IsEofReached
    {
        get { lock (_gate) return _eofReached; }
    }

    public IDisposable OnEof(Action listener)
    {
        bool fireImmediately;
        lock (_gate)
        {
            fireImmediately = _eofReached;
            if (!fireImmediately)
                _listeners.Add(listener);
        }

        if (fireImmediately)
        {
            listener();
            return NoopDisposable.Instance;
        }

        return new Subscription(this, listener);
    }

    public override int Read()
    {
        var ch = inner.Read();
        if (ch < 0) NotifyEof();
        return ch;
    }

    public override int Read(char[] buffer, int index, int count)
    {
        var n = inner.Read(buffer, index, count);
        if (n == 0 && count > 0) NotifyEof();
        return n;
    }

    public override int Read(Span<char> buffer)
    {
        var n = inner.Read(buffer);
        if (n == 0 && buffer.Length > 0) NotifyEof();
        return n;
    }

    public override string? ReadLine()
    {
        var line = inner.ReadLine();
        if (line is null) NotifyEof();
        return line;
    }

    public override async Task<string?> ReadLineAsync()
    {
        var line = await inner.ReadLineAsync().ConfigureAwait(false);
        if (line is null) NotifyEof();
        return line;
    }

    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = await inner.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (line is null) NotifyEof();
        return line;
    }

    public override async Task<int> ReadAsync(char[] buffer, int index, int count)
    {
        var n = await inner.ReadAsync(buffer, index, count).ConfigureAwait(false);
        if (n == 0 && count > 0) NotifyEof();
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (n == 0 && buffer.Length > 0) NotifyEof();
        return n;
    }

    public override int Peek() => inner.Peek();

    private void NotifyEof()
    {
        Action[] snapshot;
        lock (_gate)
        {
            if (_eofReached) return;
            _eofReached = true;
            snapshot = [.. _listeners];
            _listeners.Clear();
        }

        foreach (var cb in snapshot)
        {
            try { cb(); } catch { }
        }
    }

    private void Unsubscribe(Action listener)
    {
        lock (_gate) _listeners.Remove(listener);
    }

    private sealed class Subscription(EofNotifyingTextReader owner, Action listener) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unsubscribe(listener);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
