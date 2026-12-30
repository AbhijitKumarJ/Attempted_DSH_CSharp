using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.Session.Tests;

public sealed class ScopeAndSessionTests
{
    private sealed class TestLayer : IScopeLayer
    {
        public NamedEntries<string> Values { get; } = new();
        public AnonymousEntries<string> Notes { get; } = new();
        public bool IsEmpty => Values.IsEmpty && Notes.IsEmpty;
    }

    [Fact]
    public async Task Scope_DownwardInheritance_UpwardEvents_AndCycleDetection()
    {
        var root = new HarnessContext();
        var presetKey = new object();
        var agentA = new object();
        var agentB = new object();

        var layers = new ScopedLayers<TestLayer>(() => new TestLayer());
        layers.Global.Values.Set(root, "persona", "global");

        await using var presetScope = ScopeRuntime.CreateScope(root, presetKey);
        await using var scopeA = ScopeRuntime.CreateScope(root, agentA, parentKey: presetKey);
        await using var scopeB = ScopeRuntime.CreateScope(root, agentB);

        layers.GetOrCreateFor(presetScope.Context).Values.Set(presetScope.Context, "persona", "preset");
        layers.GetOrCreateFor(scopeA.Context).Values.Set(scopeA.Context, "tool", "agentA-only");

        // Downward inheritance: agentA sees Global -> Preset -> AgentA
        var mergedA = new Dictionary<string, string>();
        foreach (var layer in layers.LayersFor(agentA))
            foreach (var (k, v) in layer.Values.Snapshot())
                mergedA[k] = v;

        Assert.Equal("preset", mergedA["persona"]);
        Assert.Equal("agentA-only", mergedA["tool"]);

        // Upward events: event targeting agentA reaches Global + Preset + AgentA, NOT AgentB.
        var ping = new EventKey<string>("demo/ping");
        var received = new List<string>();
        root.On(ping, _ => received.Add("global"));
        presetScope.Context.On(ping, _ => received.Add("preset"));
        scopeA.Context.On(ping, _ => received.Add("agentA"));
        scopeB.Context.On(ping, _ => received.Add("agentB"));

        root.Events.Emit(ping, "hi", ScopeRuntime.Target<object>(agentA));
        Assert.Equal(["global", "preset", "agentA"], received);

        // Cycle check rejects linking presetKey under its own descendant agentA.
        Assert.Throws<InvalidOperationException>(() => ScopeRuntime.BindScopeParent(presetKey, agentA));
    }

    [Fact]
    public async Task Scope_ParentFiberDisposal_UnbindsParentLink_AndUnscopedEventNeverMatchesScopedListener()
    {
        var root = new HarnessContext();
        var parentKey = new object();
        var childKey = new object();

        var parentScope = ScopeRuntime.CreateScope(root, parentKey);
        var childScope = ScopeRuntime.CreateScope(parentScope.Context, childKey, parentKey: parentKey);

        Assert.Equal([childKey, parentKey], ScopeRuntime.ScopeChainOf(childKey));

        // Disposing parentScope directly disposes child fiber via parent fiber teardown;
        // ADR-010 inner.Effect must unbind childKey's parent link without calling childScope.DisposeAsync().
        await parentScope.DisposeAsync();

        Assert.Equal([childKey], ScopeRuntime.ScopeChainOf(childKey));
        await childScope.DisposeAsync();

        // Unscoped event (ScopeTarget<object>(null)) never matches a scoped listener.
        var scopedKey = new object();
        await using var scoped = ScopeRuntime.CreateScope(root, scopedKey);

        var ping = new EventKey<string>("demo/unscoped");
        var received = new List<string>();
        root.On(ping, _ => received.Add("global"));
        scoped.Context.On(ping, _ => received.Add("scoped"));

        var unscopedTarget = ScopeRuntime.Target<object>(null);
        Assert.True(unscopedTarget.Matches(root));
        Assert.False(unscopedTarget.Matches(scoped.Context));

        root.Events.Emit(ping, "hi", unscopedTarget);
        Assert.Equal(["global"], received);

        // TargetFromContext preserves the context's scope key.
        var fromScoped = ScopeRuntime.TargetFromContext<object>(scoped.Context);
        Assert.Same(scopedKey, fromScoped.Key);
    }

