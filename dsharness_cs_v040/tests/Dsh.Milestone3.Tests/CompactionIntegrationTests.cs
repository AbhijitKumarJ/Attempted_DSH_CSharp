using System.Runtime.CompilerServices;
using System.Text.Json;
using Cordis.Net;
using Dsh.Compaction.Basic;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Session.Projection;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class CompactionIntegrationTests
{
    [Fact]
    public async Task BasicCompaction_ReplaysExactSystemAndHistoryPrefix_WithCompactionPurpose()
    {
        var capturingAdapter = new CapturingSummaryAdapter("Compact summary of earlier work.");

        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, Auto: false)).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], capturingAdapter);
        var session = root.Get(SessionKeys.Sessions).Create("sess-compact");

        // Populate system head + request/header + verbose history + short tail.
        using var schemaDoc = JsonDocument.Parse("{}");
        var tool = new ToolSchema("bash", "Run command", schemaDoc.RootElement.Clone());
        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("sys-0", [new TextBlock("SYSTEM-PREFIX-EXACT")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.RequestHeader, new RequestHeaderEventData(new CallConfig("mock", "m1"), [tool]));
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u2", [new TextBlock("latest question")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var agent = new StubAgent(session, root, new ModelSelection("mock", "m1"));
        var engine = root.Get(CompactionKeys.Compaction);
        var res = await engine.CompactRegionAsync(u1.Seq, a1.Seq, agent);

        // Verify KV-cache prefix replay on the auxiliary summarization call.
        Assert.NotNull(capturingAdapter.LastOptions);
        Assert.Equal("compaction", capturingAdapter.LastOptions!.Purpose);
        Assert.Single(capturingAdapter.LastOptions.Tools!);
        Assert.Equal("bash", capturingAdapter.LastOptions.Tools![0].Name);
        Assert.IsType<SystemMessage>(capturingAdapter.LastOptions.Messages[0]);
        Assert.Equal("SYSTEM-PREFIX-EXACT", ((TextBlock)((SystemMessage)capturingAdapter.LastOptions.Messages[0]).Content[0]).Text);
        Assert.Equal(4, capturingAdapter.LastOptions.Messages.Count); // system + u1 + a1 + compaction-instruction

        // Verify surface replaced [u1..a1] with one checkpoint message while preserving node 0 and u2.
        var derived = session.DeriveMessages();
        Assert.Equal(3, derived.Count);
        Assert.IsType<SystemMessage>(derived[0]);
        var checkpoint = Assert.IsType<UserMessage>(derived[1]);
        Assert.True(CompactionCheckpoint.IsCheckpointSource(checkpoint.Source));
        Assert.Contains("<compacted-summary>", ((TextBlock)checkpoint.Content[0]).Text);
        Assert.Equal("latest question", ((TextBlock)((UserMessage)derived[2]).Content[0]).Text);
        Assert.True(res.FramedSummaryTokenCount < res.ShadowedTokenCount);

        // Verify compaction bracket events & pressure projection update.
        Assert.Equal(CompactionEventTypes.Start, session.EventAt(res.StartSeq)!.Type);
        Assert.Equal(CompactionEventTypes.Summary, session.EventAt(res.SummarySeq)!.Type);
        Assert.Equal(SessionEventTypes.UserMessage, session.EventAt(res.ReplacementSeq)!.Type);
        Assert.Equal(CompactionEventTypes.End, session.EventAt(res.EndSeq)!.Type);
        var startData = LosslessJson.Deserialize<CompactionStartData>(session.EventAt(res.StartSeq)!.Data);
        Assert.Equal(1, startData.Turn);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task CompactNowAsync_RunsInMaintenanceWithNullTurn_ToleratesTailAppendGrowth_AndFlushes()
    {
        var adapter = new ScriptedSummaryAdapter();
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, Auto: false)).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        var store = root.Get(SessionKeys.Sessions);
        var session = store.Create("sess-manual");

        var flushCount = 0;
        root.On(SessionKeys.Flush, s =>
        {
            if (ReferenceEquals(s, session)) Interlocked.Increment(ref flushCount);
            return ValueTask.CompletedTask;
        }, new EventOptions(Global: true));

        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u2", [new TextBlock("latest tail question with enough tokens")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var maintenanceEntered = false;
        var summaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSummary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        adapter.OnStream = async (_, ct) =>
        {
            summaryEntered.TrySetResult();
            await releaseSummary.Task.WaitAsync(ct);
            return [new TextBlock("Concise manual summary.")];
        };

        var agent = new StubAgent(
            session,
            root,
            new ModelSelection("mock", "m1"),
            onMaintenance: () => maintenanceEntered = true);

        var engine = root.Get(CompactionKeys.Compaction);
        var compactTask = engine.CompactNowAsync(agent, sourceCommandId: "cmd-manual-1");

        await summaryEntered.Task;
        // Append-only growth outside the selected span during manual /compact must be tolerated.
        session.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("u3", [new TextBlock("queued-after-start")], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));
        releaseSummary.TrySetResult();

        var res = await compactTask;
        Assert.NotNull(res);
        Assert.True(maintenanceEntered);
        Assert.Equal(1, flushCount);

        var startData = LosslessJson.Deserialize<CompactionStartData>(session.EventAt(res!.StartSeq)!.Data);
        var endData = LosslessJson.Deserialize<CompactionEndData>(session.EventAt(res.EndSeq)!.Data);
        Assert.Null(startData.Turn);
        Assert.Equal("cmd-manual-1", startData.SourceCommandId);
        Assert.Null(endData.Turn);
        Assert.Null(endData.Error);
        Assert.Equal("cmd-manual-1", endData.SourceCommandId);

        var derived = session.DeriveMessages();
        Assert.Equal(4, derived.Count); // system + checkpoint + u2 + u3
        Assert.Equal("queued-after-start", ((TextBlock)((UserMessage)derived[3]).Content[0]).Text);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SummaryError_WaterfallRetriesInsideSameBracket_AndShrinkFailureClosesLock()
    {
        var adapter = new ScriptedSummaryAdapter();
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, Auto: false)).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        var store = root.Get(SessionKeys.Sessions);

        // 1. SummaryError waterfall recovery inside the same compaction/start..end bracket.
        var session = store.Create("sess-retry");
        var imgProjection = new OffloadImageProjection();
        store.RegisterMessageProjection(imgProjection);

        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var u1 = session.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2400)), new ImageBlock("img-1", "image/png", Offloaded: false)], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1),
            new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u2", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var callCount = 0;
        adapter.OnStream = (opts, _) =>
        {
            callCount++;
            var hasNonOffloadedImg = opts.Messages.OfType<UserMessage>().Any(u => u.Content.OfType<ImageBlock>().Any(i => !i.Offloaded));
            if (hasNonOffloadedImg)
                throw new LlmException(new LlmFailure(LlmFailureCodes.ImageOffloadRequired, "Images must be offloaded."));
            return Task.FromResult<IReadOnlyList<ContentBlock>>([new TextBlock("Summary after image offload.")]);
        };

        var recoveryCount = 0;
        root.On<SummaryErrorPayload, bool>(CompactionKeys.SummaryError, async (payload, next) =>
        {
            if (payload.Error is LlmException { Failure.Code: LlmFailureCodes.ImageOffloadRequired })
            {
                recoveryCount++;
                session.Append(OffloadImageProjection.EventTypeName, new OffloadImageData(u1.Seq));
                return true;
            }
            return await next().ConfigureAwait(false);
        }, new EventOptions(Global: true));

        var engine = root.Get(CompactionKeys.Compaction);
        var agent = new StubAgent(session, root, new ModelSelection("mock", "m1"));
        var res = await engine.CompactRegionAsync(u1.Seq, a1.Seq, agent);

        Assert.Equal(2, callCount);
        Assert.Equal(1, recoveryCount);
        Assert.Equal(1, session.SnapshotEvents().Count(e => e.Type == CompactionEventTypes.Start));
        Assert.Equal(1, session.SnapshotEvents().Count(e => e.Type == CompactionEventTypes.End));

        // 2. Shrink failure throws ManualCompactionException("summary-failed") and closes compaction/end cleanly.
        var shrinkSession = store.Create("sess-shrink-fail");
        shrinkSession.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var su1 = shrinkSession.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("su1", [new TextBlock("short")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        shrinkSession.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("su2", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        adapter.OnStream = (_, _) => Task.FromResult<IReadOnlyList<ContentBlock>>([new TextBlock(new string('Z', 500))]);
        var shrinkEx = await Assert.ThrowsAsync<ManualCompactionException>(
            () => engine.CompactRegionAsync(su1.Seq, su1.Seq, new StubAgent(shrinkSession, root, new ModelSelection("mock", "m1"))));
        Assert.Equal("summary-failed", shrinkEx.Code);

        var shrinkEvents = shrinkSession.SnapshotEvents();
        Assert.Equal(1, shrinkEvents.Count(e => e.Type == CompactionEventTypes.Start));
        Assert.Equal(0, shrinkEvents.Count(e => e.Type == CompactionEventTypes.Summary));
        var shrinkEnd = Assert.Single(shrinkEvents, e => e.Type == CompactionEventTypes.End);
        Assert.Contains("did not shrink", LosslessJson.Deserialize<CompactionEndData>(shrinkEnd.Data).Error);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task BusyLock_RejectsActiveStart_WhileForkEndSeedClearsInheritedStart()
    {
        var adapter = new CapturingSummaryAdapter("Compact summary.");
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, Auto: false)).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        var store = root.Get(SessionKeys.Sessions);
        var engine = root.Get(CompactionKeys.Compaction);

        var session = store.Create("sess-busy");
        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u2", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        // Simulate an unmatched active compaction/start lock.
        session.Append(CompactionEventTypes.Start, new CompactionStartData("cmp-open", 1));

        var busyEx = await Assert.ThrowsAsync<ManualCompactionException>(
            () => engine.CompactRegionAsync(u1.Seq, a1.Seq, new StubAgent(session, root, new ModelSelection("mock", "m1"))));
        Assert.Equal("busy", busyEx.Code);

        // Fork appends session/end-seed after the inherited unmatched compaction/start -> forked session must compact cleanly.
        var forked = store.Fork("sess-busy");
        Assert.Contains(forked.SnapshotEvents(), e => e.Type == SessionEventTypes.EndSeed);
        forked.Append(SessionEventTypes.TurnStart, new TurnStartData(2));
        var forkRes = await engine.CompactRegionAsync(u1.Seq, a1.Seq, new StubAgent(forked, root, new ModelSelection("mock", "m1")));
        Assert.True(forkRes.FramedSummaryTokenCount < forkRes.ShadowedTokenCount);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SelectCompactableRange_RespectsSystemHeadAndToolPairingBalance()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();

        var meter = root.Get(CompactionKeys.TokenMeter);
        var session = root.Get(SessionKeys.Sessions).Create("sess-range");

        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 400))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 400))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        var a2 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a2", [new ToolCallBlock("c1", "bash", "{}")]), 2, 1), new SurfaceIntent(SurfaceOp.Append));
        var t1 = session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr1", new("c1", "bash"), [new TextBlock("tiny")]), 2, 1), new SurfaceIntent(SurfaceOp.Append));

        // RetainTokens=5 covers only t1 initially, so backup MUST pull keepFromIdx back past a2 (tool-call/result pair).
        var range = BasicCompactionEngine.SelectCompactableRange(session, meter.Measure(session), retainTokens: 5);
        Assert.NotNull(range);
        Assert.Equal((u1.Seq, a1.Seq), range!.Value);

        // If retainTokens keeps a2+t1+a1+u1 all together, returns null rather than touching node 0 system message.
        var none = BasicCompactionEngine.SelectCompactableRange(session, meter.Measure(session), retainTokens: 100_000);
        Assert.Null(none);
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, t1.Seq));
        Assert.False(ToolPairingBalance.IsBalancedBefore(session, t1.Seq));

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReactLoop_PreStep_PruneOnlySkipsSummarization_AndFullCompactionReducesHistory()
    {
        // Case 1: Prune-only brings pressure below threshold -> zero compaction summarization calls.
        var adapter1 = new MultiTurnAgentAdapter(
            contextWindow: 1500,
            defaultMaxTokens: 200,
            (_, _) => EmitTextChunks("First turn complete."),
            (_, _) => EmitTextChunks("Second turn after prune."));

        var root1 = await BootFullSpineWithCompactionAsync(
            adapter1,
            new BasicCompactionConfig(ThresholdRatio: 0.5, HeadroomTokens: 100, RetainTokens: 40, MaxTokens: 200, Auto: true),
            new ToolResultPrunerConfig(ThresholdChars: 120, HeadChars: 40, TailChars: 20));

        var factory1 = root1.Get(AgentKeys.Agents);
        await using var handle1 = await factory1.CreateAsync(new CreateAgentOptions(
            "sess-e2e-prune",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent1 = handle1.Agent;

        // Seed a large tool result that pushes TotalTokens >= threshold (750) while pruning shrinks it well below 750.
        agent1.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent1.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a0", [new ToolCallBlock("c0", "bash", "{}")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent1.Session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr0", new("c0", "bash"), [new TextBlock(new string('X', 4000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent1.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        agent1.Followup(new UserMessage("u-next", [new TextBlock("What next?")], new("user")));
        await agent1.WhenIdleAsync();

        Assert.DoesNotContain(adapter1.Requests, r => r.Purpose == "compaction");
        Assert.Contains(agent1.Session.SnapshotEvents(), e => e.Type == CompactionEventTypes.Prune);
        Assert.DoesNotContain(agent1.Session.SnapshotEvents(), e => e.Type == CompactionEventTypes.Summary);

        await root1.Fiber.DisposeAsync();

        // Case 2: Without pruner (or when text remains above threshold), PreStep triggers full LLM summarization.
        var adapter2 = new MultiTurnAgentAdapter(
            contextWindow: 1500,
            defaultMaxTokens: 200,
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("Compact prefix summary.")
                : EmitTextChunks("Turn answered with compacted prefix."),
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("Compact prefix summary.")
                : EmitTextChunks("Turn answered with compacted prefix."));

        var root2 = await BootFullSpineWithCompactionAsync(
            adapter2,
            new BasicCompactionConfig(ThresholdRatio: 0.4, HeadroomTokens: 100, RetainTokens: 20, MaxTokens: 200, Auto: true),
            prunerConfig: null);

        var factory2 = root2.Get(AgentKeys.Agents);
        await using var handle2 = await factory2.CreateAsync(new CreateAgentOptions(
            "sess-e2e-full",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent2 = handle2.Agent;

        agent2.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent2.Session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        agent2.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent2.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        agent2.Followup(new UserMessage("u2", [new TextBlock("Continue.")], new("user")));
        await agent2.WhenIdleAsync();

        Assert.Contains(adapter2.Requests, r => r.Purpose == "compaction");
        Assert.Contains(agent2.Session.SnapshotEvents(), e => e.Type == CompactionEventTypes.Summary);
        var mainReq = adapter2.Requests.Last(r => r.Purpose != "compaction");
        Assert.Contains(mainReq.Messages.OfType<UserMessage>(), m => CompactionCheckpoint.IsCheckpointSource(m.Source));

        await root2.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReactLoop_RequestError_ContextWindowExceeded_CompactsAndRetriesInSameStep()
    {
        var adapter = new MultiTurnAgentAdapter(
            contextWindow: 10_000,
            defaultMaxTokens: 200,
            (opts, _) =>
            {
                if (opts.Purpose == "compaction")
                    return EmitTextChunks("Overflow recovery summary.");

                // First main-turn request fails with ContextWindowExceeded; retry after compaction succeeds!
                var hasCheckpoint = opts.Messages.OfType<UserMessage>().Any(m => CompactionCheckpoint.IsCheckpointSource(m.Source));
                if (!hasCheckpoint)
                    return EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Prompt exceeded context window.");

                return EmitTextChunks("Recovered after overflow compaction.");
            },
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("Overflow recovery summary.")
                : EmitTextChunks("Recovered after overflow compaction."),
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("Overflow recovery summary.")
                : EmitTextChunks("Recovered after overflow compaction."));

        // High threshold ratio so PreStep pressure does NOT trigger first; overflow recovery handles it!
        var root = await BootFullSpineWithCompactionAsync(
            adapter,
            new BasicCompactionConfig(ThresholdRatio: 0.99, HeadroomTokens: 0, RetainTokens: 20, MaxTokens: 200, MaxOverflowRetries: 1, Auto: true),
            prunerConfig: null);

        var factory = root.Get(AgentKeys.Agents);
        await using var handle = await factory.CreateAsync(new CreateAgentOptions(
            "sess-e2e-overflow",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent = handle.Agent;

        agent.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent.Session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        agent.Followup(new UserMessage("u2", [new TextBlock("Proceed.")], new("user")));
        await agent.WhenIdleAsync();

        var events = agent.Session.SnapshotEvents();
        Assert.Single(events, e => e.Type == SessionEventTypes.AssistantAttempt);
        Assert.Single(events, e => e.Type == CompactionEventTypes.Summary);
        var lastTurnEnd = events.Last(e => e.Type == SessionEventTypes.TurnEnd);
        Assert.Equal("completed", LosslessJson.Deserialize<TurnEndData>(lastTurnEnd.Data).Reason.Kind);

        var finalAssistant = agent.Session.DeriveMessages().OfType<AssistantMessage>().Last();
        Assert.Equal("Recovered after overflow compaction.", ((TextBlock)finalAssistant.Content[0]).Text);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task CompactNowAsync_FlushesOnFailure_AndMaxTokensFinishFailsClosed()
    {
        var adapter = new FinishValidationAdapter();
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 5, Auto: false)).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        var store = root.Get(SessionKeys.Sessions);
        var session = store.Create("sess-fail-closed");

        var flushCount = 0;
        root.On(SessionKeys.Flush, s =>
        {
            if (ReferenceEquals(s, session)) Interlocked.Increment(ref flushCount);
            return ValueTask.CompletedTask;
        }, new EventOptions(Global: true));

        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u2", [new TextBlock("latest tail question")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var engine = root.Get(CompactionKeys.Compaction);
        var agent = new StubAgent(session, root, new ModelSelection("mock", "m1"));

        // MaxTokensFinish fails closed with LlmException("MAX_TOKENS"), closes compaction/end, and still flushes in finally.
        adapter.Mode = "max-tokens";
        var ex = await Assert.ThrowsAsync<LlmException>(() => engine.CompactNowAsync(agent));
        Assert.Equal("MAX_TOKENS", ex.Code);
        Assert.Equal(1, flushCount);
        var endEv = Assert.Single(session.SnapshotEvents(), e => e.Type == CompactionEventTypes.End);
        Assert.Contains("truncated at maxTokens", LosslessJson.Deserialize<CompactionEndData>(endEv.Data).Error);

        // ImageBlock in summary fails closed with UNSUPPORTED_CONTENT.
        adapter.Mode = "image";
        var imgEx = await Assert.ThrowsAsync<LlmException>(() => engine.CompactNowAsync(agent));
        Assert.Equal("UNSUPPORTED_CONTENT", imgEx.Code);
        Assert.Equal(2, flushCount);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReactLoop_MaxOverflowRetries_CapsRetryCount()
    {
        var adapter = new MultiTurnAgentAdapter(
            contextWindow: 10_000,
            defaultMaxTokens: 200,
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("First overflow summary.")
                : EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Still too big."),
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("First overflow summary.")
                : EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Still too big."),
            (opts, _) => opts.Purpose == "compaction"
                ? EmitTextChunks("Should not be called again.")
                : EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Still too big."));

        var root = await BootFullSpineWithCompactionAsync(
            adapter,
            new BasicCompactionConfig(ThresholdRatio: 0.99, HeadroomTokens: 0, RetainTokens: 20, MaxTokens: 200, MaxOverflowRetries: 1, Auto: true),
            prunerConfig: null);

        var factory = root.Get(AgentKeys.Agents);
        await using var handle = await factory.CreateAsync(new CreateAgentOptions(
            "sess-overflow-cap",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent = handle.Agent;

        agent.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent.Session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        agent.Followup(new UserMessage("u2", [new TextBlock("Proceed.")], new("user")));
        await agent.WhenIdleAsync();

        var events = agent.Session.SnapshotEvents();
        Assert.Single(events, e => e.Type == CompactionEventTypes.Summary);
        Assert.Equal(2, events.Count(e => e.Type == SessionEventTypes.AssistantAttempt));
        var lastTurnEnd = events.Last(e => e.Type == SessionEventTypes.TurnEnd);
        Assert.Equal("error", LosslessJson.Deserialize<TurnEndData>(lastTurnEnd.Data).Reason.Kind);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SummaryError_RespectsCompactionRetriesConfig_ZeroSkipsAndOneCaps()
    {
        // Part 1: CompactionRetries = 0 skips SummaryError recovery immediately.
        var adapter0 = new ScriptedSummaryAdapter
        {
            OnStream = (_, _) => throw new LlmException(new LlmFailure(LlmFailureCodes.ImageOffloadRequired, "Images must be offloaded."))
        };
        var root0 = new HarnessContext();
        await root0.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root0.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root0.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root0.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root0.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, CompactionRetries: 0, Auto: false)).AwaitAsync();
        root0.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter0);

        var session0 = root0.Get(SessionKeys.Sessions).Create("sess-retries-0");
        session0.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var u0 = session0.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u0", [new TextBlock(new string('A', 1000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        session0.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u0-tail", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var recoveryCalls0 = 0;
        root0.On<SummaryErrorPayload, bool>(CompactionKeys.SummaryError, (_, _) =>
        {
            recoveryCalls0++;
            // Safety cap so unfixed code fails assertion instead of looping forever.
            return ValueTask.FromResult(recoveryCalls0 <= 3);
        }, new EventOptions(Global: true));

        await Assert.ThrowsAsync<LlmException>(() =>
            root0.Get(CompactionKeys.Compaction).CompactRegionAsync(u0.Seq, u0.Seq, new StubAgent(session0, root0, new ModelSelection("mock", "m1"))));
        Assert.Equal(0, recoveryCalls0);
        Assert.Single(session0.SnapshotEvents(), e => e.Type == CompactionEventTypes.End);
        await root0.Fiber.DisposeAsync();

        // Part 2: CompactionRetries = 1 caps recovery at 1 retry and closes a single compaction/end.
        var adapter1 = new ScriptedSummaryAdapter
        {
            OnStream = (_, _) => throw new LlmException(new LlmFailure(LlmFailureCodes.ImageOffloadRequired, "Persistent failure."))
        };
        var root1 = new HarnessContext();
        await root1.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root1.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root1.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, CompactionRetries: 1, Auto: false)).AwaitAsync();
        root1.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter1);

        var session1 = root1.Get(SessionKeys.Sessions).Create("sess-retries-1");
        session1.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var u1 = session1.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 1000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        session1.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1-tail", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        var recoveryCalls1 = 0;
        root1.On<SummaryErrorPayload, bool>(CompactionKeys.SummaryError, (_, _) =>
        {
            recoveryCalls1++;
            // Safety guard so an unbounded loop fails the assertion instead of hanging.
            return ValueTask.FromResult(recoveryCalls1 <= 5);
        }, new EventOptions(Global: true));

        await Assert.ThrowsAsync<LlmException>(() =>
            root1.Get(CompactionKeys.Compaction).CompactRegionAsync(u1.Seq, u1.Seq, new StubAgent(session1, root1, new ModelSelection("mock", "m1"))));
        Assert.Equal(1, recoveryCalls1);
        Assert.Single(session1.SnapshotEvents(), e => e.Type == CompactionEventTypes.Start);
        Assert.Single(session1.SnapshotEvents(), e => e.Type == CompactionEventTypes.End);
        await root1.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task CompactRegionAsync_StaleSpanShrinkAndAsyncLockGap_RaisesSurfaceChangedAndPreventsDoubleLock()
    {
        // Part A: Surface shrink before PrepareSnapshot retry raises ManualCompactionException("surface-changed"), never ArgumentOutOfRangeException.
        var adapter = new ScriptedSummaryAdapter
        {
            OnStream = (_, _) => throw new LlmException(new LlmFailure(LlmFailureCodes.ImageOffloadRequired, "Needs offload."))
        };
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, CompactionRetries: 1, Auto: false)).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);

        var session = root.Get(SessionKeys.Sessions).Create("sess-shrink-guard");
        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var p1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("p1", [new TextBlock("p1")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var p2 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("p2", [new TextBlock("p2")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        var p3 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("p3", [new TextBlock("p3")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 400))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 400))]), 1, 2), new SurfaceIntent(SurfaceOp.Append));

        root.On<SummaryErrorPayload, bool>(CompactionKeys.SummaryError, (payload, _) =>
        {
            // Shrink prefix [p1..p3] -> 1 checkpoint so Nodes.Count (4) <= startIdx (4) on retry PrepareSnapshot.
            var shrunkMsg = new UserMessage("shrunk", [new TextBlock("shrunk")], CompactionCheckpoint.CreateSource("ext"));
            payload.Session.Append(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(shrunkMsg),
                new SurfaceIntent(SurfaceOp.Replace(p1.Seq, p3.Seq), SourceEventSeqs: [p1.Seq, p2.Seq, p3.Seq]));
            return ValueTask.FromResult(true);
        }, new EventOptions(Global: true));

        var engine = root.Get(CompactionKeys.Compaction);
        var ex = await Assert.ThrowsAsync<ManualCompactionException>(() =>
            engine.CompactRegionAsync(u1.Seq, a1.Seq, new StubAgent(session, root, new ModelSelection("mock", "m1"))));
        Assert.Equal("surface-changed", ex.Code);
        Assert.Single(session.SnapshotEvents(), e => e.Type == CompactionEventTypes.End);
        await root.Fiber.DisposeAsync();

        // Part B: Async lock gap during ResolveSpecAsync must not allow two concurrent CompactRegionAsync calls to both acquire compaction/start.
        var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamEntered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gapAdapter = new BarrierResolveAdapter(entered1, entered2, release1, release2, streamEntered1, releaseStream1);

        var rootGap = new HarnessContext();
        await rootGap.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await rootGap.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootGap.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await rootGap.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await rootGap.Plugin(new BasicCompactionPlugin(), new BasicCompactionConfig(RetainTokens: 10, Auto: false)).AwaitAsync();
        rootGap.Get(LlmKeys.Llm).RegisterAdapter(["mock"], gapAdapter);

        var gapSession = rootGap.Get(SessionKeys.Sessions).Create("sess-lock-gap");
        gapSession.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var gu1 = gapSession.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("gu1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        gapSession.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("gu2", [new TextBlock("tail")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var gapAgent = new StubAgent(gapSession, rootGap, new ModelSelection("mock", "m1"));
        var gapEngine = rootGap.Get(CompactionKeys.Compaction);

        var t1 = gapEngine.CompactRegionAsync(gu1.Seq, gu1.Seq, gapAgent);
        await entered1.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var t2 = gapEngine.CompactRegionAsync(gu1.Seq, gu1.Seq, gapAgent);
        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Release t1 into StreamAsync so it holds compaction/start lock, then release t2 from ResolveSpecAsync.
        release1.TrySetResult();
        await streamEntered1.Task.WaitAsync(TimeSpan.FromSeconds(3));
        release2.TrySetResult();

        var busyEx = await Assert.ThrowsAsync<ManualCompactionException>(() => t2);
        Assert.Equal("busy", busyEx.Code);

        releaseStream1.TrySetResult();
        await t1;
        Assert.Single(gapSession.SnapshotEvents(), e => e.Type == CompactionEventTypes.Start);

        await rootGap.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReactLoop_OverflowRetries_ResetsPerTurnAndStep_InMultiTurnSession()
    {
        var compactionCalls = 0;
        var adapter = new MultiTurnAgentAdapter(
            contextWindow: 10_000,
            defaultMaxTokens: 200,
            (opts, _) =>
            {
                if (opts.Purpose == "compaction")
                {
                    var n = Interlocked.Increment(ref compactionCalls);
                    return EmitTextChunks(n == 1 ? "First overflow summary." : "Second overflow summary.");
                }

                var hasU3 = opts.Messages.OfType<UserMessage>().Any(m => m.Id == "u3");
                var hasFirstSummary = opts.Messages.OfType<UserMessage>()
                    .Any(m => CompactionCheckpoint.IsCheckpointSource(m.Source) && m.Content.OfType<TextBlock>().Any(t => t.Text.Contains("First overflow summary.")));
                var hasSecondSummary = opts.Messages.OfType<UserMessage>()
                    .Any(m => CompactionCheckpoint.IsCheckpointSource(m.Source) && m.Content.OfType<TextBlock>().Any(t => t.Text.Contains("Second overflow summary.")));

                if (!hasU3 && !hasFirstSummary)
                    return EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Turn 2 exceeded context window.");
                if (hasU3 && !hasSecondSummary)
                    return EmitErrorChunks(LlmFailureCodes.ContextWindowExceeded, "Turn 3 exceeded context window.");

                return EmitTextChunks(hasU3 ? "Turn 3 recovered." : new string('Y', 400));
            });

        var root = await BootFullSpineWithCompactionAsync(
            adapter,
            new BasicCompactionConfig(ThresholdRatio: 0.99, HeadroomTokens: 0, RetainTokens: 20, MaxTokens: 200, MaxOverflowRetries: 1, Auto: true),
            prunerConfig: null);

        var factory = root.Get(AgentKeys.Agents);
        await using var handle = await factory.CreateAsync(new CreateAgentOptions(
            "sess-multi-overflow",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent = handle.Agent;

        agent.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent.Session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('A', 2000))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('B', 2000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        // Turn 2 recovers from ContextWindowExceeded (consumes 1 overflow retry on Turn 2, Step 1).
        agent.Followup(new UserMessage("u2", [new TextBlock(new string('C', 400))], new("user")));
        await agent.WhenIdleAsync();

        // Turn 3 must get a fresh overflow retry budget and recover cleanly as well.
        agent.Followup(new UserMessage("u3", [new TextBlock("Proceed turn 3.")], new("user")));
        await agent.WhenIdleAsync();

        var events = agent.Session.SnapshotEvents();
        Assert.Equal(2, events.Count(e => e.Type == CompactionEventTypes.Summary));
        var turnEnds = events.Where(e => e.Type == SessionEventTypes.TurnEnd).Select(e => LosslessJson.Deserialize<TurnEndData>(e.Data)).ToList();
        Assert.Equal(3, turnEnds.Count);
        Assert.All(turnEnds, te => Assert.Equal("completed", te.Reason.Kind));

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReactLoop_PreStep_PruneOnlyAfterAnchoredAssistant_SkipsSummarization()
    {
        var adapter = new MultiTurnAgentAdapter(
            contextWindow: 1500,
            defaultMaxTokens: 200,
            (_, _) => EmitTextChunks("Second turn after prune."));

        var root = await BootFullSpineWithCompactionAsync(
            adapter,
            new BasicCompactionConfig(ThresholdRatio: 0.5, HeadroomTokens: 100, RetainTokens: 10, MaxTokens: 200, Auto: true),
            new ToolResultPrunerConfig(ThresholdChars: 120, HeadChars: 40, TailChars: 20));

        var factory = root.Get(AgentKeys.Agents);
        await using var handle = await factory.CreateAsync(new CreateAgentOptions(
            "sess-e2e-prune-anchored",
            AgentOptions: new AgentOptions("mock", "m1")));
        var agent = handle.Agent;

        // Seed Turn 1 with a compactable prefix + huge tool result followed by an AssistantMessage carrying high provider Usage (>= threshold 750).
        agent.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        agent.Session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u0", [new TextBlock(new string('Q', 120))], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a0", [new ToolCallBlock("c0", "bash", "{}")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr0", new("c0", "bash"), [new TextBlock(new string('X', 4000))]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(
            new AssistantMessage("a1", [new TextBlock("Tool finished.")], Usage: new TokenUsage(InputTokens: 1200, OutputTokens: 40)), 1, 2), new SurfaceIntent(SurfaceOp.Append));
        agent.Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        agent.Followup(new UserMessage("u-next", [new TextBlock("What next?")], new("user")));
        await agent.WhenIdleAsync();

        Assert.DoesNotContain(adapter.Requests, r => r.Purpose == "compaction");
        Assert.Contains(agent.Session.SnapshotEvents(), e => e.Type == CompactionEventTypes.Prune);
        Assert.DoesNotContain(agent.Session.SnapshotEvents(), e => e.Type == CompactionEventTypes.Summary);

        await root.Fiber.DisposeAsync();
    }

    private sealed class BarrierResolveAdapter(
        TaskCompletionSource entered1,
        TaskCompletionSource entered2,
        TaskCompletionSource release1,
        TaskCompletionSource release2,
        TaskCompletionSource streamEntered1,
        TaskCompletionSource releaseStream1) : ILlmAdapter
    {
        private int _resolveCalls;

        public async ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref _resolveCalls);
            if (n == 1)
            {
                entered1.TrySetResult();
                await release1.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (n == 2)
            {
                entered2.TrySetResult();
                await release2.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return new ResolvedModelInfo(model, ContextWindow: 16_000, DefaultMaxTokens: 2048);
        }

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            streamEntered1.TrySetResult();
            await releaseStream1.Task.WaitAsync(ct).ConfigureAwait(false);
            yield return new BlockStartChunk(0, "text");
            yield return new TextDeltaChunk(0, "Short summary.");
            yield return new BlockEndChunk(0, new TextBlock("Short summary."));
            yield return new UsageChunk(new TokenUsage(100, 10));
            yield return new FinishChunk(new StopFinish());
        }
    }

    private sealed class FinishValidationAdapter : ILlmAdapter
    {
        public string Mode { get; set; } = "max-tokens";

        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            ValueTask.FromResult(new ResolvedModelInfo(model, ContextWindow: 16_000, DefaultMaxTokens: 2048));

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (Mode == "max-tokens")
            {
                yield return new BlockStartChunk(0, "text");
                yield return new TextDeltaChunk(0, "partial");
                yield return new BlockEndChunk(0, new TextBlock("partial"));
                yield return new FinishChunk(new MaxTokensFinish());
                yield break;
            }

            if (Mode == "image")
            {
                yield return new BlockEndChunk(0, new ImageBlock("img-bad", "image/png"));
                yield return new FinishChunk(new StopFinish());
                yield break;
            }

            yield return new FinishChunk(new StopFinish());
        }
    }

    private static async Task<HarnessContext> BootFullSpineWithCompactionAsync(
        ILlmAdapter adapter,
        BasicCompactionConfig compactionConfig,
        ToolResultPrunerConfig? prunerConfig)
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(PersonaPrefix: "You are a test agent.")).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        if (prunerConfig is not null)
            await root.Plugin(new ToolResultPrunerPlugin(), prunerConfig).AwaitAsync();
        await root.Plugin(new BasicCompactionPlugin(), compactionConfig).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);
        return root;
    }

    private static async IAsyncEnumerable<StreamChunk> EmitTextChunks(string text)
    {
        await Task.Yield();
        yield return new BlockStartChunk(0, "text");
        yield return new TextDeltaChunk(0, text);
        yield return new BlockEndChunk(0, new TextBlock(text));
        yield return new UsageChunk(new TokenUsage(100, 15));
        yield return new FinishChunk(new StopFinish());
    }

    private static async IAsyncEnumerable<StreamChunk> EmitErrorChunks(string code, string message)
    {
        await Task.Yield();
        yield return new FinishChunk(new ErrorFinish(new LlmFailure(code, message, Retryable: false)));
    }

    private sealed class OffloadImageProjection : ISessionMessageProjection
    {
        public const string EventTypeName = "image/offloaded";
        public string EventType => EventTypeName;

        public IReadOnlyDictionary<int, Message> Project(
            SessionEvent projectionEvent,
            IReadOnlyList<SessionEvent> log,
            IReadOnlyDictionary<int, Message> currentOverrides)
        {
            var data = LosslessJson.Deserialize<OffloadImageData>(projectionEvent.Data);
            var targetEv = log[data.TargetSeq];
            var baseMsg = currentOverrides.TryGetValue(data.TargetSeq, out var existing)
                ? existing
                : LosslessJson.Deserialize<UserMessageEventData>(targetEv.Data).Message;

            if (baseMsg is not UserMessage um)
                return new Dictionary<int, Message>();

            var blocks = um.Content
                .Select(b => b is ImageBlock img ? img with { Offloaded = true } : b)
                .ToArray();
            return new Dictionary<int, Message> { [data.TargetSeq] = um with { Content = blocks } };
        }
    }

    private sealed class CapturingSummaryAdapter(string reply) : ILlmAdapter
    {
        public GenerateOptions? LastOptions { get; private set; }

        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            ValueTask.FromResult(new ResolvedModelInfo(
                model,
                ContextWindow: 16_000,
                DefaultMaxTokens: 2048,
                InputModalities: new HashSet<string> { "text", "image" }));

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastOptions = options;
            await Task.Yield();
            yield return new BlockStartChunk(0, "text");
            yield return new TextDeltaChunk(0, reply);
            yield return new BlockEndChunk(0, new TextBlock(reply));
            yield return new UsageChunk(new TokenUsage(500, 20));
            yield return new FinishChunk(new StopFinish());
        }
    }

    private sealed class ScriptedSummaryAdapter : ILlmAdapter
    {
        public Func<GenerateOptions, CancellationToken, Task<IReadOnlyList<ContentBlock>>>? OnStream { get; set; }

        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            ValueTask.FromResult(new ResolvedModelInfo(
                model,
                ContextWindow: 16_000,
                DefaultMaxTokens: 2048,
                InputModalities: new HashSet<string> { "text", "image" }));

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var blocks = OnStream is not null
                ? await OnStream(options, ct).ConfigureAwait(false)
                : [new TextBlock("Default summary.")];

            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is TextBlock tb)
                {
                    yield return new BlockStartChunk(i, "text");
                    yield return new TextDeltaChunk(i, tb.Text);
                    yield return new BlockEndChunk(i, tb);
                }
            }
            yield return new UsageChunk(new TokenUsage(200, 20));
            yield return new FinishChunk(new StopFinish());
        }
    }

    private sealed class MultiTurnAgentAdapter(
        int contextWindow,
        int defaultMaxTokens,
        params Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>>[] handlers) : ILlmAdapter
    {
        private int _index;
        public List<GenerateOptions> Requests { get; } = [];

        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            ValueTask.FromResult(new ResolvedModelInfo(model, ContextWindow: contextWindow, DefaultMaxTokens: defaultMaxTokens));

        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default)
        {
            lock (Requests) { Requests.Add(options); }
            var idx = Math.Min(Interlocked.Increment(ref _index) - 1, handlers.Length - 1);
            return handlers[idx](options, ct);
        }
    }

    private sealed class StubAgent(
        Dsh.Core.Session.Session session,
        HarnessContext ctx,
        ModelSelection model,
        Action? onMaintenance = null) : IAgent
    {
        public string Id => session.Id;
        public Dsh.Core.Session.Session Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options => new(model.Provider, model.Model);
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox => throw new NotImplementedException();
        public ModelSelection? CurrentModel() => model;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task)
        {
            onMaintenance?.Invoke();
            return task(CancellationToken.None);
        }
        public Task WhenIdleAsync() => Task.CompletedTask;
    }
}
