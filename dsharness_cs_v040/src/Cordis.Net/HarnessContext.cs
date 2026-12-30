using System.Diagnostics.CodeAnalysis;

namespace Cordis.Net;

public static class CordisEvents
{
    public static readonly EventKey<(PluginFiber Fiber, FiberState Previous)> InternalStatus = new("internal/status");
    public static readonly EventKey<(string ServiceName, IsolationToken? Isolation)> InternalService = new("internal/service");
}

public sealed class HarnessContext
{
    private readonly Dictionary<string, IsolationToken> _isolations;
    private readonly Dictionary<object, object> _tags;
    private readonly Lock _fibersGate = new();
    private readonly HashSet<PluginFiber>? _allFibers;

    public HarnessContext Root { get; }
    public PluginFiber Fiber { get; }
    public EventBus Events { get; }
    internal ServiceStore Services { get; }

    /// <summary>Creates a new root Cordis context.</summary>
    public HarnessContext()
    {
        Root = this;
        Events = new EventBus();
        Services = new ServiceStore();
        _isolations = new Dictionary<string, IsolationToken>(StringComparer.Ordinal);
        _tags = [];
        _allFibers = [];
        Fiber = new PluginFiber(this);
    }

    private HarnessContext(
        HarnessContext root,
        PluginFiber fiber,
        Dictionary<string, IsolationToken> isolations,
        Dictionary<object, object> tags)
    {
        Root = root;
        Fiber = fiber;
        Events = root.Events;
        Services = root.Services;
        _isolations = isolations;
        _tags = tags;
    }

    internal HarnessContext CreateChildForFiber(PluginFiber fiber) =>
        new(Root, fiber, new(_isolations, StringComparer.Ordinal), new(_tags));

    /// <summary>Zero-mutation child context isolating a service name under a shared or fresh token.</summary>
    public HarnessContext Isolate(string serviceName, IsolationToken? token = null)
    {
        var next = new Dictionary<string, IsolationToken>(_isolations, StringComparer.Ordinal)
        {
            [serviceName] = token ?? new IsolationToken(serviceName)
        };
        return new HarnessContext(Root, Fiber, next, new(_tags));
    }

    /// <summary>Zero-mutation child context attaching or overriding a typed tag entry.</summary>
    public HarnessContext WithTag(object key, object value)
    {
        var next = new Dictionary<object, object>(_tags) { [key] = value };
        return new HarnessContext(Root, Fiber, new(_isolations, StringComparer.Ordinal), next);
    }