    [Fact]
    public async Task ScopedLayers_PruneIfEmpty_RemovesEmptyLayersAndPreservesGlobal()
    {
        var root = new HarnessContext();
        var scopeKey = new object();

        var layers = new ScopedLayers<TestLayer>(() => new TestLayer());
        layers.Global.Values.Set(root, "persona", "global");

        await using var scope = ScopeRuntime.CreateScope(root, scopeKey);
        var scopedLayer = layers.GetOrCreateFor(scope.Context);
        var namedEffect = scopedLayer.Values.Set(scope.Context, "tool", "bash");
        var anonEffect = scopedLayer.Notes.Add(scope.Context, "note-1");

        Assert.Equal(1, layers.ScopedLayerCount);
        Assert.Equal(2, layers.LayersFor(scopeKey).Count);

        // Non-empty layer is not pruned.
        layers.PruneIfEmpty(scopeKey);
        Assert.Equal(1, layers.ScopedLayerCount);

        await namedEffect.DisposeAsync();
        layers.PruneIfEmpty(scopeKey);
        Assert.Equal(1, layers.ScopedLayerCount);

        // Once both named and anonymous entries are disposed, layer is empty and pruned.
        await anonEffect.DisposeAsync();
        layers.PruneIfEmpty(scopeKey);
        Assert.Equal(0, layers.ScopedLayerCount);

        // Global is always preserved even when pruning null or after scoped pruning.
        layers.PruneIfEmpty(null);
        var globalOnly = layers.LayersFor(scopeKey);
        Assert.Single(globalOnly);
        Assert.Same(layers.Global, globalOnly[0]);
        Assert.Single(layers.Global.Values.Snapshot());
    }

    [Fact]
    public void LosslessJson_Snapshot_RejectsNullAndNonFiniteNumbers()
    {
        Assert.Throws<ArgumentNullException>(() => LosslessJson.Snapshot(null!, "test-null"));
        Assert.Throws<InvalidOperationException>(() => LosslessJson.Snapshot(double.NaN, "test-nan"));
        Assert.Throws<InvalidOperationException>(() => LosslessJson.Snapshot(double.PositiveInfinity, "test-pos-inf"));
        Assert.Throws<InvalidOperationException>(() => LosslessJson.Snapshot(double.NegativeInfinity, "test-neg-inf"));
        Assert.Throws<InvalidOperationException>(() => LosslessJson.Snapshot(new ScorePayload(double.NaN), "test-nested-nan"));
        Assert.Throws<InvalidOperationException>(() => LosslessJson.Snapshot(default(JsonElement), "test-undefined"));
    }

    [Fact]
    public void LosslessJson_Snapshot_ClonesJsonElementDetachedFromCallerDocument()
    {
        JsonElement detached;
        using (var doc = JsonDocument.Parse("""{"nested":{"key":"value"},"count":42}"""))
        {
            detached = LosslessJson.Snapshot(doc.RootElement, "detached-element");
        }

        Assert.Equal("value", detached.GetProperty("nested").GetProperty("key").GetString());
        Assert.Equal(42, detached.GetProperty("count").GetInt32());
    }

