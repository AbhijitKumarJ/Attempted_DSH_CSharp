using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Goal;
using Dsh.Llm.Core;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Goal.Tests;

public sealed class GoalTests
{
    [Fact]
    public async Task GoalCommand_RunsMultipleRounds_CompletesViaTool_AndPreservesWrapupAcrossLateClear()
    {
        var wrapupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wrapupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roundTurns = 0;

        var (ctx, agent, commands, goals) = await BootAsync(
            defaultMaxRounds: 3,
            onTurn: async (ag, _, tools) =>
            {
                var turn = Interlocked.Increment(ref roundTurns);
                if (turn == 1)
                {
                    AppendAssistantAndTurnEnd(ag, "PROGRESS");
                    return;
                }

                var resolved = await tools.ResolveAsync();
                var getTool = Assert.Single(resolved.Tools, t => t.Name == "get_goal");
                var updateTool = Assert.Single(resolved.Tools, t => t.Name == "update_goal");

                using var emptyArgs = JsonDocument.Parse("{}");
                var getOut = await getTool.InvokeRawAsync(
                    emptyArgs.RootElement.Clone(),
                    new ToolRunContext("tc_get", "get_goal", null, ag, CancellationToken.None));

                var goalObj = getOut.CanonicalOutput.GetProperty("goal");
                Assert.Equal(GoalPhases.Active, goalObj.GetProperty("phase").GetString());
                Assert.Equal(GoalActivations.Armed, getOut.CanonicalOutput.GetProperty("activation").GetString());

                var updJson = "{\"goal_id\":\"" + goalObj.GetProperty("id").GetString()
                    + "\",\"revision\":" + goalObj.GetProperty("revision").GetInt32()
                    + ",\"action\":\"complete\"}";
                using var realUpd = JsonDocument.Parse(updJson);

                await updateTool.InvokeRawAsync(
                    realUpd.RootElement.Clone(),
                    new ToolRunContext("tc_upd", "update_goal", null, ag, CancellationToken.None));

                wrapupEntered.TrySetResult();
                await wrapupRelease.Task;
                AppendAssistantAndTurnEnd(ag, "GOAL_DONE");
            });
        await using var fiber = ctx.Fiber;

        var parsed = commands.TryParseSdkCommand(agent, "/目标 Verify the small change.");
        Assert.NotNull(parsed);

        var (exec, startedActivity) = await commands.ExecuteAsync(agent, parsed!.Value.Definition, parsed.Value.RawArgs);
        Assert.Equal("success", exec.Result.Kind);
        Assert.True(startedActivity);

        var createdView = goals.Get(agent)!;
        await using var observer = new GoalQueryObserver(ctx, agent, createdView.Goal.Id);

        await wrapupEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(observer.Completion.IsCompleted);

        var clearParsed = commands.TryParseSdkCommand(agent, "/goal clear")!;
        var (clearExec, clearActivity) = await commands.ExecuteAsync(agent, clearParsed.Value.Definition, clearParsed.Value.RawArgs);
        Assert.Equal("Goal cleared.", clearExec.Result.Text);
        Assert.False(clearActivity);

        wrapupRelease.SetResult();
        var completion = await observer.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("completed", completion.FinishReason);
        Assert.Equal("GOAL_DONE", completion.FinalResponse);
        Assert.Equal(2, roundTurns);
    }

    [Fact]
    public async Task RoundLimit_BlocksAutomatically_AndRejectsResumeUntilCapRaised()
    {
        var turns = 0;
        var blockedTcs = new TaskCompletionSource<GoalView>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (ctx, agent, commands, goals) = await BootAsync(
            defaultMaxRounds: 2,
            onTurn: (ag, _, _) =>
            {
                var n = Interlocked.Increment(ref turns);
                AppendAssistantAndTurnEnd(ag, $"ROUND_{n}");
                return Task.CompletedTask;
            });
        await using var fiber = ctx.Fiber;

        ctx.On(GoalKeys.Changed, payload =>
        {
            if (payload.Change.Operation == GoalOperations.Block && payload.Change.Current is { } view)
                blockedTcs.TrySetResult(view);
        }, new EventOptions(Global: true));

        var create = commands.TryParseSdkCommand(agent, "/goal An unfinished objective")!;
        await commands.ExecuteAsync(agent, create.Value.Definition, create.Value.RawArgs);

        var blocked = await blockedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(GoalPhases.Blocked, blocked.Goal.Phase);
        Assert.Equal(GoalBlockCodes.RoundLimit, blocked.Goal.BlockedReason!.Code);
        Assert.Equal(2, blocked.RoundsStarted);
        Assert.Equal(2, turns);

        var resume = commands.TryParseSdkCommand(agent, "/goal resume")!;
        var (resumeExec, resumeActivity) = await commands.ExecuteAsync(agent, resume.Value.Definition, resume.Value.RawArgs);
        Assert.Equal("error", resumeExec.Result.Kind);
        Assert.False(resumeActivity);
        Assert.Equal(2, turns);

        var edit = commands.TryParseSdkCommand(agent, "/goal edit --max-rounds 3")!;
        var (editExec, _) = await commands.ExecuteAsync(agent, edit.Value.Definition, edit.Value.RawArgs);
        Assert.True(editExec.Result.Kind == "success", editExec.Result.Text);

        var resumeAgain = await commands.ExecuteAsync(agent, resume.Value.Definition, resume.Value.RawArgs);
        Assert.Equal("success", resumeAgain.Execution.Result.Kind);
        Assert.True(resumeAgain.StartedModelActivity);
    }

