using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Goal;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Goal.Tests;

public sealed class SdkServerGoalQueryTests
{
    private sealed class RecordingTransport : IJsonRpcTransportPeer
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<SessionQueryCompletedNotification>> _completions = new();

        public List<(string Method, object? Payload)> Notifications { get; } = [];

        public Task<SessionQueryCompletedNotification> CompletionFor(string commandId) =>
            _completions.GetOrAdd(commandId, _ => new TaskCompletionSource<SessionQueryCompletedNotification>(
                TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Notify(string method, object? payload)
        {
            Notifications.Add((method, payload));
            if (method == SdkMethods.SessionQueryCompleted && payload is SessionQueryCompletedNotification done)
                _completions.GetOrAdd(done.CommandId, _ => new TaskCompletionSource<SessionQueryCompletedNotification>(
                    TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(done);
        }

        public Task<JsonElement?> RequestAsync(string method, object? payload = null, CancellationToken ct = default) =>
            Task.FromResult<JsonElement?>(null);

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopAdapter : ILlmAdapter
    {
        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default) =>
            EmptyAsync();

        private static async IAsyncEnumerable<StreamChunk> EmptyAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    [Fact]
    public async Task SessionQuery_GoalCreate_WaitsAcrossRounds_AndEmitsQueryCompleted()
    {
        var roundTurns = 0;
        var (ctx, server, transport, _) = await BootAsync(async (agent, _, tools) =>
        {
            var turn = Interlocked.Increment(ref roundTurns);
            if (turn == 1)
            {
                AppendAssistant(agent, "PROGRESS");
                AppendTurnEnd(agent);
                return;
            }

            var resolved = await tools.ResolveAsync();
            var getTool = Assert.Single(resolved.Tools, t => t.Name == "get_goal");
            var updateTool = Assert.Single(resolved.Tools, t => t.Name == "update_goal");
            using var empty = JsonDocument.Parse("{}");
            var getOut = await getTool.InvokeRawAsync(empty.RootElement.Clone(), RunCtx("get", agent));
            var goal = getOut.CanonicalOutput.GetProperty("goal");
            var upd = "{\"goal_id\":\"" + goal.GetProperty("id").GetString()
                + "\",\"revision\":" + goal.GetProperty("revision").GetInt32()
                + ",\"action\":\"complete\"}";
            using var updDoc = JsonDocument.Parse(upd);
            await updateTool.InvokeRawAsync(updDoc.RootElement.Clone(), RunCtx("upd", agent));

            AppendAssistant(agent, "All checks verified.");
            AppendTurnEnd(agent);
        });
        await using var fiber = ctx.Fiber;

        var result = Assert.IsType<SessionQueryResult>(
            await server.HandleRequestAsync(
                SdkMethods.SessionQuery,
                LosslessJson.SerializeToElement(new SessionQueryParams("sess-goal-1", "/goal Finish task")),
                CancellationToken.None));

        Assert.Equal("command", result.Kind);
        Assert.Equal("success", result.Execution!.Result.Kind);

        var completed = await transport.CompletionFor(result.Execution.CommandId).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", completed.FinishReason);
        Assert.Equal("All checks verified.", completed.FinalResponse);
        Assert.Equal(2, roundTurns);

        await Task.Delay(100);
        Assert.Equal(1, transport.Notifications.Count(n => n.Method == SdkMethods.SessionQueryCompleted));
    }

    [Fact]
    public async Task SessionQuery_AgentDisposedBeforeWrapUp_CompletesWithError()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (ctx, server, transport, _) = await BootAsync(async (_, _, _) =>
        {
            started.TrySetResult();
            await never.Task;
        });
        await using var fiber = ctx.Fiber;

        var result = Assert.IsType<SessionQueryResult>(
            await server.HandleRequestAsync(
                SdkMethods.SessionQuery,
                LosslessJson.SerializeToElement(new SessionQueryParams("sess-goal-5", "/goal Disposable task")),
                CancellationToken.None));

        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var agent = ctx.Get(AgentKeys.Agents).Get("sess-goal-5")!;
        ctx.Root.Events.Emit(AgentKeys.Disposed, new AgentDisposedPayload(agent));

        var completed = await transport.CompletionFor(result.Execution!.CommandId).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("error", completed.FinishReason);
        Assert.Contains("disposed", completed.FinalResponse, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SessionQuery_GoalClearDuringWrapUp_PreservesCompletedOutcome()
    {
        var wrapupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wrapupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandsRef = default(CommandsService?);
        GoalService? goalsRef = null;

        var (ctx, server, transport, _) = await BootAsync(async (agent, _, tools) =>
        {
            var resolved = await tools.ResolveAsync();
            var updateTool = Assert.Single(resolved.Tools, t => t.Name == "update_goal");
            var goal = goalsRef!.Get(agent)!.Goal.ToRef();
            var upd = "{\"goal_id\":\"" + goal.Id + "\",\"revision\":" + goal.Revision + ",\"action\":\"complete\"}";
            using var updDoc = JsonDocument.Parse(upd);
            await updateTool.InvokeRawAsync(updDoc.RootElement.Clone(), RunCtx("upd", agent));

            wrapupEntered.TrySetResult();
            await wrapupRelease.Task;
            AppendAssistant(agent, "Release shipped.");
            AppendTurnEnd(agent);
        });
        await using var fiber = ctx.Fiber;
        commandsRef = ctx.Get(CommandKeys.Commands);
        goalsRef = ctx.Get(GoalKeys.Goals);

        var result = Assert.IsType<SessionQueryResult>(
            await server.HandleRequestAsync(
                SdkMethods.SessionQuery,
                LosslessJson.SerializeToElement(new SessionQueryParams("sess-goal-2", "/goal Ship release")),
                CancellationToken.None));

        await wrapupEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Clear the already-completed goal before the closing wrap-up reply finishes.
        var agent = ctx.Get(AgentKeys.Agents).Get("sess-goal-2")!;
        var clear = commandsRef!.TryParseSdkCommand(agent, "/goal clear")!;
        await commandsRef.ExecuteAsync(agent, clear.Value.Definition, clear.Value.RawArgs);

        wrapupRelease.SetResult();
        var completed = await transport.CompletionFor(result.Execution!.CommandId).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", completed.FinishReason);
        Assert.Equal("Release shipped.", completed.FinalResponse);
    }

    [Fact]
    public async Task SessionQuery_GoalServiceUnloadedMidRun_CompletesWithError()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (ctx, server, transport, goalFiber) = await BootAsync(async (agent, _, _) =>
        {
            started.TrySetResult();
            await never.Task;
        });
        await using var fiber = ctx.Fiber;

        var result = Assert.IsType<SessionQueryResult>(
            await server.HandleRequestAsync(
                SdkMethods.SessionQuery,
                LosslessJson.SerializeToElement(new SessionQueryParams("sess-goal-3", "/goal Long task")),
                CancellationToken.None));

        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await goalFiber!.DisposeAsync();

        var completed = await transport.CompletionFor(result.Execution!.CommandId).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("error", completed.FinishReason);
        Assert.Contains("unloaded", completed.FinalResponse, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SessionQuery_StateOnlyGoalStatus_EmitsQueryCompletedImmediately()
    {
        var (ctx, server, transport, _) = await BootAsync((_, _, _) => Task.CompletedTask);
        await using var fiber = ctx.Fiber;

        var result = Assert.IsType<SessionQueryResult>(
            await server.HandleRequestAsync(
                SdkMethods.SessionQuery,
                LosslessJson.SerializeToElement(new SessionQueryParams("sess-goal-4", "/goal status")),
                CancellationToken.None));

        Assert.Equal("command", result.Kind);
        var completed = await transport.CompletionFor(result.Execution!.CommandId).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("completed", completed.FinishReason);
    }

    // --- Helpers ---

    private static ToolRunContext RunCtx(string callId, IAgent agent) =>
        new(callId, "goal-tool", null, agent, CancellationToken.None);

    private static void AppendAssistant(IAgent agent, string text) =>
        agent.Session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(new AssistantMessage($"asst_{Guid.NewGuid():N}", [new TextBlock(text)]), 1, 0),
            new SurfaceIntent(SurfaceOp.Append));

    private static void AppendTurnEnd(IAgent agent) =>
        agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

    private static async Task<(HarnessContext Ctx, HarnessSdkJsonRpcServer Server, RecordingTransport Transport, PluginFiber? GoalFiber)>
        BootAsync(Func<IAgent, UserMessage, ToolsService, Task> onTurn)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new CommandsPlugin()).AwaitAsync();
        var goalFiber = await ctx.Plugin(new GoalPlugin(), new GoalServiceConfig(3)).AwaitAsync();
        await ctx.Plugin(new GoalRoundDriverPlugin()).AwaitAsync();
        await ctx.Plugin(new GoalToolPlugin()).AwaitAsync();
        await ctx.Plugin(new GoalCommandPlugin()).AwaitAsync();

        ctx.Get(Dsh.Llm.Core.LlmKeys.Llm).RegisterAdapter(["mock"], new NoopAdapter());
        ctx.Get(AgentKeys.Agents).SetFactory(new ScriptedAgentFactory(ctx, onTurn));

        var transport = new RecordingTransport();
        var server = new HarnessSdkJsonRpcServer(ctx, transport);
        await server.HandleRequestAsync(
            SdkMethods.Initialize,
            LosslessJson.SerializeToElement(new InitializeParams(Directory.GetCurrentDirectory(), "mock", "mock")),
            CancellationToken.None);

        return (ctx, server, transport, goalFiber);
    }

    private sealed class ScriptedAgentFactory(HarnessContext ctx, Func<IAgent, UserMessage, ToolsService, Task> onTurn) : IAgentFactory
    {
        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var store = ctx.Get(SessionKeys.Sessions);
            var session = store.Create(options.SessionId, new CreateSessionOptions(options.Cwd));
            var agent = new ScriptedAgent(session, ctx, (a, m) => onTurn(a, m, ctx.Get(ToolsKeys.Tools)));
            options.Setup?.Invoke(ctx, agent);
            var registry = ctx.Get(AgentKeys.Agents);
            registry.Enter(agent);
            return Task.FromResult(new AgentHandle(agent, () =>
            {
                registry.Leave(agent);
                store.DisposeSession(options.SessionId);
                return ValueTask.CompletedTask;
            }));
        }
    }

    private sealed class ScriptedAgent(
        SessionModel session,
        HarnessContext ctx,
        Func<IAgent, UserMessage, Task> onTurn) : IAgent
    {
        private readonly Lock _gate = new();
        private Task _idleTask = Task.CompletedTask;

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options => new();
        public AgentStatus Status { get; private set; } = AgentStatus.Idle;
        public IAgentInbox Inbox => throw new NotSupportedException();
        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) => Followup(message);
        public void Steer(UserMessage message) => Followup(message);
        public void Inject(UserMessage message) => Followup(message);
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() { lock (_gate) return _idleTask; }

        public void Followup(UserMessage message)
        {
            lock (_gate)
            {
                Status = AgentStatus.Running;
                var prev = _idleTask;
                _idleTask = Task.Run(async () =>
                {
                    try { await prev; } catch { }
                    try
                    {
                        session.Append(SessionEventTypes.UserMessage, message, new SurfaceIntent(SurfaceOp.Append));
                        await onTurn(this, message);
                    }
                    finally
                    {
                        Status = AgentStatus.Idle;
                    }
                });
            }
        }
    }
}