    /// <summary>Attempts to read a typed tag value from this context.</summary>
    public bool TryGetTag<T>(object key, out T? value)
    {
        if (_tags.TryGetValue(key, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }
        value = default;
        return false;
    }

    internal IsolationToken? GetIsolationToken(string serviceName) =>
        _isolations.TryGetValue(serviceName, out var token) ? token : null;

    // --- Plugin Mounting ---

    public PluginFiber Plugin(IPlugin plugin, object? config = null)
    {
        Fiber.AssertActive();
        var child = new PluginFiber(this, plugin, config);
        Root.TrackFiber(child);

        Fiber.RegisterEffect(() => child.DisposeAsync(), $"plugin:{plugin.Name}");

        child.Start();
        return child;
    }

    public PluginFiber Plugin(string name, IReadOnlyList<string> inject, Func<HarnessContext, ValueTask> apply) =>
        Plugin(new DelegatePlugin(name, inject, (ctx, _) => apply(ctx)));

    public PluginFiber Plugin(string name, IReadOnlyList<string> inject, Action<HarnessContext> apply) =>
        Plugin(new DelegatePlugin(name, inject, (ctx, _) => { apply(ctx); return ValueTask.CompletedTask; }));

    // --- Service Provision & Strict Resolution ---

    public EffectHandle Provide<T>(ServiceKey<T> key, T instance, Func<bool>? availabilityCheck = null) where T : class
    {
        Fiber.AssertActive();
        var token = GetIsolationToken(key.Name);
        var impl = Root.Services.Register(key.Name, instance, Fiber, token, availabilityCheck);
        Fiber.TrackProvision(impl);

        if (Fiber.State == FiberState.Active)
            Root.NotifyServiceChanged(key.Name, token);

        return Fiber.RegisterEffect(() =>
        {
            Root.Services.Unregister(impl);
            Fiber.UntrackProvision(impl);
            Root.NotifyServiceChanged(key.Name, token);
            return ValueTask.CompletedTask;
        }, $"provide:{key.Name}");
    }

    public T Get<T>(ServiceKey<T> key) where T : class
    {
        var token = GetIsolationToken(key.Name);

        if (Fiber.Plugin is null)
        {
            var rootImpl = Root.Services.TryGet(key.Name, token)
                ?? throw new CordisException(CordisErrorCode.MissingInjection, $"Service '{key.Name}' is not registered.");
            return BindIfService((T)rootImpl.Value);
        }

        var cursor = Fiber;
        while (cursor is not null)
        {
            if (cursor.Committed is not null && cursor.Committed.TryGetValue(key.Name, out var committed))
                return BindIfService((T)committed.Value);

            foreach (var prov in cursor.Provisions)
            {
                if (prov.Name == key.Name && ReferenceEquals(prov.Isolation, token))
                    return BindIfService((T)prov.Value);
            }

            if (cursor.Inject.Contains(key.Name))
                throw new CordisException(CordisErrorCode.InactiveEffect, $"Cannot get required service '{key.Name}' in inactive fiber '{cursor.Name}'.");

            if (cursor.Parent is null || !ReferenceEquals(cursor.Parent.GetIsolationToken(key.Name), token))
                break;

            cursor = cursor.Parent.Fiber;
        }

        throw new CordisException(CordisErrorCode.MissingInjection, $"Fiber '{Fiber.Name}' cannot access service '{key.Name}' without declaring it in Inject.");
    }

    /// <summary>
    /// Optional reactive service lookup. Checks committed/provisioned services on the current fiber walk
    /// and falls back to <see cref="ServiceStore.TryGet"/>, returning null when absent or unavailable.
    /// </summary>
    public T? TryGet<T>(ServiceKey<T> key) where T : class
    {
        var token = GetIsolationToken(key.Name);

        if (Fiber.Plugin is not null)
        {
            var cursor = Fiber;
            while (cursor is not null)
            {
                if (cursor.Committed is not null && cursor.Committed.TryGetValue(key.Name, out var committed))
                    return BindIfService((T)committed.Value);

                foreach (var prov in cursor.Provisions)
                {
                    if (prov.Name == key.Name && ReferenceEquals(prov.Isolation, token))
                        return BindIfService((T)prov.Value);
                }

                if (cursor.Parent is null || !ReferenceEquals(cursor.Parent.GetIsolationToken(key.Name), token))
                    break;

                cursor = cursor.Parent.Fiber;
            }
        }

        var impl = Root.Services.TryGet(key.Name, token);
        return impl is { IsAvailable: true } ? BindIfService((T)impl.Value) : null;
    }

    public bool TryGet<T>(ServiceKey<T> key, [NotNullWhen(true)] out T? service) where T : class
    {
        service = TryGet(key);
        return service is not null;
    }

    private T BindIfService<T>(T value) where T : class
    {
        if (value is HarnessService svc)
            svc.SetAmbientUseContext(this);
        return value;
    }

    // --- Reversible Effects ---

    public EffectHandle Effect(Action cleanup, string label = "anonymous") =>
        Fiber.RegisterEffect(() => { cleanup(); return ValueTask.CompletedTask; }, label);

    public EffectHandle Effect(Func<ValueTask> cleanup, string label = "anonymous") =>
        Fiber.RegisterEffect(cleanup, label);

    public async ValueTask<EffectHandle> EffectTransactionAsync(Func<EffectTransaction, ValueTask> build, string label = "transaction")
    {
        Fiber.AssertActive();
        var tx = new EffectTransaction();
        try
        {
            await build(tx).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync().ConfigureAwait(false);
            throw;
        }
        return Fiber.RegisterEffect(tx.RollbackAsync, label);
    }

    // --- Event Shorthands ---

    public EffectHandle On<TArgs>(EventKey<TArgs> key, Action<TArgs> listener, EventOptions options = default) =>
        Events.Register(this, key.Name, listener, options);

    public EffectHandle On<TArgs>(EventKey<TArgs> key, Func<TArgs, ValueTask> listener, EventOptions options = default) =>
        Events.Register(this, key.Name, listener, options);

    public EffectHandle On<TArgs, TResult>(EventKey<TArgs, TResult> key, Func<TArgs, Func<ValueTask<TResult>>, ValueTask<TResult>> waterfallListener, EventOptions options = default) =>
        Events.Register(this, key.Name, waterfallListener, options);

    public EffectHandle On<TArgs, TResult>(EventKey<TArgs, TResult> key, Func<TArgs, ValueTask<TResult?>> serialListener, EventOptions options = default) =>
        Events.Register(this, key.Name, serialListener, options);

    public EffectHandle OnBail<TArgs, TResult>(EventKey<TArgs, TResult> key, Func<TArgs, TResult?> bailListener, EventOptions options = default) =>
        Events.Register(this, key.Name, bailListener, options);

    // --- Internal Registry Tracking ---

    private void TrackFiber(PluginFiber fiber)
    {
        lock (_fibersGate) { _allFibers!.Add(fiber); }
    }

    internal void UntrackFiber(PluginFiber fiber)
    {
        lock (_fibersGate) { _allFibers!.Remove(fiber); }
    }

    internal void NotifyServiceChanged(string serviceName, IsolationToken? isolation)
    {
        List<PluginFiber> snapshot;
        lock (_fibersGate) { snapshot = [.. _allFibers!]; }

        foreach (var fiber in snapshot)
        {
            if (ReferenceEquals(fiber.Context.GetIsolationToken(serviceName), isolation))
                fiber.OnDependencyChanged(serviceName);
        }

        Events.Emit(CordisEvents.InternalService, (serviceName, isolation));
    }

    public IReadOnlyList<PluginFiber> GetAllFibers()
    {
        lock (Root._fibersGate) { return [.. Root._allFibers!]; }
    }
}
