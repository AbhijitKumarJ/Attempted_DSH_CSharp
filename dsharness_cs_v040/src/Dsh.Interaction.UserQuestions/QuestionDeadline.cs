namespace Dsh.Interaction.UserQuestions;

/// <summary>
/// Host deadline for a blocking user question. Ported from
/// <c>@deepseek-ai/dsh-user-questions/question-deadline</c>.
/// Observing remaining time never pauses the timer; <see cref="Hold"/> disables expiry permanently.
/// </summary>
public sealed class QuestionDeadline : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Timer _timer;
    private readonly long _expiresAtMs;
    private readonly Exception _expiredReason;
    private bool _held;
    private bool _closedFlag;
    private Exception? _closeReason;

    public QuestionDeadline(TimeSpan timeout, Exception expiredReason)
    {
        ArgumentNullException.ThrowIfNull(expiredReason);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        _expiredReason = expiredReason;
        _expiresAtMs = Environment.TickCount64 + (long)Math.Ceiling(timeout.TotalMilliseconds);
        _timer = new Timer(_ => Close(_expiredReason), null, timeout, Timeout.InfiniteTimeSpan);
    }

    public CancellationToken Token => _closed.Token;

    public bool IsHeld
    {
        get
        {
            lock (_gate)
                return _held;
        }
    }

    public Exception? CloseReason
    {
        get
        {
            lock (_gate)
                return _closeReason;
        }
    }

    public TimeSpan Remaining
    {
        get
        {
            var left = _expiresAtMs - Environment.TickCount64;
            return left <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(left);
        }
    }

    public void CheckExpiry()
    {
        var shouldClose = false;
        lock (_gate)
        {
            if (!_held && !_closedFlag && Environment.TickCount64 >= _expiresAtMs)
                shouldClose = true;
        }
        if (shouldClose)
            Close(_expiredReason);
    }

    public bool Hold()
    {
        CheckExpiry();
        lock (_gate)
        {
            if (_closedFlag)
                return false;
            _held = true;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    public void Close(Exception reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var cancel = false;
        lock (_gate)
        {
            if (_closedFlag)
                return;
            _closedFlag = true;
            _closeReason = reason;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            cancel = true;
        }

        if (cancel)
        {
            try
            {
                _closed.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }
    }

    public void Dispose()
    {
        Close(new OperationCanceledException("Question deadline disposed."));
        _timer.Dispose();
        _closed.Dispose();
    }
}
