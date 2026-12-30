using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;

namespace Dsh.Core.AgentLoop;

public sealed class AgentLoopPlugin : IPlugin
{
    public string Name => "@dsh/agent-loop";
    public IReadOnlyList<string> Inject => ["sessions", "systemPrompt", "tools", "llm", "agents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var factory = new ReactLoopFactory(ctx);
        ctx.Get(AgentKeys.Agents).SetFactory(factory);
        ctx.Effect(() => factory.DisposeAllAsync(), "agent-loop:dispose-all");
        return ValueTask.CompletedTask;
    }

    private sealed class ReactLoopFactory(HarnessContext loopCtx) : IAgentFactory
    {
        private readonly Lock _gate = new();
        private readonly List<AgentHandle> _owned = [];

        public async Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var sessions = loopCtx.Get(SessionKeys.Sessions);
            var agents = loopCtx.Get(AgentKeys.Agents);

            var session = options.ResumeExisting
                ? sessions.Get(options.SessionId) ?? sessions.Create(options.SessionId, new CreateSessionOptions(
                    Cwd: options.Cwd,
                    Seed: options.Seed,
                    IsSeeded: options.Seed is { Count: > 0 },
                    Origin: options.Origin,
                    ParentSession: options.ParentSession,
                    DelegationDepth: options.DelegationDepth,
                    HeaderInheritedEventCount: options.InheritedEventCount,
                    AgentPreset: options.AgentPreset))
                : sessions.Create(options.SessionId, new CreateSessionOptions(
                    Cwd: options.Cwd,
                    Seed: options.Seed,
                    InheritedEventCount: options.InheritedEventCount ?? 0,
                    IsSeeded: options.IsSeeded || options.Seed is { Count: > 0 },
                    Origin: options.Origin,
                    ParentSession: options.ParentSession,
                    DelegationDepth: options.DelegationDepth,
                    HeaderInheritedEventCount: options.InheritedEventCount,
                    AgentPreset: options.AgentPreset));

            var route = options.AgentOptions ?? new AgentOptions();
            if (options.ProviderOverride is not null) route = route with { Provider = options.ProviderOverride };
            if (options.ModelOverride is not null) route = route with { Model = options.ModelOverride };
            ReactLoopAgent agent;
            try
            {
                agent = new ReactLoopAgent(loopCtx, session, route, options.ParentScopeKey);
            }
            catch
            {
                sessions.DisposeSession(session.Id);
                throw;
            }

            Action? detachAgent = null;
            Task? teardownTask = null;
            AgentHandle? handle = null;

            async ValueTask TeardownAsync()
            {
                Task shared;
                TaskCompletionSource? starter = null;
                lock (_gate)
                {
                    if (handle is not null)
                        _owned.Remove(handle);

                    if (teardownTask is null)
                    {
                        starter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        teardownTask = starter.Task;
                    }
                    shared = teardownTask;
                }

                if (starter is not null)
                {
                    try { await RunTeardownCoreAsync().ConfigureAwait(false); starter.TrySetResult(); }
                    catch (Exception ex) { starter.TrySetException(ex); }
                }

                await shared.ConfigureAwait(false);
            }

            async Task RunTeardownCoreAsync()
            {
                var failures = new List<Exception>();

                // 1. Stop the driver, wait for idle, and unwind agent-scoped registrations.
                try { await agent.DisposeInternalAsync().ConfigureAwait(false); }
                catch (Exception ex) { failures.Add(ex); }

                // 2. Detach the exact entry (emits agent/disposed if announced), then the session.
                try { detachAgent?.Invoke(); }
                catch (Exception ex) { failures.Add(ex); }

                try { sessions.DisposeSession(session.Id); }
                catch (Exception ex) { failures.Add(ex); }

                if (failures.Count == 1) throw failures[0];
                if (failures.Count > 1) throw new AggregateException($"Agent '{agent.Id}' disposal failed.", failures);
            }

            try
            {
                // Setup runs while unpublished; failures roll back without agent/disposed.
                options.Setup?.Invoke(agent.Context, agent);
                detachAgent = agents.Enter(agent);
                await agents.AnnounceCreatedAsync(agent).ConfigureAwait(false);
            }
            catch
            {
                try { await TeardownAsync().ConfigureAwait(false); } catch { /* preserve primary failure */ }
                throw;
            }

            handle = new AgentHandle(agent, TeardownAsync);
            lock (_gate) { _owned.Add(handle); }
            return handle;
        }

        public async ValueTask DisposeAllAsync()
        {
            List<AgentHandle> snapshot;
            lock (_gate) { snapshot = [.. _owned]; _owned.Clear(); }

            foreach (var h in snapshot)
                await h.DisposeAsync().ConfigureAwait(false);
        }
    }
}