    [Fact]
    public void LosslessJson_RoundTripsPolymorphicMessagesContentBlocksAndSurfaceOps()
    {
        Message[] messages =
        [
            new SystemMessage("m1", [new TextBlock("sys")]),
            new DeveloperMessage("m2", [new TextBlock("dev")]),
            new UserMessage(
                "m3",
                [
                    new TextBlock("hello"),
                    new ImageBlock("att-1", "image/png", Offloaded: true),
                    new FileBlock("att-2", "spec.pdf", "application/pdf")
                ],
                new UserMessageSource("cli", "stdin")),
            new AssistantMessage(
                "m4",
                [
                    new ReasoningBlock("thinking", "sig-1"),
                    new ToolCallBlock("call-1", "read_file", """{"path":"a.txt"}""")
                ],
                Interrupted: false,
                Usage: new TokenUsage(10, 20, CacheReadTokens: 3, CacheWriteTokens: 4)),
            new ToolResultMessage(
                "m5",
                new ToolResultSource("call-1", "read_file"),
                [new TextBlock("contents")],
                IsError: true,
                ErrorCode: "ENOENT")
        ];

        var expectedRoles = new[] { "system", "developer", "user", "assistant", "tool" };
        for (var i = 0; i < messages.Length; i++)
        {
            var snap = LosslessJson.Snapshot(messages[i], $"msg-{i}");
            Assert.Equal(expectedRoles[i], snap.GetProperty("role").GetString());

            var roundTripped = LosslessJson.Deserialize<Message>(snap);
            Assert.Equal(messages[i].Id, roundTripped.Id);
            Assert.Equal(messages[i].GetType(), roundTripped.GetType());
        }

        var assistantSnap = LosslessJson.Snapshot(messages[3], "assistant-check");
        Assert.Equal("reasoning", assistantSnap.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("tool-call", assistantSnap.GetProperty("content")[1].GetProperty("type").GetString());
        var roundTrippedAssistant = Assert.IsType<AssistantMessage>(LosslessJson.Deserialize<Message>(assistantSnap));
        Assert.Equal(new TokenUsage(10, 20, 3, 4), roundTrippedAssistant.Usage);

        var blockSnap = LosslessJson.Snapshot(new ToolCallBlock("c1", "bash", "{}"), "block-check");
        Assert.Equal("tool-call", blockSnap.GetProperty("type").GetString());
        var roundTrippedBlock = Assert.IsType<ToolCallBlock>(LosslessJson.Deserialize<ContentBlock>(blockSnap));
        Assert.Equal("bash", roundTrippedBlock.Name);

        var headerData = new RequestHeaderEventData(
            new CallConfig("deepseek", "deepseek-chat", MaxTokens: 4096, ReasoningEffort: "medium"),
            [new ToolSchema("bash", "Run shell", LosslessJson.Snapshot(new JsonObject { ["type"] = "object" }, "schema"), DeferLoading: true)]);
        var headerSnap = LosslessJson.Snapshot(headerData, "req-header");
        var roundTrippedHeader = LosslessJson.Deserialize<RequestHeaderEventData>(headerSnap);
        Assert.Equal("deepseek-chat", roundTrippedHeader.Config.Model);
        Assert.Single(roundTrippedHeader.Tools);
        Assert.True(roundTrippedHeader.Tools[0].DeferLoading);

        var appendSnap = LosslessJson.Snapshot(SurfaceOp.Append, "op-append");
        Assert.Equal("append", appendSnap.GetProperty("op").GetString());
        Assert.IsType<AppendSurfaceOp>(LosslessJson.Deserialize<SurfaceOp>(appendSnap));

        var replaceOp = SurfaceOp.Replace(1, 5);
        var replaceSnap = LosslessJson.Snapshot(replaceOp, "op-replace");
        Assert.Equal("replace", replaceSnap.GetProperty("op").GetString());
        var roundTrippedReplace = Assert.IsType<ReplaceSurfaceOp>(LosslessJson.Deserialize<SurfaceOp>(replaceSnap));
        Assert.Equal(1, roundTrippedReplace.StartSeq);
        Assert.Equal(5, roundTrippedReplace.EndSeq);

        var appendEvent = new SessionEvent(0, 1000L, SessionEventTypes.UserMessage, appendSnap, SurfaceOp.Append);
        Assert.True(appendEvent.IsSurfaceEvent);
        Assert.True(appendEvent.IsAppendSurfaceEvent);
        Assert.False(appendEvent.IsReplacementSurfaceEvent);

        var replaceEvent = new SessionEvent(1, 1001L, SessionEventTypes.UserMessage, replaceSnap, replaceOp, [0]);
        Assert.True(replaceEvent.IsSurfaceEvent);
        Assert.False(replaceEvent.IsAppendSurfaceEvent);
        Assert.True(replaceEvent.IsReplacementSurfaceEvent);

        var logOnlyEvent = new SessionEvent(2, 1002L, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(1), "turn-start"));
        Assert.False(logOnlyEvent.IsSurfaceEvent);

        var inner = new InvalidOperationException("boom");
        var ex = new HarnessException("tool failed", "TOOL_ERR", inner);
        Assert.Equal("tool failed", ex.Message);
        Assert.Equal("TOOL_ERR", ex.Code);
        Assert.Same(inner, ex.InnerException);
    }

