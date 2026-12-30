using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.AgentLoop.Tests;

public sealed class AgentRegistryTests
{
    private sealed class FakeAgent(string id, Session.Session session, HarnessContext context) : IAgent
    {
        public string Id { get; } = id;
        public Session.Session Session { get; } = session;
        public HarnessContext Context { get; } = context;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new EmptyInbox();

        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;

        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }
    }

    private sealed class FakeFactory(Func<CreateAgentOptions, CancellationToken, Task<AgentHandle>> onCreate) : IAgentFactory
    {
        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default) =>
            onCreate(options, ct);
    }

    private static async Task<(HarnessContext Root, AgentRegistry Registry)> CreateMountedRegistryAsync()
    {
        var root = new HarnessContext();
        var fiber = root.Plugin(new AgentRegistryPlugin());
        await fiber.AwaitAsync();
        var registry = root.Get(AgentKeys.Agents);
        return (root, registry);
    }

    private static FakeAgent CreateFakeAgent(HarnessContext root, string id)
    {
        var session = Session.Session.CreateDetached(id);
        return new FakeAgent(id, session, root);
    }

    [Fact]
    public async Task WithInitiatorAsync_NestsAndRestoresAcrossAwaitBoundaries()
    {
        var (root, registry) = await CreateMountedRegistryAsync();
        var outer = CreateFakeAgent(root, "agent-outer");
        var inner = CreateFakeAgent(root, "agent-inner");

        Assert.Null(registry.CurrentInitiator);

        var result = await registry.WithInitiatorAsync(outer, async () =>
        {
            Assert.Same(outer, registry.CurrentInitiator);
            await Task.Yield();
            Assert.Same(outer, registry.CurrentInitiator);

            await registry.WithInitiatorAsync(inner, async () =>
            {
                Assert.Same(inner, registry.CurrentInitiator);
                await Task.Yield();
                Assert.Same(inner, registry.CurrentInitiator);
            });

            Assert.Same(outer, registry.CurrentInitiator);
            return 42;
        });

        Assert.Equal(42, result);
        Assert.Null(registry.CurrentInitiator);
    }

    [Fact]
    public async Task WithInitiatorAsync_RestoresOnException()
    {
        var (root, registry) = await CreateMountedRegistryAsync();
        var outer = CreateFakeAgent(root, "agent-outer");
        var inner = CreateFakeAgent(root, "agent-inner");

        await registry.WithInitiatorAsync(outer, async () =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.WithInitiatorAsync(inner, async () =>
                {
                    await Task.Yield();
                    Assert.Same(inner, registry.CurrentInitiator);
                    throw new InvalidOperationException("boom");
                }));

            Assert.Same(outer, registry.CurrentInitiator);
        });

        Assert.Null(registry.CurrentInitiator);
    }

    [Fact]
    public async Task CreateAsync_WithoutFactory_ThrowsClearError()
    {
        var (_, registry) = await CreateMountedRegistryAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.CreateAsync(new CreateAgentOptions("s-1")));

        Assert.Contains("AgentFactory", ex.Message);
        Assert.Contains("@dsh/agent-loop", ex.Message);
    }

    [Fact]
    public async Task SetFactory_RejectsDuplicates_AndUnregistersOnEffectDisposal()
    {
        var (root, _) = await CreateMountedRegistryAsync();

        EffectHandle? handle1 = null;
        var factory1 = new FakeFactory((opts, _) =>
        {
            var agent = CreateFakeAgent(root, opts.SessionId);
            return Task.FromResult(new AgentHandle(agent, () => ValueTask.CompletedTask));
        });
        var factory2 = new FakeFactory((_, _) => throw new InvalidOperationException("should not run"));

        var pluginA = root.Plugin("factory-owner-a", [AgentKeys.Agents.Name], ctx =>
        {
            var reg = ctx.Get(AgentKeys.Agents);
            handle1 = reg.SetFactory(factory1);
            Assert.Throws<InvalidOperationException>(() => reg.SetFactory(factory2));
        });
        await pluginA.AwaitAsync();

        var registry = root.Get(AgentKeys.Agents);
        var created = await registry.CreateAsync(new CreateAgentOptions("s-1"));
        Assert.Equal("s-1", created.Agent.Id);

        // Disposing the effect handle unregisters factory1, allowing factory2 to mount.
        await handle1!.DisposeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.CreateAsync(new CreateAgentOptions("s-2")));

        var pluginB = root.Plugin("factory-owner-b", [AgentKeys.Agents.Name], ctx =>
        {
            ctx.Get(AgentKeys.Agents).SetFactory(factory2);
        });
        await pluginB.AwaitAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.CreateAsync(new CreateAgentOptions("s-3")));

        // Disposing the owning plugin fiber also unregisters factory2.
        await pluginB.DisposeAsync();

        var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.CreateAsync(new CreateAgentOptions("s-4")));
        Assert.Contains("@dsh/agent-loop", missingEx.Message);
    }

    [Fact]
    public async Task Enter_Leave_PreventDuplicates_AndEmitScopedDisposedEvent()
    {
        var (root, registry) = await CreateMountedRegistryAsync();
        var agent1 = CreateFakeAgent(root, "a-1");
        var agent2 = CreateFakeAgent(root, "a-2");

        registry.Enter(agent1);
        Assert.Same(agent1, registry.Get("a-1"));
        Assert.Null(registry.Get("missing"));
        Assert.Single(registry.List());

        var dupEx = Assert.Throws<InvalidOperationException>(() => registry.Enter(agent1));
        Assert.Contains("a-1", dupEx.Message);

        registry.Enter(agent2);
        Assert.Equal(2, registry.List().Count);

        await registry.AnnounceCreatedAsync(agent1);
        await registry.AnnounceCreatedAsync(agent2);

        var globalDisposed = new List<IAgent>();
        var agent1ScopedDisposed = new List<IAgent>();
        var agent2ScopedDisposed = new List<IAgent>();

        await using var globalSub = root.On(AgentKeys.Disposed, p => globalDisposed.Add(p.Agent));

        await using var scope1 = ScopeRuntime.CreateScope(root, agent1);
        await using var sub1 = scope1.Context.On(AgentKeys.Disposed, p => agent1ScopedDisposed.Add(p.Agent));

        await using var scope2 = ScopeRuntime.CreateScope(root, agent2);
        await using var sub2 = scope2.Context.On(AgentKeys.Disposed, p => agent2ScopedDisposed.Add(p.Agent));

        Assert.True(registry.Leave(agent1));
        Assert.False(registry.Leave(agent1)); // Second leave does not re-emit
        Assert.Null(registry.Get("a-1"));
        Assert.Single(registry.List());

        Assert.Equal([agent1], globalDisposed);
        Assert.Equal([agent1], agent1ScopedDisposed);
        Assert.Empty(agent2ScopedDisposed);
    }

    [Fact]
    public async Task AnnounceCreatedAsync_EmitsScopedSerialCreatedEvent()
    {
        var (root, registry) = await CreateMountedRegistryAsync();
        var agent = CreateFakeAgent(root, "a-created");
        var other = CreateFakeAgent(root, "a-other");
        registry.Enter(agent);
        registry.Enter(other);

        var globalCreated = new List<IAgent>();
        var scopedCreated = new List<IAgent>();
        var otherScopedCreated = new List<IAgent>();

        await using var gSub = root.On<IAgent, object?>(AgentKeys.Created, a =>
        {
            globalCreated.Add(a);
            return ValueTask.FromResult<object?>(null);
        });

        await using var scope = ScopeRuntime.CreateScope(root, agent);
        await using var sSub = scope.Context.On<IAgent, object?>(AgentKeys.Created, a =>
        {
            scopedCreated.Add(a);
            return ValueTask.FromResult<object?>(null);
        });

        await using var otherScope = ScopeRuntime.CreateScope(root, other);
        await using var oSub = otherScope.Context.On<IAgent, object?>(AgentKeys.Created, a =>
        {
            otherScopedCreated.Add(a);
            return ValueTask.FromResult<object?>(null);
        });

        await registry.AnnounceCreatedAsync(agent);

        Assert.Equal([agent], globalCreated);
        Assert.Equal([agent], scopedCreated);
        Assert.Empty(otherScopedCreated);
    }

    [Fact]
    public async Task AgentHandle_DisposeAsync_InvokesDelegate()
    {
        var (root, _) = await CreateMountedRegistryAsync();
        var agent = CreateFakeAgent(root, "a-handle");
        var disposed = false;

        var handle = new AgentHandle(agent, () =>
        {
            disposed = true;
            return ValueTask.CompletedTask;
        });

        Assert.Same(agent, handle.Agent);
        await handle.DisposeAsync();
        Assert.True(disposed);
    }
}
