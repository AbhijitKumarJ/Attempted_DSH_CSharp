using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Subagent.Core;
using Dsh.Subagent.InProcess;
using Dsh.Tool.Subagent;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Subagent.Tests;

public sealed class SubagentDelegationTests
{
    private static async Task<(HarnessContext Ctx, FakeFactory Factory, IAgent Root)> CreateFixtureAsync(
        SubagentRuntimeConfig? runtimeCfg = null,
        bool enableInterrupt = true)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();

        var factory = new FakeFactory(ctx);
        ctx.Get(AgentKeys.Agents).SetFactory(factory);

        await ctx.Plugin(new SubagentPlugin(), runtimeCfg ?? new SubagentRuntimeConfig(DefaultMaxDepth: 2)).AwaitAsync();
        await ctx.Plugin(new SpawnInProcessSubagentPlugin(), new InProcessProviderConfig("spawn")).AwaitAsync();
        await ctx.Plugin(new ForkInProcessSubagentPlugin(), new InProcessProviderConfig("fork")).AwaitAsync();
        await ctx.Plugin(new SubagentDelegationToolPlugin(), new SubagentToolConfig("spawn", "subagent")).AwaitAsync();
        await ctx.Plugin(new SubagentDelegationToolPlugin(), new SubagentToolConfig("fork", "subagent_fork")).AwaitAsync();
        await ctx.Plugin(new SubagentControlToolPlugin(), new SubagentControlConfig(enableInterrupt)).AwaitAsync();