    [Fact]
    public void SessionEventTypes_IsSurfaceEligible_MatchesOnlyMessageProducingEvents()
    {
        Assert.Equal(1, SessionEventTypes.CurrentFormatVersion);

        string[] surfaceTypes =
        [
            SessionEventTypes.SystemMessage,
            SessionEventTypes.DeveloperMessage,
            SessionEventTypes.UserMessage,
            SessionEventTypes.AssistantMessage,
            SessionEventTypes.ToolResult
        ];
        foreach (var t in surfaceTypes)
            Assert.True(SessionEventTypes.IsSurfaceEligible(t), $"Expected {t} to be surface-eligible.");

        string[] logOnlyTypes =
        [
            SessionEventTypes.TurnStart,
            SessionEventTypes.TurnEnd,
            SessionEventTypes.StepStart,
            SessionEventTypes.StepEnd,
            SessionEventTypes.AssistantAttempt,
            SessionEventTypes.ToolCall,
            SessionEventTypes.RequestHeader,
            SessionEventTypes.RequestContext,
            SessionEventTypes.EndSeed,
            "custom/unknown"
        ];
        foreach (var t in logOnlyTypes)
            Assert.False(SessionEventTypes.IsSurfaceEligible(t), $"Expected {t} to NOT be surface-eligible.");
    }

    private sealed class ImageOffloadProjection : ISessionMessageProjection
    {
        public string EventType => "image/offload";

        public IReadOnlyDictionary<int, Message> Project(
            SessionEvent projectionEvent,
            IReadOnlyList<SessionEvent> log,
            IReadOnlyDictionary<int, Message> currentOverrides)
        {
            var targetSeq = projectionEvent.Data.GetProperty("targetSeq").GetInt32();
            var original = SurfaceManager.DeriveEventMessage(log[targetSeq], currentOverrides);
            if (original is UserMessage um)
            {
                var updated = um with { Content = [new TextBlock("[image offloaded]")] };
                return new Dictionary<int, Message> { [targetSeq] = updated };
            }
            return new Dictionary<int, Message>();
        }
    }