    [Fact]
    public async Task RestoredActiveGoal_StartsDisarmedUntilExplicitResume()
    {
        var (ctx, agent, _, goals) = await BootAsync(defaultMaxRounds: 3, onTurn: (_, _, _) => Task.CompletedTask);
        await using var fiber = ctx.Fiber;

        var created = goals.Create(agent, new CreateGoalRequest("Survive restart"));
        Assert.Equal(GoalActivations.Armed, created.Activation);

        var disarmed = goals.Disarm(agent)!;
        Assert.Equal(GoalPhases.Active, disarmed.Goal.Phase);
        Assert.Equal(GoalActivations.Disarmed, disarmed.Activation);
        Assert.Equal(created.Goal.Revision, disarmed.Goal.Revision);

        var resumed = goals.Resume(agent, disarmed.Goal.ToRef());
        Assert.Equal(GoalActivations.Armed, resumed.Activation);
        Assert.Equal(created.Goal.Revision + 1, resumed.Goal.Revision);
    }

    [Fact]
    public async Task ClearDuringActiveTurn_LetsCurrentTurnFinish_AndStopsFurtherRounds()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turns = 0;

        var (ctx, agent, commands, _) = await BootAsync(
            defaultMaxRounds: 5,
            onTurn: async (ag, _, _) =>
            {
                Interlocked.Increment(ref turns);
                entered.TrySetResult();
                await release.Task;
                AppendAssistantAndTurnEnd(ag, "CURRENT_ROUND_FINISHED");
            });
        await using var fiber = ctx.Fiber;

        var create = commands.TryParseSdkCommand(agent, "/goal Work until cleared")!;
        await commands.ExecuteAsync(agent, create.Value.Definition, create.Value.RawArgs);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var clear = commands.TryParseSdkCommand(agent, "/goal clear")!;
        var (clearExec, _) = await commands.ExecuteAsync(agent, clear.Value.Definition, clear.Value.RawArgs);
        Assert.Equal("Goal cleared.", clearExec.Result.Text);

        release.SetResult();
        await agent.WhenIdleAsync();
        await Task.Delay(150);

        Assert.Equal(1, turns);
        var ops = agent.Session.SnapshotEvents()
            .Where(e => e.Type == GoalEventTypes.Change)
            .Select(e => e.Data.GetProperty("operation").GetString())
            .ToList();
        Assert.Equal(new[] { "create", "clear" }, ops);
    }

    [Fact]
    public async Task LateGoalRoundMessage_AfterClear_DoesNotCorruptTheFold()
    {
        var (ctx, agent, _, goals) = await BootAsync(defaultMaxRounds: 3, onTurn: (_, _, _) => Task.CompletedTask);
        await using var fiber = ctx.Fiber;

        var created = goals.Create(agent, new CreateGoalRequest("Late message resilience"));
        var cleared = goals.Clear(agent, created.Goal.ToRef());

        // Simulates a real agent committing a queued goal-round message after the clear landed.
        var late = new UserMessage(
            Id: GoalProjection.FormatGoalRoundMessageId(cleared.Id, created.Goal.Revision, 1),
            Content: [new TextBlock("late round")],
            Source: new UserMessageSource(GoalEventTypes.RoundMessageSourceKind));
        agent.Session.Append(SessionEventTypes.UserMessage, late, new SurfaceIntent(SurfaceOp.Append));

        Assert.Null(goals.Get(agent));
    }

    [Fact]
    public async Task GoalCommand_AcceptsEqualsFormRoundCap()
    {
        var turns = 0;
        var (ctx, agent, commands, goals) = await BootAsync(
            defaultMaxRounds: 3,
            onTurn: (ag, _, _) =>
            {
                Interlocked.Increment(ref turns);
                AppendAssistantAndTurnEnd(ag, "ROUND");
                return Task.CompletedTask;
            });
        await using var fiber = ctx.Fiber;

        var parsed = commands.TryParseSdkCommand(agent, "/goal --max-rounds=1 Capped objective")!;
        var (exec, started) = await commands.ExecuteAsync(agent, parsed.Value.Definition, parsed.Value.RawArgs);

        Assert.Equal("success", exec.Result.Kind);
        Assert.True(started);
        Assert.Equal(1, goals.Get(agent)!.Goal.MaxGoalRounds);
    }

    // --- Test Helpers ---

    private static void AppendAssistantAndTurnEnd(IAgent agent, string text)
    {
        agent.Session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(new AssistantMessage($"asst_{Guid.NewGuid():N}", [new TextBlock(text)]), 1, 0),
            new SurfaceIntent(SurfaceOp.Append));

        agent.Session.Append(
            SessionEventTypes.TurnEnd,
            new TurnEndData(1, new TurnEndReason("completed")));
    }

    private static async Task<(HarnessContext Ctx, FakeGoalAgent Agent, CommandsService Commands, GoalService Goals)>
        BootAsync(int defaultMaxRounds, Func<IAgent, UserMessage, ToolsService, Task> onTurn)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new CommandsPlugin()).AwaitAsync();
        await ctx.Plugin(new GoalPlugin(), new GoalServiceConfig(defaultMaxRounds)).AwaitAsync();
        await ctx.Plugin(new GoalRoundDriverPlugin()).AwaitAsync();
        await ctx.Plugin(new GoalToolPlugin()).AwaitAsync();
        await ctx.Plugin(new GoalCommandPlugin()).AwaitAsync();

        var session = ctx.Get(SessionKeys.Sessions).Create("goal_sess", new CreateSessionOptions(Path.GetTempPath()));
        var tools = ctx.Get(ToolsKeys.Tools);
        var agent = new FakeGoalAgent(session, ctx, (ag, msg) => onTurn(ag, msg, tools));
        ctx.Get(AgentKeys.Agents).Enter(agent);

        return (ctx, agent, ctx.Get(CommandKeys.Commands), ctx.Get(GoalKeys.Goals));
    }

    private sealed class FakeGoalAgent(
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
