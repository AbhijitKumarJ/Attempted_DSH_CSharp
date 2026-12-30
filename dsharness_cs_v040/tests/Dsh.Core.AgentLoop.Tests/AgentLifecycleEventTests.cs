using System.Runtime.CompilerServices;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.AgentLoop.Tests;

public sealed class AgentLifecycleEventTests
{
    [Fact]
    public async Task StepFailure_EmitsAgentError_WithTurnStepAndException()
    {
        var ctx = await CreateCoreHarnessAsync();
        await using var fiber = ctx.Fiber;

        var errors = new List<AgentErrorPayload>();
        ctx.On(AgentKeys.Error, errors.Add, new EventOptions(Global: true));

        // No provider/model configured triggers InvalidOperationException on step 1.
        await using var handle = await ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("err-1"));
        handle.Agent.Followup(new UserMessage("m1", [new TextBlock("hello")], new UserMessageSource("user")));
        await handle.Agent.WhenIdleAsync();

        var err = Assert.Single(errors);
        Assert.Same(handle.Agent, err.Agent);
        Assert.Equal(1, err.Turn);
        Assert.Equal(1, err.Step);
        Assert.IsType<InvalidOperationException>(err.Error);
        Assert.Equal(AgentStatus.Idle, handle.Agent.Status);
    }

    [Fact]
    public async Task Disposal_EmitsEventsInStrictOrder_AndDoesNotEmitAgentError()
    {
        var ctx = await CreateCoreHarnessAsync(withHangingAdapter: true);
        await using var fiber = ctx.Fiber;

        var order = new List<string>();
        var errors = new List<AgentErrorPayload>();

        ctx.On(AgentKeys.Error, errors.Add, new EventOptions(Global: true));
        ctx.On(AgentKeys.Status, p =>
        {
            if (p.Status == AgentStatus.Idle) order.Add("status:idle");
        }, new EventOptions(Global: true));
        ctx.On(AgentKeys.Disposed, p =>
        {
            Assert.Null(ctx.Get(AgentKeys.Agents).Get(p.Agent.Id));
            Assert.NotNull(ctx.Get(SessionKeys.Sessions).Get(p.Agent.Id));
            order.Add("agent:disposed");
        }, new EventOptions(Global: true));
        ctx.On(SessionKeys.Disposed, _ => order.Add("session:disposed"), new EventOptions(Global: true));

        var handle = await ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            "disp-1",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "hang"),
            Setup: (agentCtx, _) => agentCtx.Effect(() => order.Add("scope:disposed"), "probe")));

        handle.Agent.Followup(new UserMessage("m1", [new TextBlock("work")], new UserMessageSource("user")));
        await Task.Delay(30);

        await handle.DisposeAsync();

        Assert.Empty(errors);
        Assert.Equal(
            new[] { "status:idle", "scope:disposed", "agent:disposed", "session:disposed" },
            order);
    }

    [Fact]
    public async Task FailedCreation_OnlyEmitsAgentDisposed_IfAnnouncementBegan()
    {
        var ctx = await CreateCoreHarnessAsync();
        await using var fiber = ctx.Fiber;

        var disposedIds = new List<string>();
        ctx.On(AgentKeys.Disposed, p => disposedIds.Add(p.Agent.Id), new EventOptions(Global: true));

        // Failure during Setup (before AnnounceCreatedAsync) must not emit agent/disposed.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
                "pre-announce",
                Setup: (_, _) => throw new InvalidOperationException("setup boom"))));

        Assert.Empty(disposedIds);

        // Failure during an agent/created listener still pairs with agent/disposed.
        ctx.On<IAgent, object?>(AgentKeys.Created, a =>
        {
            if (a.Id == "post-announce")
                throw new InvalidOperationException("created listener boom");
            return ValueTask.FromResult<object?>(null);
        }, new EventOptions(Global: true));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("post-announce")));

        Assert.Equal(new[] { "post-announce" }, disposedIds);
    }

    [Fact]
    public async Task ReentrantLeaveDuringCreated_DefersDisposedUntilDispatchSettles()
    {
        var ctx = await CreateCoreHarnessAsync();
        await using var fiber = ctx.Fiber;

        var registry = ctx.Get(AgentKeys.Agents);
        var order = new List<string>();

        ctx.On<IAgent, object?>(AgentKeys.Created, a =>
        {
            order.Add("created");
            registry.Leave(a);
            return ValueTask.FromResult<object?>(null);
        }, new EventOptions(Global: true));

        ctx.On(AgentKeys.Disposed, p =>
        {
            Assert.Null(registry.Get(p.Agent.Id));
            order.Add("disposed");
        }, new EventOptions(Global: true));

        await using var handle = await registry.CreateAsync(new CreateAgentOptions("reentrant"));

        Assert.Equal(new[] { "created", "disposed" }, order);
    }

    [Fact]
    public async Task StaleDetachClosure_DoesNotRemoveReplacementEntry()
    {
        var ctx = await CreateCoreHarnessAsync();
        await using var fiber = ctx.Fiber;

        var registry = ctx.Get(AgentKeys.Agents);
        var sessions = ctx.Get(SessionKeys.Sessions);

        var first = sessions.Create("same-id", new CreateSessionOptions("/"));
        var firstAgent = new FakeLifecycleAgent(first, ctx);
        var staleDetach = registry.Enter(firstAgent);
        staleDetach();
        sessions.DisposeSession("same-id");

        var second = sessions.Create("same-id", new CreateSessionOptions("/"));
        var secondAgent = new FakeLifecycleAgent(second, ctx);
        var currentDetach = registry.Enter(secondAgent);

        staleDetach();
        Assert.Same(secondAgent, registry.Get("same-id"));

        currentDetach();
        Assert.Null(registry.Get("same-id"));
    }

    [Fact]
    public async Task AgentEventDispatcher_ContainsThrowingErrorListeners()
    {
        var ctx = await CreateCoreHarnessAsync();
        await using var fiber = ctx.Fiber;

        ctx.On(AgentKeys.Error, _ => throw new InvalidOperationException("bad listener"), new EventOptions(Global: true));
        var observed = new List<AgentErrorPayload>();
        ctx.On(AgentKeys.Error, observed.Add, new EventOptions(Global: true));

        await using var handle = await ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("contained"));
        handle.Agent.Followup(new UserMessage("m1", [new TextBlock("hello")], new UserMessageSource("user")));
        await handle.Agent.WhenIdleAsync();

        Assert.Single(observed);
    }

    private sealed class FakeLifecycleAgent(Session.Session session, HarnessContext ctx) : IAgent
    {
        public string Id => session.Id;
        public Session.Session Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options => new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox => throw new NotSupportedException();
        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
    }

    private static async Task<HarnessContext> CreateCoreHarnessAsync(bool withHangingAdapter = false)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        if (withHangingAdapter)
            ctx.Get(LlmKeys.Llm).RegisterAdapter(["mock"], new HangingAdapter());
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentLoopPlugin()).AwaitAsync();
        return ctx;
    }

    private sealed class HangingAdapter : ILlmAdapter
    {
        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default) =>
            StreamCoreAsync(ct);

        private static async IAsyncEnumerable<StreamChunk> StreamCoreAsync(
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
    }
}
