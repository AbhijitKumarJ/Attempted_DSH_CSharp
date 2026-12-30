namespace Cordis.Net;

public interface IPlugin
{
    string Name { get; }
    IReadOnlyList<string> Inject => [];
    ValueTask ApplyAsync(HarnessContext ctx, object? config);
}

public sealed class DelegatePlugin(
    string name,
    IReadOnlyList<string> inject,
    Func<HarnessContext, object?, ValueTask> apply) : IPlugin
{
    public string Name { get; } = name;
    public IReadOnlyList<string> Inject { get; } = inject;
    public ValueTask ApplyAsync(HarnessContext ctx, object? config) => apply(ctx, config);
}

public sealed class PluginFiber : IAsyncDisposable
{
    private const string InactiveEpoch = "__INACTIVE__";
    private static long _fiberUidSeq;

    private readonly Lock _gate = new();
    private readonly List<EffectHandle> _disposables = [];
    private readonly List<ServiceImpl> _provisions = [];
    private readonly Dictionary<string, ServiceImpl?> _depStore = new(StringComparer.Ordinal);

    private int _revision;
    private string _targetEpoch = InactiveEpoch;
    private string _currentEpoch = InactiveEpoch;
    private Task? _inertia;
    private Exception? _error;

    public long? Uid { get; private set; }
    public string Name { get; }
    public IPlugin? Plugin { get; }
    public HarnessContext Context { get; }
    public HarnessContext? Parent { get; }
    public object? Config { get; private set; }
    public FiberState State { get; private set; }
    public IReadOnlyList<string> Inject { get; }

    internal IReadOnlyDictionary<string, ServiceImpl>? Committed { get; private set; }
    internal IReadOnlyList<ServiceImpl> Provisions
    {
        get { lock (_gate) return [.. _provisions]; }
    }

    internal PluginFiber(HarnessContext rootContext)
    {
        Uid = 0;
        Name = "root";
        Context = rootContext;
        Inject = [];
        State = FiberState.Active;
        _currentEpoch = "0";
        _targetEpoch = "0";
    }

    internal PluginFiber(HarnessContext parent, IPlugin plugin, object? config)
    {
        Uid = Interlocked.Increment(ref _fiberUidSeq);
        Parent = parent;
        Plugin = plugin;
        Name = plugin.Name;
        Config = config;
        Inject = plugin.Inject;
        State = FiberState.Pending;
        Context = parent.CreateChildForFiber(this);

        foreach (var dep in Inject)
            _depStore[dep] = null;
    }

    public void AssertActive()
    {
        if (Uid is null || State is FiberState.Unloading or FiberState.Disposed)
            throw new CordisException(CordisErrorCode.InactiveEffect, $"Cannot create effect on inactive fiber '{Name}'.");
    }

    internal EffectHandle RegisterEffect(Func<ValueTask> disposeBody, string label)
    {
        AssertActive();
        EffectHandle? handle = null;
        handle = new EffectHandle(async () =>
        {
            lock (_gate) { _disposables.Remove(handle!); }
            await disposeBody().ConfigureAwait(false);
        }, label);

        lock (_gate) { _disposables.Add(handle); }
        return handle;
    }

    internal void TrackProvision(ServiceImpl impl)
    {
        lock (_gate) { _provisions.Add(impl); }
    }

    internal void UntrackProvision(ServiceImpl impl)
    {
        lock (_gate) { _provisions.Remove(impl); }
    }

    internal void Start()
    {
        RefreshDependencies();
        RefreshEpoch();
    }

    internal void OnDependencyChanged(string serviceName)
    {
        if (Uid is null || !Inject.Contains(serviceName)) return;

        var token = Context.GetIsolationToken(serviceName);
        var impl = Context.Root.Services.TryGet(serviceName, token);
        lock (_gate)
        {
            _depStore[serviceName] = impl is { IsAvailable: true } ? impl : null;
        }
        RefreshEpoch();
    }

    private void RefreshDependencies()
    {
        foreach (var dep in Inject)
        {
            var token = Context.GetIsolationToken(dep);
            var impl = Context.Root.Services.TryGet(dep, token);
            lock (_gate)
            {
                _depStore[dep] = impl is { IsAvailable: true } ? impl : null;
            }
        }
    }

    internal void RefreshEpoch()
    {
        string nextEpoch;
        lock (_gate)
        {
            if (_error is not null || Uid is null) return;

            var sb = new System.Text.StringBuilder(_revision.ToString());
            var active = true;
            foreach (var dep in Inject)
            {
                if (!_depStore.TryGetValue(dep, out var impl) || impl is null || !impl.IsAvailable)
                {
                    active = false;
                    break;
                }
                sb.Append(':').Append(impl.Uid);
            }
            nextEpoch = active ? sb.ToString() : InactiveEpoch;
        }

        SetTargetEpoch(nextEpoch);
    }

    private void SetTargetEpoch(string nextEpoch)
    {
        lock (_gate)
        {
            _targetEpoch = nextEpoch;
            if (_inertia is not null) return;
            if (_currentEpoch == _targetEpoch) return;
            StartInertiaLocked();
        }
    }

    private void StartInertiaLocked()
    {
        var task = RunInertiaLoopAsync();
        if (!task.IsCompleted || task.IsFaulted)
            _inertia = task;
    }