    [Fact]
    public async Task Surface_ReplacementSplicing_SystemHeadProtection_AndMessageProjection()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);

        store.RegisterMessageProjection(new ImageOffloadProjection());
        var session = store.Create("s1", new CreateSessionOptions("/workspace"));

        var s0 = session.Append(SessionEventTypes.SystemMessage,
            new SystemMessageEventData(new SystemMessage("m0", [new TextBlock("System prompt")])),
            new SurfaceIntent(SurfaceOp.Append));

        var u1 = session.Append(SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("m1", [new TextBlock("Old turn 1")], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));

        var a2 = session.Append(SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(new AssistantMessage("m2", [new TextBlock("Old reply 1")]), Turn: 1, Step: 1),
            new SurfaceIntent(SurfaceOp.Append));

        var u3 = session.Append(SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("m3", [new ImageBlock("img1", "image/png")], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));

        // Guardrail: cannot replace system/message head at node 0 with a user/message.
        Assert.Throws<InvalidOperationException>(() =>
            session.Append(SessionEventTypes.UserMessage,
                new UserMessageEventData(new UserMessage("bad", [new TextBlock("bad")], new("compaction"))),
                new SurfaceIntent(SurfaceOp.Replace(s0.Seq, u1.Seq))));

        // Compact [u1..a2] into one summary replacement node.
        var summary = session.Append(SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("sum", [new TextBlock("Summary of turn 1")], new("compaction"))),
            new SurfaceIntent(SurfaceOp.Replace(u1.Seq, a2.Seq), SourceEventSeqs: [u1.Seq, a2.Seq]));

        Assert.Equal([s0.Seq, summary.Seq, u3.Seq], session.Surface.Nodes);
        Assert.Equal(1, session.Surface.ReplaceGeneration);

        // In-place message projection replaces image block on u3 without altering surface nodes or raw log.
        session.Append("image/offload", new JsonObject { ["targetSeq"] = u3.Seq });
        var derived = session.DeriveMessages();

        Assert.Equal(3, derived.Count);
        Assert.Equal("Summary of turn 1", ((TextBlock)((UserMessage)derived[1]).Content[0]).Text);
        Assert.Equal("[image offloaded]", ((TextBlock)((UserMessage)derived[2]).Content[0]).Text);
    }

    [Fact]
    public async Task Fork_ClosesOpenToolCalls_InsertsEndSeed_AndPreservesLineage()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);

        var parent = store.Create("parent");
        parent.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        parent.Append(SessionEventTypes.StepStart, new StepStartData(1, 1));
        parent.Append(SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(
                new AssistantMessage("a1", [new ToolCallBlock("call-1", "bash", "{\"cmd\":\"ls\"}")]),
                Turn: 1, Step: 1),
            new SurfaceIntent(SurfaceOp.Append));
        parent.Append(SessionEventTypes.ToolCall, new ToolCallEventData("call-1", "bash", "{\"cmd\":\"ls\"}", 1, 1));

        // Fork mid-step before tool/result arrives.
        var child = store.Fork("parent", childSessionId: "child");

        Assert.True(child.Header.IsSeeded);
        Assert.Equal(4, child.InheritedEventCount);
        Assert.Equal(SessionEventTypes.EndSeed, child.EventAt(4)!.Type);
        Assert.Equal(SessionEventTypes.ToolResult, child.EventAt(5)!.Type);
        Assert.Equal(SessionEventTypes.StepEnd, child.EventAt(6)!.Type);
        Assert.Equal(SessionEventTypes.TurnEnd, child.EventAt(7)!.Type);

        var repairResult = LosslessJson.Deserialize<ToolResultEventData>(child.EventAt(5)!.Data);
        Assert.True(repairResult.Message.IsError);
        Assert.Equal(SessionRepair.ToolOutcomeUnknownCode, repairResult.Message.ErrorCode);
    }

    [Fact]
    public async Task SessionStore_VetoOnCreatedRollsBack_AndFlushRunsInParallel()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);

        var disposedIds = new List<string>();
        root.On(SessionKeys.Disposed, s => disposedIds.Add(s.Id));

        // Synchronous veto rolls back store membership and emits session/disposed.
        var vetoHandle = root.On(SessionKeys.Created, s =>
        {
            if (s.Id == "blocked") throw new InvalidOperationException("vetoed");
        });

        Assert.Throws<InvalidOperationException>(() => store.Create("blocked"));
        Assert.Null(store.Get("blocked"));
        Assert.Equal(["blocked"], disposedIds);
        await vetoHandle.DisposeAsync();

        // Parallel flush awaits all matching persistence listeners.
        var flushed = 0;
        root.On(SessionKeys.Flush, async _ => { await Task.Delay(15); Interlocked.Increment(ref flushed); });
        root.On(SessionKeys.Flush, async _ => { await Task.Delay(15); Interlocked.Increment(ref flushed); });

        var ok = store.Create("ok");
        await store.FlushAsync(ok);
        Assert.Equal(2, flushed);
    }

    [Fact]
    public async Task Session_AppendBatch_IsAtomicOnInvalidSurfaceOrNaNPayload()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);

        var session = store.Create("atomic-batch");
        var s0 = session.Append(SessionEventTypes.SystemMessage,
            new SystemMessageEventData(new SystemMessage("m0", [new TextBlock("System")])),
            new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("m1", [new TextBlock("Hello")], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));

        var publishedCount = 0;
        await using var _ = root.On(SessionKeys.Event, _ => Interlocked.Increment(ref publishedCount));

        var baselineSeq = session.Seq;
        var baselineNodes = session.Surface.Nodes.ToArray();

        // Case 1: valid item 0 + invalid ReplaceSurfaceOp in item 1
        Assert.Throws<InvalidOperationException>(() => session.AppendBatch([
            new SessionEventInput(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(new UserMessage("m2", [new TextBlock("Valid item 0")], new("user"))),
                new SurfaceIntent(SurfaceOp.Append)),
            new SessionEventInput(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(new UserMessage("m3", [new TextBlock("Invalid replace")], new("compaction"))),
                new SurfaceIntent(SurfaceOp.Replace(s0.Seq, u1.Seq)))
        ]));

        Assert.Equal(baselineSeq, session.Seq);
        Assert.Equal(baselineNodes, session.Surface.Nodes);
        Assert.Equal(0, publishedCount);

        // Case 2: valid item 0 + double.NaN payload in item 1
        Assert.Throws<InvalidOperationException>(() => session.AppendBatch([
            new SessionEventInput(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(new UserMessage("m2", [new TextBlock("Valid item 0")], new("user"))),
                new SurfaceIntent(SurfaceOp.Append)),
            new SessionEventInput(
                SessionEventTypes.TurnStart,
                new ScorePayload(double.NaN))
        ]));

        Assert.Equal(baselineSeq, session.Seq);
        Assert.Equal(baselineNodes, session.Surface.Nodes);
        Assert.Equal(0, publishedCount);
    }

    [Fact]
    public async Task NamedEntries_DisposingOlderHandleAfterOverwriteWithEqualValue_PreservesNewerEntry()
    {
        var root = new HarnessContext();
        var entries = new NamedEntries<string>();
        var changeCount = 0;

        var h1 = entries.Set(root, "tool", "same-value", () => changeCount++);
        var h2 = entries.Set(root, "tool", "same-value", () => changeCount++);

        await h1.DisposeAsync();

        var snapshot = entries.Snapshot();
        var pair = Assert.Single(snapshot);
        Assert.Equal("tool", pair.Key);
        Assert.Equal("same-value", pair.Value);
        Assert.False(entries.IsEmpty);
        Assert.Equal(2, changeCount);

        await h2.DisposeAsync();
        Assert.True(entries.IsEmpty);
        Assert.Equal(3, changeCount);
    }

    [Fact]
    public async Task Session_ConcurrentAppendDeriveMessagesAndSnapshotEvents_MaintainsContiguousSeq()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);
        var session = store.Create("concurrent-session");

        session.Append(
            SessionEventTypes.SystemMessage,
            new SystemMessageEventData(new SystemMessage("sys", [new TextBlock("System")])),
            new SurfaceIntent(SurfaceOp.Append));

        var publishedSeqs = new System.Collections.Concurrent.ConcurrentQueue<int>();
        await using var eventSub = root.On(SessionKeys.Event, pair =>
        {
            if (!ReferenceEquals(pair.Session, session)) return;
            publishedSeqs.Enqueue(pair.Event.Seq);
            // Listener inspects Session while event is being published.
            _ = pair.Session.SnapshotEvents();
            _ = pair.Session.DeriveMessages();
        });

        const int writerCount = 4;
        const int appendsPerWriter = 40;
        using var startGate = new ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        var writers = Enumerable.Range(0, writerCount).Select(w => Task.Run(() =>
        {
            try
            {
                startGate.Wait();
                for (var i = 0; i < appendsPerWriter; i++)
                {
                    session.Append(
                        SessionEventTypes.UserMessage,
                        new UserMessageEventData(new UserMessage($"u-{w}-{i}", [new TextBlock($"msg {w}-{i}")], new("user"))),
                        new SurfaceIntent(SurfaceOp.Append));
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                startGate.Wait();
                for (var i = 0; i < 80; i++)
                {
                    var snap = session.SnapshotEvents();
                    var msgs = session.DeriveMessages();
                    var seq = session.Seq;
                    Assert.True(seq >= snap.Count);
                    Assert.True(msgs.Count <= seq);
                    if (snap.Count > 0)
                        Assert.NotNull(session.EventAt(snap[^1].Seq));
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        })).ToArray();

        startGate.Set();
        await Task.WhenAll([.. writers, .. readers]);

        Assert.Empty(errors);
        var expectedTotal = 1 + (writerCount * appendsPerWriter);
        Assert.Equal(expectedTotal, session.Seq);

        var allEvents = session.SnapshotEvents();
        Assert.Equal(expectedTotal, allEvents.Count);
        for (var i = 0; i < expectedTotal; i++)
            Assert.Equal(i, allEvents[i].Seq);

        var derived = session.DeriveMessages();
        Assert.Equal(expectedTotal, derived.Count);

        var pubArray = publishedSeqs.ToArray();
        Assert.Equal(expectedTotal - 1, pubArray.Length);
        for (var i = 0; i < pubArray.Length; i++)
            Assert.Equal(i + 1, pubArray[i]);
    }

    [Fact]
    public async Task Session_DeriveEventMessage_AppliesRegisteredProjections_AndSkipsLogOnlyEvents()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);

        store.RegisterMessageProjection(new ImageOffloadProjection());
        var session = store.Create("derive-single");

        var turnStart = session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var userEv = session.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("u1", [new ImageBlock("img-1", "image/png")], new("user"))),
            new SurfaceIntent(SurfaceOp.Append));
        var toolResultEv = session.Append(
            SessionEventTypes.ToolResult,
            new ToolResultEventData(
                new ToolResultMessage("tr-1", new ToolResultSource("call-1", "bash"), [new TextBlock("ok")]),
                Turn: 1,
                Step: 1),
            new SurfaceIntent(SurfaceOp.Append));

        Assert.Null(session.DeriveEventMessage(turnStart));

        var directUser = Assert.IsType<UserMessage>(session.DeriveEventMessage(userEv));
        Assert.IsType<ImageBlock>(directUser.Content[0]);

        var directTool = Assert.IsType<ToolResultMessage>(session.DeriveEventMessage(toolResultEv));
        Assert.Equal("ok", Assert.IsType<TextBlock>(directTool.Content[0]).Text);

        session.Append("image/offload", new JsonObject { ["targetSeq"] = userEv.Seq });

        var projectedUser = Assert.IsType<UserMessage>(session.DeriveEventMessage(userEv));
        Assert.Equal("[image offloaded]", Assert.IsType<TextBlock>(projectedUser.Content[0]).Text);
    }

    [Fact]
    public async Task Session_LatestRequestHeader_ReturnsNullWhenAbsent_AndMostRecentHeaderWhenPresent()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        var store = root.Get(SessionKeys.Sessions);
        var session = store.Create("latest-header");

        Assert.Null(session.LatestRequestHeader());

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        Assert.Null(session.LatestRequestHeader());

        var firstHeader = new RequestHeaderEventData(
            new CallConfig("deepseek", "deepseek-chat", MaxTokens: 1024),
            [new ToolSchema("read_file", "Read file", LosslessJson.Snapshot(new JsonObject { ["type"] = "object" }, "s1"))]);
        session.Append(SessionEventTypes.RequestHeader, firstHeader);

        var latest1 = session.LatestRequestHeader();
        Assert.NotNull(latest1);
        Assert.Equal("deepseek-chat", latest1.Config.Model);
        Assert.Single(latest1.Tools);
        Assert.Equal("read_file", latest1.Tools[0].Name);

        var secondHeader = new RequestHeaderEventData(
            new CallConfig("deepseek", "deepseek-reasoner", MaxTokens: 8192, ReasoningEffort: "high"),
            [
                new ToolSchema("read_file", "Read file", LosslessJson.Snapshot(new JsonObject { ["type"] = "object" }, "s2a")),
                new ToolSchema("bash", "Run bash", LosslessJson.Snapshot(new JsonObject { ["type"] = "object" }, "s2b"), DeferLoading: true)
            ]);
        session.Append(SessionEventTypes.RequestHeader, secondHeader);
        session.Append(SessionEventTypes.StepStart, new StepStartData(1, 1));

        var latest2 = session.LatestRequestHeader();
        Assert.NotNull(latest2);
        Assert.Equal("deepseek-reasoner", latest2.Config.Model);
        Assert.Equal(8192, latest2.Config.MaxTokens);
        Assert.Equal("high", latest2.Config.ReasoningEffort);
        Assert.Equal(2, latest2.Tools.Count);
        Assert.Equal("bash", latest2.Tools[1].Name);
        Assert.True(latest2.Tools[1].DeferLoading);
    }
}
