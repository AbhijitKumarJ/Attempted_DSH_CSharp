using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Acp.Server;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Server;
using Dsh.Subagent.Core;
using Dsh.Subagent.External;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Acp.Server.Tests;

public sealed class AcpServerTests
{
    [Fact]
    public async Task AcpAppStartup_HelpFlag_PrintsUsageAndExitsWithoutPublishingReadiness()
    {
        var helpOutput = new StringBuilder();
        var exitCodes = new List<int>();

        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        ctx.Provide(AcpAppKeys.LauncherHooks, new AcpLauncherHooks(
            ["--help"],
            s => helpOutput.AppendLine(s),
            _ => { },
            code => { exitCodes.Add(code); return ValueTask.CompletedTask; }));

        await ctx.Plugin(new AcpAppStartupPlugin()).AwaitAsync();

        Assert.Contains("dsh --profile acp", helpOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, Assert.Single(exitCodes));
        Assert.Null(ctx.TryGet(AcpAppKeys.StartupReady));
    }

    [Fact]
    public async Task AcpAppStartup_UnexpectedArgument_ExitsTwo()
    {
        var errors = new StringBuilder();
        var exitCodes = new List<int>();
        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        ctx.Provide(AcpAppKeys.LauncherHooks, new AcpLauncherHooks(
            ["--bogus"], _ => { }, s => errors.AppendLine(s),
            code => { exitCodes.Add(code); return ValueTask.CompletedTask; }));

        await ctx.Plugin(new AcpAppStartupPlugin()).AwaitAsync();

        Assert.Equal(2, Assert.Single(exitCodes));
        Assert.Contains("unexpected argument", errors.ToString(), StringComparison.Ordinal);
        Assert.Null(ctx.TryGet(AcpAppKeys.StartupReady));
    }