        var rootHandle = await ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "root-1", Cwd: Directory.GetCurrentDirectory()));
        return (ctx, factory, rootHandle.Agent);
    }

    [Fact]
    public async Task SpawnAndFork_TrackLineage_DeliverCompletionNotice_AndResolveNames()
    {
        var (ctx, factory, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);
        var tools = ctx.Get(ToolsKeys.Tools);

        root.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        root.Session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(new AssistantMessage("m1", [new TextBlock("root context")]), 1, 1),
            new SurfaceIntent(SurfaceOp.Append));
        root.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        SubagentRunEndInfo? settledEnd = null;
        ctx.On<SubagentRunEndInfo>(SubagentKeys.End, info => settledEnd = info, new EventOptions(Global: true));

        var forkArgs = JsonSerializer.Serialize(
            new DelegateSubagentArgs("Verify the auth flow", Name: "reviewer"),
            SubagentToolsJsonContext.Default.DelegateSubagentArgs);
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("c1", "subagent_fork", forkArgs)], ScopeKey: root.Id, Agent: root));

        Assert.False(batch.Results[0].IsError, batch.Results[0].Error?.Message);
        var output = LosslessJson.Deserialize<DelegateSubagentOutput>(batch.Results[0].CanonicalOutput!.Value);
        Assert.Equal("reviewer", output.Name);

        await subagents.WaitForTreeWorkAsync(root);

        var childAgent = factory.GetFake(output.ChildId);
        Assert.True(childAgent.Session.Header.IsSeeded);
        Assert.Equal(SubagentConstants.Origin, childAgent.Session.Header.Origin);
        Assert.Equal("root-1", childAgent.Session.Header.ParentSession);
        Assert.Equal(1, childAgent.Session.Header.DelegationDepth);
        Assert.Contains("root context", childAgent.Session.SnapshotEvents()
            .Where(e => e.Type == SessionEventTypes.AssistantMessage)
            .SelectMany(e => LosslessJson.Deserialize<AssistantMessageEventData>(e.Data).Message.Content.OfType<TextBlock>())
            .Select(b => b.Text));

        Assert.NotNull(settledEnd);
        Assert.True(settledEnd!.Local);
        Assert.Equal("fork", settledEnd.Provider);
        Assert.Equal(SubagentStopReasons.Completed, settledEnd.StopReason);

        var rootFake = factory.GetFake("root-1");
        Assert.Contains(rootFake.ReceivedMessages, m =>
            m.Source.Kind == SubagentConstants.NoticeSourceKind &&
            m.Content.OfType<TextBlock>().Any(t => t.Text.Contains("reviewer", StringComparison.Ordinal)));

        Assert.Equal("root-1", await subagents.ResolveNameAsync(childAgent, "lead"));
        Assert.Equal(output.ChildId, await subagents.ResolveNameAsync(root, "reviewer"));
        await Assert.ThrowsAsync<SubagentException>(() => subagents.ResolveNameAsync(root, "missing/path").AsTask());

        var descendants = await subagents.ListDescendantsAsync("root-1");
        var row = Assert.Single(descendants);
        Assert.Equal("reviewer", row.Name);
        Assert.Equal("local", row.Mode);
        Assert.Equal("inactive", row.Activity);
    }

    [Fact]
    public async Task SendMessage_And_DrainDescendants_EnforceTreeBoundariesAndTeardown()
    {
        var (ctx, factory, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        var act = await subagents.StartActivationAsync(new SubagentStartRequest(
            root, "spawn", "Initial task", Name: "worker"));

        await act.Result;
        Assert.False(factory.GetFake(act.ChildId).Session.Header.IsSeeded);

        var msgId = await subagents.SendMessageAsync(root, act.ChildId, [new TextBlock("Follow-up step")]);
        Assert.False(string.IsNullOrEmpty(msgId));
        Assert.Contains(factory.GetFake(act.ChildId).ReceivedMessages, m =>
            m.Content.OfType<TextBlock>().Any(t => t.Text == "Follow-up step"));

        await subagents.DrainDescendantsAsync([root]);
        Assert.True(factory.GetFake(act.ChildId).Disposed);
    }

    [Fact]
    public async Task DepthLimit_HidesDelegationToolsAtMaxDepth()
    {
        var (ctx, _, root) = await CreateFixtureAsync(new SubagentRuntimeConfig(DefaultMaxDepth: 1));
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        var act = await subagents.StartActivationAsync(new SubagentStartRequest(
            root, "spawn", "Leaf task", Name: "leaf"));
        var leaf = ctx.Get(AgentKeys.Agents).Get(act.ChildId)!;

        var scopeKey = ScopeRuntime.ScopeOf(leaf.Context) ?? leaf.Id;
        var resolved = await ctx.Get(ToolsKeys.Tools).ResolveAsync(new ToolResolveContext(scopeKey, leaf));

        Assert.DoesNotContain(resolved.Tools, t => t.Name is "subagent" or "subagent_fork");
        Assert.Contains(resolved.Tools, t => t.Name == "send_message");
    }

    private sealed class FakeFactory(HarnessContext ctx) : IAgentFactory
    {
        private readonly Dictionary<string, FakeLoopAgent> _agents = new(StringComparer.Ordinal);
        public FakeLoopAgent GetFake(string id) => _agents[id];

        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var existing = options.ResumeExisting ? ctx.Get(SessionKeys.Sessions).Get(options.SessionId) : null;
            var session = existing ?? ctx.Get(SessionKeys.Sessions).Create(
                options.SessionId,
                new CreateSessionOptions(
                    Cwd: options.Cwd,
                    Seed: options.Seed,
                    InheritedEventCount: options.InheritedEventCount ?? 0,
                    IsSeeded: options.IsSeeded || options.Seed is { Count: > 0 },
                    Origin: options.Origin,
                    ParentSession: options.ParentSession,
                    DelegationDepth: options.DelegationDepth,
                    HeaderInheritedEventCount: options.InheritedEventCount,
                    AgentPreset: options.AgentPreset));

            var agent = new FakeLoopAgent(ctx, session);
            options.Setup?.Invoke(ctx, agent);
            _agents[options.SessionId] = agent;
            ctx.Get(AgentKeys.Agents).Enter(agent);
            return Task.FromResult(new AgentHandle(agent, () => agent.DisposeAsync()));
        }
    }

    private sealed class FakeLoopAgent(HarnessContext ctx, SessionModel session) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public List<UserMessage> ReceivedMessages { get; } = [];
        public bool Disposed { get; private set; }
        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new EmptyInbox();

        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) => Followup(message);
        public void Followup(UserMessage message)
        {
            ReceivedMessages.Add(message);
            session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
            session.Append(
                SessionEventTypes.AssistantMessage,
                new AssistantMessageEventData(
                    new AssistantMessage($"a_{Guid.NewGuid():N}", [new TextBlock("done")]), 1, 1),
                new SurfaceIntent(SurfaceOp.Append));
            session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));
        }
        public void Steer(UserMessage message) => Followup(message);
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
