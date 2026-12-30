using Cordis.Net;

namespace Dsh.Core.Scope;

public interface IScopeLayer
{
    bool IsEmpty { get; }
}

/// <summary>Insertion-ordered named entry table with automatic effect removal.</summary>
public sealed class NamedEntries<TValue>
{
    private sealed class Box(TValue value) { public TValue Value { get; } = value; }

    private readonly Lock _gate = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, Box> _map = new(StringComparer.Ordinal);

    public bool IsEmpty { get { lock (_gate) return _map.Count == 0; } }

    public EffectHandle Set(HarnessContext ownerCtx, string name, TValue value, Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(ownerCtx);
        ArgumentNullException.ThrowIfNull(name);
        ownerCtx.Fiber.AssertActive();

        var box = new Box(value);
        lock (_gate)
        {
            if (!_map.ContainsKey(name))
                _order.Add(name);
            _map[name] = box;
        }
        onChanged?.Invoke();

        return ownerCtx.Effect(() =>
        {
            var removed = false;
            lock (_gate)
            {
                if (_map.TryGetValue(name, out var current) && ReferenceEquals(current, box))
                {
                    _map.Remove(name);
                    _order.Remove(name);
                    removed = true;
                }
            }
            if (removed) onChanged?.Invoke();
        }, $"named-entry:{name}");
    }

    public IReadOnlyList<KeyValuePair<string, TValue>> Snapshot()
    {
        lock (_gate)
        {
            var list = new List<KeyValuePair<string, TValue>>(_order.Count);
            foreach (var k in _order)
                list.Add(new(k, _map[k].Value));
            return list;
        }
    }
}

/// <summary>Insertion-ordered anonymous entry list with automatic effect removal.</summary>
public sealed class AnonymousEntries<TValue>
{
    private sealed class Box(TValue value) { public TValue Value { get; } = value; }

    private readonly Lock _gate = new();
    private readonly List<Box> _items = [];

    public bool IsEmpty { get { lock (_gate) return _items.Count == 0; } }

    public EffectHandle Add(HarnessContext ownerCtx, TValue value, Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(ownerCtx);
        ownerCtx.Fiber.AssertActive();

        var box = new Box(value);
        lock (_gate) { _items.Add(box); }
        onChanged?.Invoke();

        return ownerCtx.Effect(() =>
        {
            bool removed;
            lock (_gate) { removed = _items.Remove(box); }
            if (removed) onChanged?.Invoke();
        }, "anonymous-entry");
    }

    public IReadOnlyList<TValue> Snapshot()
    {
        lock (_gate) { return _items.Select(b => b.Value).ToList(); }
    }
}

/// <summary>
/// Global layer plus lazily created per-scope layers that garbage-collect themselves when empty.
/// </summary>
public sealed class ScopedLayers<TLayer>(Func<TLayer> factory) where TLayer : class, IScopeLayer
{
    private readonly Func<TLayer> _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    private readonly Lock _gate = new();
    private readonly Dictionary<object, TLayer> _scoped = new(ReferenceEqualityComparer.Instance);

    public TLayer Global { get; } = (factory ?? throw new ArgumentNullException(nameof(factory)))();

    public TLayer GetOrCreateFor(HarnessContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var key = ScopeRuntime.ScopeOf(ctx);
        if (key is null) return Global;

        lock (_gate)
        {
            if (!_scoped.TryGetValue(key, out var layer))
            {
                layer = _factory();
                _scoped[key] = layer;
            }
            return layer;
        }
    }

    public void PruneIfEmpty(object? key)
    {
        if (key is null) return;
        lock (_gate)
        {
            if (_scoped.TryGetValue(key, out var layer) && layer.IsEmpty)
                _scoped.Remove(key);
        }
    }

    /// <summary>
    /// Returns layers ordered from outermost to nearest: [Global, ...ancestors, scopeKey].
    /// </summary>
    public IReadOnlyList<TLayer> LayersFor(object? scopeKey)
    {
        var result = new List<TLayer> { Global };
        if (scopeKey is null) return result;

        var chain = ScopeRuntime.ScopeChainOf(scopeKey);
        lock (_gate)
        {
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (_scoped.TryGetValue(chain[i], out var layer))
                    result.Add(layer);
            }
        }
        return result;
    }

    public int ScopedLayerCount { get { lock (_gate) return _scoped.Count; } }
}
