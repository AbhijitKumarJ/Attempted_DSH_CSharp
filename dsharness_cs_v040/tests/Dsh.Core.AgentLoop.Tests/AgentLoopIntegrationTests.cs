using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.AgentLoop.Tests;

public sealed class AgentLoopIntegrationTests
{
    private sealed class ScriptedAdapter(params Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>>[] turns)
        : ILlmAdapter
    {
        private int _index;
        public List<GenerateOptions> Requests { get; } = [];

        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default)
        {
            Requests.Add(options);
            var idx = Interlocked.Increment(ref _index) - 1;
            return turns[idx](options, ct);
        }

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> Text(params string[] deltas) =>
            (_, ct) => EmitTextAsync(deltas, ct);

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> WaitThenText(Task gate, params string[] deltas) =>
            (_, ct) => EmitWaitThenTextAsync(gate, deltas, ct);

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> TextThenWaitForCancel(string firstDelta) =>
            (_, ct) => EmitTextThenWaitForCancelAsync(firstDelta, ct);

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> ToolCall(string callId, string name, string argsJson) =>
            (_, ct) => EmitToolCallAsync(callId, name, argsJson, ct);

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> FailOnce(string code, string msg) =>
            (_, _) => EmitFailureAsync(code, msg);

        private static async IAsyncEnumerable<StreamChunk> EmitTextAsync(string[] deltas, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new BlockStartChunk(0, "text");
            foreach (var d in deltas)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new TextDeltaChunk(0, d);
            }
            yield return new BlockEndChunk(0, new TextBlock(string.Concat(deltas)));
            yield return new UsageChunk(new TokenUsage(10, 5));
            yield return new FinishChunk(new StopFinish());
        }

        private static async IAsyncEnumerable<StreamChunk> EmitWaitThenTextAsync(
            Task gate,
            string[] deltas,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            await foreach (var chunk in EmitTextAsync(deltas, ct))
                yield return chunk;
        }

        private static async IAsyncEnumerable<StreamChunk> EmitTextThenWaitForCancelAsync(string firstDelta, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new BlockStartChunk(0, "text");
            await Task.Yield();
            yield return new TextDeltaChunk(0, firstDelta);
            await Task.Delay(Timeout.Infinite, ct);
        }

        private static async IAsyncEnumerable<StreamChunk> EmitToolCallAsync(string id, string name, string args, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new BlockStartChunk(0, "tool-call");
            yield return new ToolCallDeltaChunk(0, id, name, args);
            yield return new BlockEndChunk(0, new ToolCallBlock(id, name, args));
            yield return new UsageChunk(new TokenUsage(12, 8));
            yield return new FinishChunk(new ToolCallsFinish());
        }

        private static async IAsyncEnumerable<StreamChunk> EmitFailureAsync(string code, string msg)
        {
            await Task.Yield();
            yield return new FinishChunk(new ErrorFinish(new LlmFailure(code, msg, Retryable: true)));
        }
    }

    private sealed class CrashingToolExecutor(string message) : IToolExecutor
    {
        public string Name => "crashing";

        public ValueTask<ToolBatchResult> ExecuteBatchAsync(
            ToolBatchInput input,
            ResolvedToolSet resolved,
            ToolPipeline pipeline) =>
            throw new InvalidOperationException(message);
    }

    private static async Task<HarnessContext> BootFullSpineAsync(ILlmAdapter adapter)
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(PersonaPrefix: "You are a test agent.")).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        return root;
    }

    [Fact]
    public async Task FullLoop_MultiStepToolCall_LiveFrames_AndCompactStreamReplay()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.ToolCall("call-1", "add", "{\"a\":19,\"b\":23}"),
            ScriptedAdapter.Text("The ", "answer ", "is 42."));

        var root = await BootFullSpineAsync(adapter);
        root.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<AddArgs, int>(
            name: "add",
            description: "Adds two integers.",
            execute: (args, _) => ValueTask.FromResult(args.A + args.B),
            render: (_, sum) => [new TextBlock(sum.ToString())],
            isConcurrencySafe: _ => true));

        var liveFrames = new List<AssistantStreamFrame>();
        var committedAfterLog = false;
        root.On(AgentKeys.AssistantStream, p =>
        {
            liveFrames.Add(p.Frame);
            if (p.Frame is AssistantStreamEndFrame { Outcome.Kind: "committed", Outcome.EventType: SessionEventTypes.AssistantMessage })
                committedAfterLog = p.Agent.Session.SnapshotEvents()[^1].Type == SessionEventTypes.AssistantMessage;
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-tool",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("What is 19 + 23?")], new("user")));
        await handle.Agent.WhenIdleAsync();

        // 1. Two LLM calls occurred; second request derived system + user + assistant(tool_call) + tool_result.
        Assert.Equal(2, adapter.Requests.Count);
        Assert.Equal(4, adapter.Requests[1].Messages.Count);
        Assert.IsType<ToolResultMessage>(adapter.Requests[1].Messages[3]);
        Assert.Equal("42", ((TextBlock)((ToolResultMessage)adapter.Requests[1].Messages[3]).Content[0]).Text);

        // 2. Durable assistant/message committed BEFORE the live 'committed' end frame fired.
        Assert.True(committedAfterLog);
        Assert.NotEmpty(liveFrames);

        // 3. Compact stream expands back to all 3 original text deltas.
        var finalAsst = handle.Agent.Session.SnapshotEvents().Last(e => e.Type == SessionEventTypes.AssistantMessage);
        var data = LosslessJson.Deserialize<AssistantMessageWithStreamData>(finalAsst.Data);
        var expandedTextDeltas = AssistantStreamAccumulator.Expand(data.Stream)
            .Select(x => x.Chunk)
            .OfType<TextDeltaChunk>()
            .Select(x => x.Text)
            .ToList();

        Assert.Equal(["The ", "answer ", "is 42."], expandedTextDeltas);
    }

    [Fact]
    public async Task InStepRetry_LogsAssistantAttempt_AndDoesNotDuplicateUserMessage()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.FailOnce(LlmFailureCodes.RateLimit, "429"),
            ScriptedAdapter.Text("Recovered!"));

        var root = await BootFullSpineAsync(adapter);
        var retries = 0;
        root.On<RequestErrorPayload, RequestErrorAction?>(AgentKeys.RequestError, (payload, next) =>
        {
            if (payload.Failure.Code == LlmFailureCodes.RateLimit && retries++ == 0)
                return ValueTask.FromResult<RequestErrorAction?>(RequestErrorAction.Retry);
            return next();
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-retry",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Hello")], new("user")));
        await handle.Agent.WhenIdleAsync();

        var events = handle.Agent.Session.SnapshotEvents();
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.UserMessage));       // Never duplicated
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.AssistantAttempt));  // Failed attempt logged
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.AssistantMessage));  // Succeeded on retry
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.StepStart));         // Same open step
    }

    [Fact]
    public async Task TurnStopping_SteeringExtendsTurnWithoutListenerOrderCoupling()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.Text("Draft 1"),
            ScriptedAdapter.Text("Verified Draft 2"));

        var root = await BootFullSpineAsync(adapter);
        var steered = false;

        root.On<TurnStoppingPayload, object?>(AgentKeys.TurnStopping, payload =>
        {
            if (!steered)
            {
                steered = true;
                payload.Agent.Steer(new UserMessage("steer-1", [new TextBlock("Double-check your work.")], new("hook")));
            }
            return ValueTask.FromResult<object?>(null);
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-steer",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Write draft")], new("user")));
        await handle.Agent.WhenIdleAsync();

        var events = handle.Agent.Session.SnapshotEvents();
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.TurnStart));
        Assert.Equal(2, events.Count(e => e.Type == SessionEventTypes.StepStart));
        Assert.Equal(2, events.Count(e => e.Type == SessionEventTypes.AssistantMessage));
    }

    [Fact]
    public async Task MidStreamCancel_CommitsDeliveredTextAndSetsAbortedTurnEnd()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.TextThenWaitForCancel("Partial delivered text"));

        var root = await BootFullSpineAsync(adapter);
        var cancelled = false;
        AssistantStreamEndFrame? endFrame = null;

        root.On(AgentKeys.AssistantStream, p =>
        {
            if (!cancelled && p.Frame is AssistantStreamChunkFrame { Chunk: TextDeltaChunk })
            {
                cancelled = true;
                p.Agent.Cancel(new AgentCancelCause("user", "Stopped by user"));
            }
            if (p.Frame is AssistantStreamEndFrame ef)
                endFrame = ef;
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-cancel",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Stream something long")], new("user")));
        await handle.Agent.WhenIdleAsync();

        Assert.True(cancelled);
        Assert.NotNull(endFrame);
        Assert.Equal("committed", endFrame.Outcome.Kind);
        Assert.Equal(SessionEventTypes.AssistantMessage, endFrame.Outcome.EventType);

        var events = handle.Agent.Session.SnapshotEvents();
        var asstEvent = Assert.Single(events, e => e.Type == SessionEventTypes.AssistantMessage);
        var asstData = LosslessJson.Deserialize<AssistantMessageWithStreamData>(asstEvent.Data);
        Assert.True(asstData.Message.Interrupted);
        var textBlock = Assert.IsType<TextBlock>(Assert.Single(asstData.Message.Content));
        Assert.Equal("Partial delivered text", textBlock.Text);

        var stepEnd = Assert.Single(events, e => e.Type == SessionEventTypes.StepEnd);
        Assert.Equal("aborted", LosslessJson.Deserialize<StepEndData>(stepEnd.Data).Reason);

        var turnEnd = Assert.Single(events, e => e.Type == SessionEventTypes.TurnEnd);
        var turnEndData = LosslessJson.Deserialize<TurnEndData>(turnEnd.Data);
        Assert.Equal("aborted", turnEndData.Reason.Kind);
        Assert.Equal("Stopped by user", turnEndData.Reason.Message);
    }

    [Fact]
    public async Task MidStepToolCrash_SynthesizesOutcomeUnknownToolResultAndClosesStep()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.ToolCall("call-crash", "add", "{\"a\":1,\"b\":2}"));

        var root = await BootFullSpineAsync(adapter);
        root.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<AddArgs, int>(
            name: "add",
            description: "Adds two integers.",
            execute: (args, _) => ValueTask.FromResult(args.A + args.B),
            render: (_, sum) => [new TextBlock(sum.ToString())]));

        var agentErrors = new List<AgentErrorPayload>();
        root.On(AgentKeys.Error, err => agentErrors.Add(err));

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-tool-crash",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1"),
            Setup: (agentCtx, _) =>
            {
                agentCtx.Get(ToolsKeys.Tools).RegisterExecutor(new CrashingToolExecutor("executor crashed mid-step"));
            }));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Run add")], new("user")));
        await handle.Agent.WhenIdleAsync();

        var events = handle.Agent.Session.SnapshotEvents();
        Assert.Single(events, e => e.Type == SessionEventTypes.ToolCall);

        var trEvent = Assert.Single(events, e => e.Type == SessionEventTypes.ToolResult);
        var trData = LosslessJson.Deserialize<ToolResultEventData>(trEvent.Data);
        Assert.True(trData.Message.IsError);
        Assert.Equal("call-crash", trData.Message.Source.CallId);
        Assert.Equal(SessionRepair.ToolOutcomeUnknownCode, trData.Message.ErrorCode);

        var stepEnd = Assert.Single(events, e => e.Type == SessionEventTypes.StepEnd);
        Assert.Equal("error", LosslessJson.Deserialize<StepEndData>(stepEnd.Data).Reason);

        var turnEnd = Assert.Single(events, e => e.Type == SessionEventTypes.TurnEnd);
        var turnEndData = LosslessJson.Deserialize<TurnEndData>(turnEnd.Data);
        Assert.Equal("error", turnEndData.Reason.Kind);
        Assert.Contains("executor crashed mid-step", turnEndData.Reason.Message);

        var emittedError = Assert.Single(agentErrors);
        Assert.IsType<InvalidOperationException>(emittedError.Error);
    }

    [Fact]
    public async Task FollowupDuringIdleTransition_DoesNotPrematurelyCompleteWhenIdle_AndOrdersStatuses()
    {
        var turn2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.Text("Turn 1"),
            ScriptedAdapter.WaitThenText(turn2Gate.Task, "Turn 2"));

        var root = await BootFullSpineAsync(adapter);
        var statuses = new List<AgentStatus>();
        var triggeredFollowup = false;
        Task? turn2IdleTask = null;

        root.On(AgentKeys.Status, p =>
        {
            lock (statuses) statuses.Add(p.Status);
            if (p.Status == AgentStatus.Idle && !triggeredFollowup)
            {
                triggeredFollowup = true;
                p.Agent.Followup(new UserMessage("u2", [new TextBlock("Second turn")], new("user")));
                turn2IdleTask = p.Agent.WhenIdleAsync();
            }
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-reentrant-followup",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("First turn")], new("user")));
        await handle.Agent.WhenIdleAsync();

        Assert.True(triggeredFollowup);
        Assert.NotNull(turn2IdleTask);
        // Turn 2 is still blocked on turn2Gate, so WhenIdleAsync() for turn 2 must NOT be completed yet.
        Assert.False(turn2IdleTask.IsCompleted);
        Assert.False(handle.Agent.WhenIdleAsync().IsCompleted);
        Assert.Equal(AgentStatus.Running, handle.Agent.Status);

        turn2Gate.SetResult();
        await turn2IdleTask;

        Assert.Equal(AgentStatus.Idle, handle.Agent.Status);
        Assert.Equal(2, adapter.Requests.Count);
        Assert.Equal(2, handle.Agent.Session.SnapshotEvents().Count(e => e.Type == SessionEventTypes.AssistantMessage));
        Assert.Equal([AgentStatus.Running, AgentStatus.Idle, AgentStatus.Running, AgentStatus.Idle], statuses);
    }

    [Fact]
    public async Task RapidBackToBackFollowup_WhenIdleAsync_AndStatusTransitionsStayStrictlyOrdered()
    {
        const int turns = 25;
        var turnHandlers = Enumerable.Range(0, turns)
            .Select(i => ScriptedAdapter.Text($"Reply {i}"))
            .ToArray();
        var adapter = new ScriptedAdapter(turnHandlers);

        var root = await BootFullSpineAsync(adapter);
        var statuses = new List<AgentStatus>();
        root.On(AgentKeys.Status, p =>
        {
            lock (statuses) statuses.Add(p.Status);
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-rapid-followup",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        for (var i = 0; i < turns; i++)
        {
            handle.Agent.Followup(new UserMessage($"u-{i}", [new TextBlock($"Prompt {i}")], new("user")));
            await handle.Agent.WhenIdleAsync();

            var committedCount = handle.Agent.Session.SnapshotEvents()
                .Count(e => e.Type == SessionEventTypes.AssistantMessage);
            Assert.Equal(i + 1, committedCount);
        }

        Assert.Equal(AgentStatus.Idle, handle.Agent.Status);
        Assert.Equal(turns, adapter.Requests.Count);

        List<AgentStatus> snapshot;
        lock (statuses) snapshot = [.. statuses];

        Assert.Equal(turns * 2, snapshot.Count);
        for (var i = 0; i < snapshot.Count; i++)
        {
            var expected = i % 2 == 0 ? AgentStatus.Running : AgentStatus.Idle;
            Assert.Equal(expected, snapshot[i]);
        }
    }

    [Fact]
    public async Task DisposeAsync_WhileMaintenanceRunning_CancelsAndWaitsBeforeDisposingSessionAndScope()
    {
        var adapter = new ScriptedAdapter();
        var root = await BootFullSpineAsync(adapter);

        var maintenanceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var maintenanceCanExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();

        root.On(SessionKeys.Disposed, _ => events.Enqueue("session/disposed"));

        var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-maint-dispose",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1"),
            Setup: (agentCtx, _) =>
            {
                agentCtx.Effect(() => events.Enqueue("scope/disposed"), "scope-marker");
            }));

        var maintenanceCancelled = false;
        var maintenanceTask = handle.Agent.RunMaintenanceAsync(async ct =>
        {
            maintenanceEntered.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                maintenanceCancelled = true;
                await maintenanceCanExit.Task;
            }
            events.Enqueue("maintenance/exited");
            return 1;
        });

        await maintenanceEntered.Task;
        var disposeTask = handle.DisposeAsync().AsTask();

        // Give DisposeAsync a moment to attempt disposal if it didn't await maintenance.
        await Task.Delay(40);
        Assert.False(disposeTask.IsCompleted);
        Assert.True(maintenanceCancelled);
        Assert.DoesNotContain("session/disposed", events);
        Assert.DoesNotContain("scope/disposed", events);

        maintenanceCanExit.SetResult();
        await disposeTask;
        await maintenanceTask;

        var list = events.ToList();
        var maintIdx = list.IndexOf("maintenance/exited");
        var scopeIdx = list.IndexOf("scope/disposed");
        var sessIdx = list.IndexOf("session/disposed");
        Assert.True(maintIdx >= 0);
        Assert.True(scopeIdx > maintIdx);
        Assert.True(sessIdx > maintIdx);
    }

    [Fact]
    public async Task Cancel_RacedWithCompletingTurnsAndMaintenance_DoesNotThrowObjectDisposedException()
    {
        var turnHandlers = Enumerable.Range(0, 60)
            .Select(i => ScriptedAdapter.Text($"Turn {i}"))
            .ToArray();
        var adapter = new ScriptedAdapter(turnHandlers);
        var root = await BootFullSpineAsync(adapter);

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-cancel-race",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        using var stopCts = new CancellationTokenSource();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        var cancelSpammer = Task.Run(() =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    handle.Agent.Cancel(new AgentCancelCause("user"), new CancelOptions(KeepInbox: true));
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        for (var i = 0; i < 30; i++)
        {
            handle.Agent.Followup(new UserMessage($"u-{i}", [new TextBlock("hi")], new("user")));
            await handle.Agent.WhenIdleAsync();

            try
            {
                await handle.Agent.RunMaintenanceAsync(_ => Task.FromResult(i));
            }
            catch (OperationCanceledException)
            {
                // Expected if Cancel fired during maintenance.
            }
        }

        stopCts.Cancel();
        await cancelSpammer;

        Assert.Empty(errors);
    }

    [Fact]
    public async Task InStepRetry_WithStartsRequestSeries_LogsSingleRequestHeader()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.FailOnce(LlmFailureCodes.RateLimit, "429"),
            ScriptedAdapter.Text("Recovered!"));

        var root = await BootFullSpineAsync(adapter);
        root.On<PreStepPayload, PreStepDecision>(AgentKeys.PreStep, (payload, _) =>
            ValueTask.FromResult<PreStepDecision>(new PreStepDecision.Enter(payload.Messages, StartsRequestSeries: true)));

        var retries = 0;
        root.On<RequestErrorPayload, RequestErrorAction?>(AgentKeys.RequestError, (payload, next) =>
        {
            if (payload.Failure.Code == LlmFailureCodes.RateLimit && retries++ == 0)
                return ValueTask.FromResult<RequestErrorAction?>(RequestErrorAction.Retry);
            return next();
        });

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-series-retry",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1")));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Hello")], new("user")));
        await handle.Agent.WhenIdleAsync();

        var events = handle.Agent.Session.SnapshotEvents();
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.RequestHeader));
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.AssistantAttempt));
        Assert.Equal(1, events.Count(e => e.Type == SessionEventTypes.AssistantMessage));
    }

    [Fact]
    public async Task CancelDuringToolExecution_WithConcludeTurnAndKeepInbox_EndsTurnAsAbortedAndPreservesInbox()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.ToolCall("call-1", "cancel_and_conclude", "{}"),
            ScriptedAdapter.Text("Turn 2 processed kept steering"));

        var root = await BootFullSpineAsync(adapter);
        IAgent? agentRef = null;

        root.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<object, string>(
            name: "cancel_and_conclude",
            description: "Steers, cancels with KeepInbox, and concludes turn.",
            execute: (_, runCtx) =>
            {
                runCtx.ConcludeTurn();
                agentRef!.Steer(new UserMessage("kept-steer", [new TextBlock("Keep me for next turn")], new("hook")));
                agentRef.Cancel(new AgentCancelCause("user", "Cancelled mid-tool"), new CancelOptions(KeepInbox: true));
                return ValueTask.FromResult("done");
            },
            render: (_, v) => [new TextBlock(v)]));

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "s-tool-cancel-keep-inbox",
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1"),
            Setup: (_, a) => agentRef = a));

        handle.Agent.Followup(new UserMessage("u1", [new TextBlock("Run tool")], new("user")));
        await handle.Agent.WhenIdleAsync();

        var events = handle.Agent.Session.SnapshotEvents();
        var turnEnds = events
            .Where(e => e.Type == SessionEventTypes.TurnEnd)
            .Select(e => LosslessJson.Deserialize<TurnEndData>(e.Data))
            .ToList();

        Assert.Equal(2, turnEnds.Count);
        Assert.Equal("aborted", turnEnds[0].Reason.Kind);
        Assert.Equal("Cancelled mid-tool", turnEnds[0].Reason.Message);
        Assert.Equal("completed", turnEnds[1].Reason.Kind);
        Assert.Equal(2, adapter.Requests.Count);
        Assert.Contains(adapter.Requests[1].Messages.OfType<UserMessage>(), m => m.Id == "kept-steer");
    }

    [Fact]
    public async Task CreateAsync_WhenAgentConstructorFailsOnCorruptSeed_DisposesCreatedSession()
    {
        var adapter = new ScriptedAdapter();
        var root = await BootFullSpineAsync(adapter);
        var sessions = root.Get(SessionKeys.Sessions);

        var corruptSeed = new[]
        {
            new SessionEvent(
                Seq: 0,
                Time: 1000L,
                Type: SessionEventTypes.TurnStart,
                Data: LosslessJson.Snapshot(new JsonObject { ["turn"] = "not-an-integer" }, "corrupt-seed"))
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
                SessionId: "s-corrupt-seed",
                AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1"),
                Seed: corruptSeed)));

        Assert.Null(sessions.Get("s-corrupt-seed"));
    }
}