    private async Task RunInertiaLoopAsync()
    {
        try
        {
            while (true)
            {
                string target;
                string current;
                lock (_gate)
                {
                    target = _targetEpoch;
                    current = _currentEpoch;
                    if (target == current)
                    {
                        _inertia = null;
                        return;
                    }
                }

                if (current != InactiveEpoch)
                {
                    await UnloadAsync().ConfigureAwait(false);
                    lock (_gate) { _currentEpoch = InactiveEpoch; }
                    continue;
                }

                if (target != InactiveEpoch)
                {
                    await LoadAsync(target).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            lock (_gate) { _inertia = null; }
            throw;
        }
    }

    private async Task LoadAsync(string epoch)
    {
        Dictionary<string, ServiceImpl> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, ServiceImpl>(StringComparer.Ordinal);
            foreach (var dep in Inject)
            {
                if (!_depStore.TryGetValue(dep, out var impl) || impl is null)
                {
                    _currentEpoch = InactiveEpoch;
                    SetState(FiberState.Pending);
                    return;
                }
                snapshot[dep] = impl;
            }
            Committed = snapshot;
            SetState(FiberState.Loading);
        }

        foreach (var impl in snapshot.Values)
            impl.AddDependent(this);

        try
        {
            await Plugin!.ApplyAsync(Context, Config).ConfigureAwait(false);

            bool superseded;
            lock (_gate)
            {
                superseded = _targetEpoch != epoch;
                _currentEpoch = epoch;
                if (!superseded) SetState(FiberState.Active);
            }

            if (!superseded)
                NotifyOwnProvisions();
        }
        catch (Exception ex)
        {
            bool isCurrent;
            lock (_gate)
            {
                isCurrent = _targetEpoch == epoch;
                _currentEpoch = epoch;
                if (isCurrent)
                {
                    _error = ex;
                    _targetEpoch = InactiveEpoch;
                    SetState(FiberState.Failed);
                }
            }

            await UnloadAsync(keepFailedState: isCurrent).ConfigureAwait(false);
            lock (_gate) { _currentEpoch = InactiveEpoch; }
        }
    }

    private async Task UnloadAsync(bool keepFailedState = false)
    {
        var wasActive = State == FiberState.Active;
        SetState(FiberState.Unloading);

        if (wasActive)
            NotifyOwnProvisions();

        List<Exception>? errors = null;
        try
        {
            while (true)
            {
                List<ServiceImpl> currentProvisions;
                lock (_gate) { currentProvisions = [.. _provisions]; }

                var waitTasks = currentProvisions
                    .Select(p => p.WaitForDependentsToDrainAsync())
                    .Where(t => !t.IsCompleted)
                    .ToList();

                if (waitTasks.Count == 0) break;
                await Task.WhenAll(waitTasks).ConfigureAwait(false);
            }

            List<EffectHandle> toDispose;
            lock (_gate)
            {
                toDispose = [.. _disposables];
                _disposables.Clear();
            }

            for (var i = toDispose.Count - 1; i >= 0; i--)
            {
                try
                {
                    await toDispose[i].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (errors ??= []).Add(ex);
                }
            }

            IReadOnlyDictionary<string, ServiceImpl>? committed;
            lock (_gate)
            {
                committed = Committed;
                Committed = null;
            }

            if (committed is not null)
            {
                foreach (var impl in committed.Values)
                    impl.RemoveDependent(this);
            }
        }
        finally
        {
            // ADR-005: restore Failed after rollback when keepFailedState is true.
            if (keepFailedState && Uid is not null)
                SetState(FiberState.Failed);
            else
                SetState(Uid is null ? FiberState.Disposed : FiberState.Pending);
        }

        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void NotifyOwnProvisions()
    {
        List<ServiceImpl> provisions;
        lock (_gate) { provisions = [.. _provisions]; }
        foreach (var p in provisions)
            Context.Root.NotifyServiceChanged(p.Name, p.Isolation);
    }

    private void SetState(FiberState next)
    {
        var prev = State;
        if (prev == next) return;
        State = next;
        Context.Root.Events.Emit(CordisEvents.InternalStatus, (this, prev));
    }

    public async Task<PluginFiber> AwaitAsync()
    {
        await WaitForInertiaAsync().ConfigureAwait(false);

        if (_error is not null) throw _error;
        return this;
    }

    public async Task UpdateAsync(object? newConfig)
    {
        AssertActive();
        lock (_gate)
        {
            Config = newConfig;
            _error = null;
            _revision++;
        }
        RefreshDependencies();
        RefreshEpoch();
        await AwaitAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (Uid is null) return;
            Uid = null;
            _error = null;
            _targetEpoch = InactiveEpoch;
            if (_inertia is null && _currentEpoch != InactiveEpoch)
                StartInertiaLocked();
        }

        Context.Root.UntrackFiber(this);

        await WaitForInertiaAsync().ConfigureAwait(false);

        SetState(FiberState.Disposed);
    }

    private async Task WaitForInertiaAsync()
    {
        while (true)
        {
            Task? pending;
            lock (_gate) { pending = _inertia; }
            if (pending is null) break;
            try
            {
                await pending.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_inertia, pending) && pending.IsCompleted)
                        _inertia = null;
                }
            }
        }
    }
}
