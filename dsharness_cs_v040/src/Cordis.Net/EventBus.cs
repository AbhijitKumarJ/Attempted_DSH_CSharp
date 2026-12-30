namespace Cordis.Net;

public interface IFilterCarrier
{
    bool Matches(HarnessContext listenerContext);
}

public readonly record struct EventOptions(bool Prepend = false, bool Global = false);

public sealed record EventKey<TArgs>(string Name);
public sealed record EventKey<TArgs, TResult>(string Name);

internal sealed record HookEntry(
    HarnessContext OwnerContext,
    Delegate Callback,
    EventOptions Options);

public sealed class EventBus
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<HookEntry>> _hooks = new(StringComparer.Ordinal);

    internal EffectHandle Register(HarnessContext owner, string name, Delegate callback, EventOptions options)
    {
        var entry = new HookEntry(owner, callback, options);
        lock (_gate)
        {
            if (!_hooks.TryGetValue(name, out var list))
            {
                list = [];
                _hooks[name] = list;
            }
            if (options.Prepend) list.Insert(0, entry);
            else list.Add(entry);
        }

        return owner.Effect(() =>
        {
            lock (_gate)
            {
                if (_hooks.TryGetValue(name, out var list))
                {
                    list.Remove(entry);
                    if (list.Count == 0) _hooks.Remove(name);
                }
            }
        }, $"event:{name}");
    }

    private List<HookEntry> Snapshot(string name, IFilterCarrier? carrier)
    {
        lock (_gate)
        {
            if (!_hooks.TryGetValue(name, out var list) || list.Count == 0)
                return [];

            if (carrier is null)
                return [.. list];

            var matched = new List<HookEntry>(list.Count);
            foreach (var h in list)
            {
                if (h.Options.Global || carrier.Matches(h.OwnerContext))
                    matched.Add(h);
            }
            return matched;
        }
    }

    /// <summary>Synchronous fire-and-forget with per-listener error containment.</summary>
    public void Emit<TArgs>(EventKey<TArgs> key, TArgs args, IFilterCarrier? carrier = null, Action<Exception>? onError = null)
    {
        foreach (var entry in Snapshot(key.Name, carrier))
        {
            try
            {
                ((Action<TArgs>)entry.Callback)(args);
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
            }
        }
    }

    /// <summary>Awaited fan-out across all matching listeners; aggregates failures.</summary>
    public async Task ParallelAsync<TArgs>(EventKey<TArgs> key, TArgs args, IFilterCarrier? carrier = null)
    {
        var listeners = Snapshot(key.Name, carrier);
        if (listeners.Count == 0) return;

        var tasks = new Task[listeners.Count];
        for (var i = 0; i < listeners.Count; i++)
        {
            tasks[i] = InvokeAsync(listeners[i].Callback, args);
        }

        var all = Task.WhenAll(tasks);
        try
        {
            await all.ConfigureAwait(false);
        }
        catch
        {
            if (all.Exception is { InnerExceptions.Count: > 1 })
                throw all.Exception;
            throw;
        }

        static Task InvokeAsync(Delegate cb, TArgs a)
        {
            try
            {
                return cb switch
                {
                    Func<TArgs, ValueTask> vt => vt(a).AsTask(),
                    Func<TArgs, Task> t => t(a),
                    Action<TArgs> act => RunSync(act, a),
                    _ => throw new InvalidOperationException($"Unsupported parallel listener delegate: {cb.GetType()}")
                };
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        static Task RunSync(Action<TArgs> act, TArgs a) { act(a); return Task.CompletedTask; }
    }

    /// <summary>Sequential awaited dispatch; short-circuits on first non-null/non-false result.</summary>
    public async ValueTask<TResult?> SerialAsync<TArgs, TResult>(EventKey<TArgs, TResult> key, TArgs args, IFilterCarrier? carrier = null)
    {
        foreach (var entry in Snapshot(key.Name, carrier))
        {
            var result = entry.Callback switch
            {
                Func<TArgs, ValueTask<TResult?>> vt => await vt(args).ConfigureAwait(false),
                Func<TArgs, Task<TResult?>> t => await t(args).ConfigureAwait(false),
                Func<TArgs, TResult?> sync => sync(args),
                _ => throw new InvalidOperationException($"Unsupported serial listener delegate: {entry.Callback.GetType()}")
            };

            if (result is not null && result is not false)
                return result;
        }
        return default;
    }

    /// <summary>Synchronous equivalent of SerialAsync; stops on first non-null/non-false result.</summary>
    public TResult? Bail<TArgs, TResult>(EventKey<TArgs, TResult> key, TArgs args, IFilterCarrier? carrier = null)
    {
        foreach (var entry in Snapshot(key.Name, carrier))
        {
            var result = ((Func<TArgs, TResult?>)entry.Callback)(args);
            if (result is not null && result is not false)
                return result;
        }
        return default;
    }

    /// <summary>
    /// Around-middleware chain with single-shot next(). Omitting next() vetoes the inner chain.
    /// </summary>
    public ValueTask<TResult> WaterfallAsync<TArgs, TResult>(
        EventKey<TArgs, TResult> key,
        TArgs args,
        Func<ValueTask<TResult>> inner,
        IFilterCarrier? carrier = null)
    {
        var listeners = Snapshot(key.Name, carrier);
        if (listeners.Count == 0) return inner();

        return DispatchAt(0);

        ValueTask<TResult> DispatchAt(int index)
        {
            if (index >= listeners.Count) return inner();

            var called = 0;
            Func<ValueTask<TResult>> next = () =>
            {
                if (Interlocked.Exchange(ref called, 1) != 0)
                {
                    throw new CordisException(
                        CordisErrorCode.NextCalledMultipleTimes,
                        $"Waterfall listener for '{key.Name}' called next() multiple times.");
                }
                return DispatchAt(index + 1);
            };

            var cb = (Func<TArgs, Func<ValueTask<TResult>>, ValueTask<TResult>>)listeners[index].Callback;
            return cb(args, next);
        }
    }
}