    [Fact]
    public async Task AcpServer_And_AcpSubagentProvider_Loopback_CompletesTurnAndBridgesPermissions()
    {
        using var clientToServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var serverIn = new AnonymousPipeClientStream(PipeDirection.In, clientToServer.GetClientHandleAsString());
        using var serverToClient = new AnonymousPipeServerStream(PipeDirection.Out);
        using var clientIn = new AnonymousPipeClientStream(PipeDirection.In, serverToClient.GetClientHandleAsString());

        var eofExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverCtx = new HarnessContext();
        await using var serverFiber = serverCtx.Fiber;
        await serverCtx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await serverCtx.Plugin(new AgentRegistryPlugin()).AwaitAsync();

        serverCtx.Get(AgentKeys.Agents).SetFactory(new FakeStreamingAgentFactory(
            serverCtx,
            async (agent, userText, ct) =>
            {
                var decision = await serverCtx.Events.WaterfallAsync(
                    SdkServerSeamKeys.ApprovalRequest,
                    new ApprovalWaterfallPayload(agent, "shell", "tc_1", "Run check", null, ct),
                    () => ValueTask.FromResult<string?>("rejected"));
                Assert.Equal("allowed-once", decision);

                var attemptId = $"att_{Guid.NewGuid():N}";
                serverCtx.Events.Emit(
                    AgentKeys.AssistantStream,
                    new AssistantStreamPayload(
                        agent,
                        new AssistantStreamChunkFrame(attemptId, 1, 0, 1, new TextDeltaChunk(0, $"Echo({decision}): "))));
                serverCtx.Events.Emit(
                    AgentKeys.AssistantStream,
                    new AssistantStreamPayload(
                        agent,
                        new AssistantStreamChunkFrame(attemptId, 1, 1, 2, new TextDeltaChunk(1, userText))));
                agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));
            }));

        serverCtx.Provide(AcpAppKeys.LauncherHooks, new AcpLauncherHooks(
            [],
            _ => { },
            _ => { },
            code => { eofExit.TrySetResult(code); return ValueTask.CompletedTask; },
            new StreamReader(serverIn, Encoding.UTF8),
            new StreamWriter(serverToClient, new UTF8Encoding(false)) { AutoFlush = true }));

        await serverCtx.Plugin(new AcpAppStartupPlugin()).AwaitAsync();
        await serverCtx.Plugin(new AcpServerPlugin(), new AcpServerConfig("deepseek-official", "deepseek-v4-flash")).AwaitAsync();

        var parentCtx = new HarnessContext();
        await using var parentFiber = parentCtx.Fiber;
        await parentCtx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await parentCtx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await parentCtx.Plugin(new SubagentPlugin()).AwaitAsync();

        var clientReader = new StreamReader(clientIn, Encoding.UTF8);
        var clientWriter = new StreamWriter(clientToServer, new UTF8Encoding(false)) { AutoFlush = true };
        var provider = new AcpSubagentProvider(
            new AcpSubagentConfig("acp-peer", "in-memory-acp", PermissionPolicy: AcpPermissionPolicy.AllowOnce),
            _ => ValueTask.FromResult(new AcpSubagentProvider.TransportSession(
                clientReader,
                clientWriter,
                () => null,
                () => { clientWriter.Close(); return ValueTask.CompletedTask; })));

        var subagents = parentCtx.Get(SubagentKeys.Subagents);
        subagents.RegisterProvider(provider);
        var parentSession = parentCtx.Get(SessionKeys.Sessions)
            .Create("parent_root", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        var parentAgent = new MinimalParentAgent(parentSession, parentCtx);

        var activation = await subagents.StartActivationAsync(new SubagentStartRequest(
            parentAgent, "acp-peer", "ping from parent", Delivery: SubagentDeliveryMode.Caller));
        var result = await activation.Result;

        Assert.True(result.StopReason == SubagentStopReasons.Completed, result.Diagnostic);
        Assert.Equal("Echo(allowed-once): ping from parent",
            Assert.IsType<TextBlock>(Assert.Single(result.Output)).Text);

        // Disposing the client closes stdin; the server observes EOF and requests clean exit 0.
        Assert.Equal(0, await eofExit.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class FakeStreamingAgentFactory(
        HarnessContext ctx,
        Func<IAgent, string, CancellationToken, Task> onTurn) : IAgentFactory
    {
        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var session = ctx.Get(SessionKeys.Sessions).Create(
                options.SessionId, new CreateSessionOptions(options.Cwd, Seed: options.Seed, IsSeeded: options.IsSeeded));
            var agent = new FakeAgent(session, ctx, options.AgentOptions ?? new AgentOptions(), onTurn);
            options.Setup?.Invoke(ctx, agent);
            var registry = ctx.Get(AgentKeys.Agents);
            registry.Enter(agent);
            return Task.FromResult(new AgentHandle(agent, async () =>
            {
                agent.Cancel(new AgentCancelCause("disposed"));
                await agent.WhenIdleAsync();
                registry.Leave(agent);
            }));
        }
    }

    private sealed class FakeAgent(
        SessionModel session,
        HarnessContext ctx,
        AgentOptions options,
        Func<IAgent, string, CancellationToken, Task> onTurn) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        private readonly Lock _gate = new();
        private Task _idleTask = Task.CompletedTask;
        private CancellationTokenSource? _turnCts;
        private ModelSelection _model = new(
            options.Provider ?? "deepseek-official",
            options.Model ?? "deepseek-v4-flash",
            options.ReasoningEffort);

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options => options;
        public AgentStatus Status { get; private set; } = AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new EmptyInbox();
        public ModelSelection? CurrentModel() => _model;
        public void SelectModel(ModelSelection selection) => _model = selection;
        public void Send(UserMessage message, InboxTarget target, bool wakeup) => Followup(message);
        public void Steer(UserMessage message) => Followup(message);
        public void Inject(UserMessage message) => Followup(message);
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() { lock (_gate) return _idleTask; }

        public void Followup(UserMessage message)
        {
            var text = string.Join("", message.Content.OfType<TextBlock>().Select(b => b.Text));
            lock (_gate)
            {
                Status = AgentStatus.Running;
                _turnCts = new CancellationTokenSource();
                var ct = _turnCts.Token;
                _idleTask = Task.Run(async () =>
                {
                    try { await onTurn(this, text, ct); }
                    finally { Status = AgentStatus.Idle; }
                });
            }
        }

        public void Cancel(AgentCancelCause cause, CancelOptions? options = null)
        {
            lock (_gate) { try { _turnCts?.Cancel(); } catch { } }
        }
    }

    private sealed class MinimalParentAgent(SessionModel session, HarnessContext ctx) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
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
    }
}
