namespace Cordis.Net;

public sealed record ServiceKey<T>(string Name) where T : class;

/// <summary>Reference-equality token identifying an isolated service scope.</summary>
public sealed class IsolationToken(string name)
{
    public string Name { get; } = name;
    public override string ToString() => $"Isolation({Name})";
}

internal sealed class ServiceImpl
{
    private static long _uidSeq;
    private readonly Lock _gate = new();
    private readonly HashSet<PluginFiber> _dependents = [];
    private TaskCompletionSource? _drainedTcs;

    public long Uid { get; } = Interlocked.Increment(ref _uidSeq);
    public string Name { get; }
    public object Value { get; }
    public PluginFiber OwnerFiber { get; }
    public IsolationToken? Isolation { get; }
    public Func<bool>? AvailabilityCheck { get; }

    public ServiceImpl(
        string name,
        object value,
        PluginFiber ownerFiber,
        IsolationToken? isolation,
        Func<bool>? availabilityCheck = null)
    {
        Name = name;
        Value = value;
        OwnerFiber = ownerFiber;
        Isolation = isolation;
        AvailabilityCheck = availabilityCheck;
    }

    public bool IsAvailable =>
        OwnerFiber.State == FiberState.Active && (AvailabilityCheck is null || AvailabilityCheck());

    public void AddDependent(PluginFiber dependent)
    {
        lock (_gate) { _dependents.Add(dependent); }
    }

    public void RemoveDependent(PluginFiber dependent)
    {
        TaskCompletionSource? toRelease = null;
        lock (_gate)
        {
            _dependents.Remove(dependent);
            if (_dependents.Count == 0 && _drainedTcs is not null)
            {
                toRelease = _drainedTcs;
                _drainedTcs = null;
            }
        }
        toRelease?.TrySetResult();
    }

    public Task WaitForDependentsToDrainAsync()
    {
        lock (_gate)
        {
            if (_dependents.Count == 0) return Task.CompletedTask;
            _drainedTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drainedTcs.Task;
        }
    }
}

internal sealed class ServiceStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Name, IsolationToken? Token), ServiceImpl> _impls = [];

    public ServiceImpl Register(
        string name,
        object value,
        PluginFiber ownerFiber,
        IsolationToken? token,
        Func<bool>? check)
    {
        var key = (name, token);
        lock (_gate)
        {
            if (_impls.ContainsKey(key))
                throw new CordisException(CordisErrorCode.DuplicateService, $"Service '{name}' is already registered in this isolation scope.");

            var impl = new ServiceImpl(name, value, ownerFiber, token, check);
            _impls[key] = impl;
            return impl;
        }
    }

    public bool Unregister(ServiceImpl impl)
    {
        lock (_gate)
        {
            var key = (impl.Name, impl.Isolation);
            if (_impls.TryGetValue(key, out var existing) && ReferenceEquals(existing, impl))
            {
                _impls.Remove(key);
                return true;
            }
            return false;
        }
    }

    public ServiceImpl? TryGet(string name, IsolationToken? token)
    {
        lock (_gate)
        {
            return _impls.TryGetValue((name, token), out var impl) ? impl : null;
        }
    }
}
