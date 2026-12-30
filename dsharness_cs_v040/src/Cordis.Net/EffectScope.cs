namespace Cordis.Net;

/// <summary>
/// Single-shot, idempotent effect disposer. Concurrent callers await the same teardown task.
/// </summary>
public sealed class EffectHandle : IAsyncDisposable
{
    private readonly Func<ValueTask> _disposeBody;
    private readonly Lock _gate = new();
    private Task? _inFlight;

    public string Label { get; }

    internal EffectHandle(Func<ValueTask> disposeBody, string label)
    {
        _disposeBody = disposeBody;
        Label = label;
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        lock (_gate)
        {
            _inFlight ??= RunOnceAsync();
            task = _inFlight;
        }
        return new ValueTask(task);
    }

    private async Task RunOnceAsync() => await _disposeBody().ConfigureAwait(false);
}

/// <summary>
/// Ordered composite effect builder (C# equivalent of Cordis's generator effects).
/// Steps registered before a failure are rolled back in reverse order automatically.
/// </summary>
public sealed class EffectTransaction
{
    private readonly List<Func<ValueTask>> _steps = [];

    public void Add(Action cleanup) => _steps.Add(() => { cleanup(); return ValueTask.CompletedTask; });
    public void Add(Func<ValueTask> cleanup) => _steps.Add(cleanup);
    public void Add(EffectHandle handle) => _steps.Add(handle.DisposeAsync);

    internal async ValueTask RollbackAsync()
    {
        List<Exception>? errors = null;
        for (var i = _steps.Count - 1; i >= 0; i--)
        {
            try
            {
                await _steps[i]().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }
        _steps.Clear();
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }
}
