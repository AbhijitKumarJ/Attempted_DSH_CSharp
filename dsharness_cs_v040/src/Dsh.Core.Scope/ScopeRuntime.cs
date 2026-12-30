using System.Runtime.CompilerServices;
using Cordis.Net;

namespace Dsh.Core.Scope;

public sealed class ScopeHandle : IAsyncDisposable
{
    private readonly PluginFiber _fiber;
    private readonly Action _cleanupParent;

    public object Key { get; }
    public HarnessContext Context { get; }

    internal ScopeHandle(object key, HarnessContext context, PluginFiber fiber, Action cleanupParent)
    {
        Key = key;
        Context = context;
        _fiber = fiber;
        _cleanupParent = cleanupParent;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _fiber.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _cleanupParent();
        }
    }
}

/// <summary>Privileged handle allowing cycle-checked re-parenting (used by blank-session preset recomposition).</summary>
public sealed class ScopeParentBinding
{
    private readonly object _key;
    internal ScopeParentBinding(object key) => _key = key;

    public void Rebind(object newParent)
    {
        ArgumentNullException.ThrowIfNull(newParent);
        ScopeRuntime.LinkScopeParent(_key, newParent);
    }
}

/// <summary>
/// Routing-only event carrier matching global listeners, exact-key listeners,
/// and any listener tagged with an ancestor of Key.
/// </summary>
public sealed class ScopeTarget<TSubject> : IFilterCarrier where TSubject : class
{
    public object? Key { get; }

    internal ScopeTarget(object? key) => Key = key;

    public bool Matches(HarnessContext listenerContext)
    {
        ArgumentNullException.ThrowIfNull(listenerContext);
        var listenerKey = ScopeRuntime.ScopeOf(listenerContext);
        if (listenerKey is null) return true; // Global listeners receive all events.
        if (Key is null) return false;        // Unscoped event does not match a scoped listener.

        foreach (var candidate in ScopeRuntime.ScopeChainOf(Key))
        {
            if (ReferenceEquals(candidate, listenerKey))
                return true;
        }
        return false;
    }
}

public static class ScopeRuntime
{
    private static readonly object ScopeTagKey = new();
    private static readonly Lock ParentGate = new();
    private static readonly ConditionalWeakTable<object, object> ScopeParents = new();

    public static object? ScopeOf(HarnessContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.TryGetTag<object>(ScopeTagKey, out var key) ? key : null;
    }

    /// <summary>Returns [key, parent, grandparent, ...] from nearest to outermost.</summary>
    public static IReadOnlyList<object> ScopeChainOf(object? key)
    {
        if (key is null) return [];

        var chain = new List<object>();
        lock (ParentGate)
        {
            var cursor = key;
            while (cursor is not null)
            {
                chain.Add(cursor);
                ScopeParents.TryGetValue(cursor, out cursor);
            }
        }
        return chain;
    }

    public static ScopeParentBinding BindScopeParent(object key, object parent)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(parent);
        LinkScopeParent(key, parent);
        return new ScopeParentBinding(key);
    }

    internal static void LinkScopeParent(object key, object parent)
    {
        lock (ParentGate)
        {
            object? cursor = parent;
            while (cursor is not null)
            {
                if (ReferenceEquals(cursor, key))
                    throw new InvalidOperationException("dsh-scope: scope parent link would form a cycle.");
                ScopeParents.TryGetValue(cursor, out cursor);
            }
            ScopeParents.AddOrUpdate(key, parent);
        }
    }

    public static void UnbindScopeParent(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (ParentGate) { ScopeParents.Remove(key); }
    }

    /// <summary>
    /// Mints a child Cordis fiber whose Context carries the opaque scope key.
    /// Disposing the returned handle or the parent fiber unwinds all effects and unbinds the scope parent link.
    /// </summary>
    public static ScopeHandle CreateScope(HarnessContext parentCtx, object key, object? parentKey = null)
    {
        ArgumentNullException.ThrowIfNull(parentCtx);
        ArgumentNullException.ThrowIfNull(key);

        if (parentKey is not null)
            LinkScopeParent(key, parentKey);

        try
        {
            HarnessContext? scopedCtx = null;
            var fiber = parentCtx.Plugin($"scope:{key.GetHashCode():x}", [], inner =>
            {
                scopedCtx = inner.WithTag(ScopeTagKey, key);
                // ADR-010: ensure disposing the parent fiber directly also unbinds the scope parent link.
                inner.Effect(() => UnbindScopeParent(key), "scope-unbind");
            });

            // Synchronous delegate plugin finishes immediately on Start().
            fiber.AwaitAsync().GetAwaiter().GetResult();

            return new ScopeHandle(key, scopedCtx!, fiber, () => UnbindScopeParent(key));
        }
        catch
        {
            if (parentKey is not null)
                UnbindScopeParent(key);
            throw;
        }
    }

    public static ScopeTarget<TSubject> Target<TSubject>(object? scopeKey) where TSubject : class =>
        new(scopeKey);

    public static ScopeTarget<TSubject> TargetFromContext<TSubject>(HarnessContext ctx) where TSubject : class =>
        new(ScopeOf(ctx));
}
