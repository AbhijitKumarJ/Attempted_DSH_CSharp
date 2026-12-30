namespace Dsh.Cli;

public interface IProcessShutdown
{
    /// <summary>True once any shutdown or interrupt has been accepted.</summary>
    bool IsShuttingDown { get; }

    /// <summary>Completes with the resolved process exit code after graceful disposal finishes.</summary>
    Task<int> WhenCompleted { get; }

    /// <summary>Start or join graceful disposal before completing naturally with <paramref name="code"/>.</summary>
    Task ShutdownAsync(int code);

    /// <summary>
    /// Start graceful disposal followed by exit, or force immediate exit when shutdown is already running.
    /// </summary>
    void Interrupt(int code);
}

/// <summary>Single-flight, bounded shutdown controller shared by signals, EOF and protocol exits.</summary>
public sealed class ProcessShutdown : IProcessShutdown, IDisposable
{
    public const int DefaultTimeoutMs = 5_000;

    private readonly Func<Task> _dispose;
    private readonly Action<int> _forceExit;
    private readonly Action<int> _complete;
    private readonly Action<string> _writeError;
    private readonly int _timeoutMs;

    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<int> _completedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task? _pending;
    private CancellationTokenSource? _timerCts;
    private int _exitCode;
    private bool _completed;
    private bool _forceExited;
    private bool _disposed;

    public ProcessShutdown(
        Func<Task> dispose,
        Action<int>? forceExit = null,
        Action<int>? complete = null,
        Action<string>? writeError = null,
        int timeoutMs = DefaultTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);

        _dispose = dispose;
        _forceExit = forceExit ?? Environment.Exit;
        _complete = complete ?? (code => Environment.ExitCode = code);
        _writeError = writeError ?? (msg => Console.Error.WriteLine(msg));
        _timeoutMs = timeoutMs;
    }

    public bool IsShuttingDown
    {
        get { lock (_gate) return _pending is not null; }
    }

    public Task<int> WhenCompleted => _completedTcs.Task;

    public Task ShutdownAsync(int code) => Start(code, forceAfterDispose: false);

    public void Interrupt(int code)
    {
        lock (_gate)
        {
            if (_pending is not null)
            {
                ForceExitOnceLocked(code);
                return;
            }
        }

        _ = Start(code, forceAfterDispose: true, forceIfPending: true);
    }

    private Task Start(int code, bool forceAfterDispose, bool forceIfPending = false)
    {
        lock (_gate)
        {
            if (_pending is not null)
            {
                // A concurrent shutdown may have won the race between Interrupt's outer
                // check and this lock; the later signal must still escalate.
                if (forceIfPending)
                    ForceExitOnceLocked(code);
                return _pending;
            }

            _exitCode = code;
            _timerCts = new CancellationTokenSource();
            var timerToken = _timerCts.Token;

            _ = RunWatchdogAsync(code, timerToken);
            _pending = RunDisposalAsync(code, forceAfterDispose);
            return _pending;
        }
    }

    private async Task RunWatchdogAsync(int code, CancellationToken timerToken)
    {
        try
        {
            await Task.Delay(_timeoutMs, timerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (_completed || _forceExited)
                return;

            _writeError($"dsh: shutdown timed out after {_timeoutMs}ms; forcing exit ({code}).");
            ForceExitOnceLocked(code);
        }
    }

    private async Task RunDisposalAsync(int code, bool forceAfterDispose)
    {
        var disposeFailed = false;
        try
        {
            await _dispose().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            disposeFailed = true;
            _writeError($"dsh: shutdown cleanup failed: {ex.Message}");
        }
        finally
        {
            CancelWatchdog();
        }

        var finalCode = !forceAfterDispose && disposeFailed && code == 0 ? 1 : code;

        lock (_gate)
        {
            if (_forceExited)
                return;

            if (forceAfterDispose)
            {
                _completed = true;
                _exitCode = finalCode;
                _completedTcs.TrySetResult(finalCode);
                ForceExitOnceLocked(finalCode);
                return;
            }

            if (!_completed)
            {
                _completed = true;
                _exitCode = finalCode;
                _complete(finalCode);
                _completedTcs.TrySetResult(finalCode);
            }
        }
    }

    private void ForceExitOnceLocked(int code)
    {
        if (_forceExited)
            return;

        _forceExited = true;
        _exitCode = code;
        CancelWatchdogLocked();
        _completedTcs.TrySetResult(code);
        _forceExit(code);
    }

    private void CancelWatchdog()
    {
        lock (_gate) CancelWatchdogLocked();
    }

    private void CancelWatchdogLocked()
    {
        if (_timerCts is null) return;
        try { _timerCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timerCts.Dispose(); } catch (ObjectDisposedException) { }
        _timerCts = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CancelWatchdogLocked();
        }
    }
}
