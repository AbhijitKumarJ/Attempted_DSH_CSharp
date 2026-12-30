using Cordis.Net;
using Dsh.Core.Scope;

namespace Dsh.Core.Agent;

public sealed class AgentRegistryPlugin : IPlugin
{
    public string Name => "@dsh/agent";
    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ctx.Provide(AgentKeys.Agents, new AgentRegistry(ctx));
        return ValueTask.CompletedTask;
    }
}

public sealed class AgentRegistry(HarnessContext defContext) : HarnessService(defContext)
{
    private sealed class AgentEntry(IAgent agent, ScopeTarget<IAgent> carrier)
    {
        public string Id { get; } = agent.Id;
        public IAgent Agent { get; } = agent;
        public ScopeTarget<IAgent> Carrier { get; } = carrier;
        public bool Announced;
        public bool Announcing;
        public bool DetachRequested;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, AgentEntry> _entries = new(StringComparer.Ordinal);
    private readonly AsyncLocal<IAgent?> _initiator = new();
    private IAgentFactory? _factory;

    public IAgent? CurrentInitiator => _initiator.Value;

    public EffectHandle SetFactory(IAgentFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        lock (_gate)
        {
            if (_factory is not null)
                throw new InvalidOperationException("An AgentFactory is already registered.");
            _factory = factory;
        }

        return UseContext.Effect(() =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_factory, factory)) _factory = null;
            }
        }, "agent-factory");
    }

    public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        IAgentFactory factory;
        lock (_gate)
        {
            factory = _factory ?? throw new InvalidOperationException("No AgentFactory is mounted (mount @dsh/agent-loop).");
        }
        return factory.CreateAsync(options, ct);
    }

    public Task<AgentHandle> ResumeAsync(ResumeAgentOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        IAgentFactory factory;
        lock (_gate)
        {
            factory = _factory ?? throw new InvalidOperationException("No AgentFactory is mounted (mount @dsh/agent-loop).");
        }
        return factory.ResumeAsync(options, ct);
    }

    public IAgent? Get(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        lock (_gate) { return _entries.TryGetValue(sessionId, out var e) ? e.Agent : null; }
    }

    public IReadOnlyList<IAgent> List()
    {
        lock (_gate) { return [.. _entries.Values.Select(e => e.Agent)]; }
    }

    /// <summary>
    /// Inserts an unpublished agent and returns a single-shot detach closure bound to
    /// this exact entry, so a stale disposer can never remove a later replacement.
    /// </summary>
    public Action Enter(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        if (!string.Equals(agent.Id, agent.Session.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"Agent id '{agent.Id}' does not match session id '{agent.Session.Id}'.");

        var entry = new AgentEntry(agent, ScopeRuntime.Target<IAgent>(agent));
        lock (_gate)
        {
            if (_entries.ContainsKey(entry.Id))
                throw new InvalidOperationException($"Agent '{entry.Id}' is already live.");
            _entries[entry.Id] = entry;
        }

        var active = 1;
        return () =>
        {
            if (Interlocked.Exchange(ref active, 0) == 0)
                return;
            RequestDetach(entry);
        };
    }

    public async Task AnnounceCreatedAsync(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentEntry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(agent.Id, out var found) || !ReferenceEquals(found.Agent, agent))
                throw new InvalidOperationException($"Agent '{agent.Id}' is not live in this registry.");
            if (found.Announced || found.Announcing)
                throw new InvalidOperationException($"Agent '{agent.Id}' was already announced.");

            // Mark before dispatch so a throwing created listener still gets a paired disposed.
            found.Announcing = true;
            found.Announced = true;
            entry = found;
        }

        try
        {
            await DefContext.Root.Events.SerialAsync(AgentKeys.Created, entry.Agent, entry.Carrier).ConfigureAwait(false);
        }
        finally
        {
            bool shouldDetach;
            lock (_gate)
            {
                entry.Announcing = false;
                shouldDetach = entry.DetachRequested;
                entry.DetachRequested = false;
            }

            if (shouldDetach)
                DetachEntered(entry);
        }
    }

    /// <summary>Convenience detach by live agent instance.</summary>
    public bool Leave(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentEntry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(agent.Id, out entry) || !ReferenceEquals(entry.Agent, agent))
                return false;
        }

        RequestDetach(entry);
        return true;
    }

    private void RequestDetach(AgentEntry entry)
    {
        lock (_gate)
        {
            if (entry.Announcing)
            {
                entry.DetachRequested = true;
                return;
            }
        }

        DetachEntered(entry);
    }

    private void DetachEntered(AgentEntry entry)
    {
        bool shouldEmitDisposed;
        lock (_gate)
        {
            if (!_entries.TryGetValue(entry.Id, out var current) || !ReferenceEquals(current, entry))
                return;

            _entries.Remove(entry.Id);
            shouldEmitDisposed = entry.Announced;
        }

        if (!shouldEmitDisposed)
            return;

        try
        {
            DefContext.Root.Events.Emit(
                AgentKeys.Disposed,
                new AgentDisposedPayload(entry.Agent),
                entry.Carrier);
        }
        catch
        {
            // Listener failures are contained so session detachment still runs.
        }
    }

    public async Task<T> WithInitiatorAsync<T>(IAgent agent, Func<Task<T>> body)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(body);

        var prev = _initiator.Value;
        _initiator.Value = agent;
        try { return await body().ConfigureAwait(false); }
        finally { _initiator.Value = prev; }
    }

    public async Task WithInitiatorAsync(IAgent agent, Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(body);

        var prev = _initiator.Value;
        _initiator.Value = agent;
        try { await body().ConfigureAwait(false); }
        finally { _initiator.Value = prev; }
    }
}
