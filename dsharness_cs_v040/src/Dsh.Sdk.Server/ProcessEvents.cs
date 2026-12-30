namespace Dsh.Sdk.Server;

public sealed record RuntimeProcessEvent(string Description, DateTimeOffset At);

/// <summary>
/// Records the last process event observed prior to runtime teardown, ported from
/// <c>@deepseek-ai/dsh-sdk-jsonrpc-server/process-events</c>.
/// </summary>
public sealed class ProcessEventRecorder(Func<bool> isUnloading)
{
    public const int FailureTextLimit = 200;

    private readonly Func<bool> _isUnloading = isUnloading ?? throw new ArgumentNullException(nameof(isUnloading));
    private RuntimeProcessEvent? _last;

    public RuntimeProcessEvent? LastEvent => Volatile.Read(ref _last);

    public void Record(string kind, Exception? error = null)
    {
        if (_isUnloading())
            return;

        var description = error is null ? kind : $"{kind}: {FormatFailureText(error)}";
        Volatile.Write(ref _last, new RuntimeProcessEvent(description, DateTimeOffset.UtcNow));
    }

    public static string FormatFailureText(Exception? error)
    {
        if (error is null)
            return string.Empty;

        try
        {
            var text = error.Message ?? error.GetType().Name;
            var newline = text.IndexOf('\n');
            if (newline >= 0)
                text = text[..newline];
            text = text.TrimEnd('\r');
            return text.Length > FailureTextLimit ? text[..FailureTextLimit] : text;
        }
        catch
        {
            return "<unprintable>";
        }
    }
}

/// <summary>
/// Bounded startup wait gate matching v0.4.0 <c>sdk-app</c> <c>startupWaitMs: 5000</c>.
/// Returns immediately when no async startup tasks are registered.
/// </summary>
public sealed class StartupWaiter(int defaultWaitMs = StartupWaiter.DefaultWaitMs)
{
    public const int DefaultWaitMs = 5000;

    private readonly Lock _gate = new();
    private readonly List<Task> _tasks = [];

    public int DefaultTimeoutMs { get; } = Math.Max(0, defaultWaitMs);

    public void Register(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_gate)
            _tasks.Add(task);
    }

    public async Task WaitAsync(int? timeoutMs = null, CancellationToken ct = default)
    {
        Task[] snapshot;
        lock (_gate)
        {
            if (_tasks.Count == 0)
                return;
            snapshot = _tasks.ToArray();
        }

        var wait = timeoutMs ?? DefaultTimeoutMs;
        if (wait <= 0)
            return;

        try
        {
            await Task.WhenAll(snapshot).WaitAsync(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Late-joining startup tasks proceed asynchronously without blocking the first prompt.
        }
    }
}
