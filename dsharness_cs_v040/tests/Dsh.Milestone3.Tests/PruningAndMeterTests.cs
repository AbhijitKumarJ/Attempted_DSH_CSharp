using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Compaction.Basic;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Session.Projection;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class PruningAndMeterTests
{
    private static async Task<(HarnessContext Root, SessionStore Store, TokenMeterService Meter, ToolResultPruner Pruner)>
        CreateHarnessAsync(ToolResultPrunerConfig? prunerConfig = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        await root.Plugin(new TokenMeterPlugin()).AwaitAsync();
        await root.Plugin(new ToolResultPrunerPlugin(), prunerConfig ?? new ToolResultPrunerConfig()).AwaitAsync();
        return (
            root,
            root.Get(SessionKeys.Sessions),
            root.Get(CompactionKeys.TokenMeter),
            root.Get(CompactionKeys.ToolResultPruner));
    }

    [Fact]
    public void ToolPairingBalance_NeverSplitsOpenToolCallFromResult()
    {
        var session = Dsh.Core.Session.Session.CreateDetached("sess-balance");
        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock("run")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a1", [new ToolCallBlock("c1", "bash", "{}")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        var t1 = session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr1", new("c1", "bash"), [new TextBlock("ok")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        var a2 = session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(new AssistantMessage("a2", [new TextBlock("done")]), 1, 2), new SurfaceIntent(SurfaceOp.Append));

        Assert.True(ToolPairingBalance.IsBalancedBefore(session, u1.Seq));
        Assert.True(ToolPairingBalance.IsBalancedBefore(session, a1.Seq));
        Assert.False(ToolPairingBalance.IsBalancedBefore(session, t1.Seq)); // Cannot cut between tool-call and tool/result!
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, t1.Seq));
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, a2.Seq));
    }

    [Fact]
    public void ToolPairingBalance_TracksMultiToolCalls_RebuildsOnReplace_AndRejectsUnmatchedOrMissing()
    {
        var session = Dsh.Core.Session.Session.CreateDetached("sess-balance-rebuild");
        var sys = session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock("go")], new("user"))), new SurfaceIntent(SurfaceOp.Append));
        var a1 = session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(
                new AssistantMessage("a1", [new ToolCallBlock("c1", "read", "{}"), new ToolCallBlock("c2", "grep", "{}")]),
                1,
                1),
            new SurfaceIntent(SurfaceOp.Append));
        var t1 = session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr1", new("c1", "read"), [new TextBlock("r1")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));
        var t2 = session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(new ToolResultMessage("tr2", new("c2", "grep"), [new TextBlock("r2")]), 1, 1), new SurfaceIntent(SurfaceOp.Append));

        Assert.False(ToolPairingBalance.IsBalancedAfter(session, a1.Seq));
        Assert.False(ToolPairingBalance.IsBalancedAfter(session, t1.Seq));
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, t2.Seq));

        var genBefore = session.Surface.ReplaceGeneration;
        var summary = session.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("cp1", [new TextBlock("summary")], CompactionCheckpoint.CreateSource("cmp-1"))),
            new SurfaceIntent(SurfaceOp.Replace(u1.Seq, t2.Seq), SourceEventSeqs: [u1.Seq, a1.Seq, t1.Seq, t2.Seq]));
        Assert.True(session.Surface.ReplaceGeneration > genBefore);

        // Cache rebuilds across ReplaceGeneration: shadowed nodes are gone, new checkpoint is balanced.
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, sys.Seq));
        Assert.True(ToolPairingBalance.IsBalancedBefore(session, summary.Seq));
        Assert.True(ToolPairingBalance.IsBalancedAfter(session, summary.Seq));
        Assert.Throws<InvalidOperationException>(() => ToolPairingBalance.IsBalancedBefore(session, u1.Seq));
        Assert.Throws<InvalidOperationException>(() => ToolPairingBalance.IsBalancedAfter(session, t1.Seq));

        // Unmatched tool/result fails closed.
        var orphanSession = Dsh.Core.Session.Session.CreateDetached("sess-orphan");
        var orphan = orphanSession.Append(
            SessionEventTypes.ToolResult,
            new ToolResultEventData(new ToolResultMessage("tr-orphan", new("c-missing", "bash"), [new TextBlock("oops")]), 1, 1),
            new SurfaceIntent(SurfaceOp.Append));
        var ex = Assert.Throws<InvalidOperationException>(() => ToolPairingBalance.IsBalancedAfter(orphanSession, orphan.Seq));
        Assert.Contains("no matching tool-call", ex.Message);
    }

    [Fact]
    public async Task ToolPairingBalance_ConcurrentReadsAndAppends_AreThreadSafe()
    {
        var session = Dsh.Core.Session.Session.CreateDetached("sess-balance-concurrent");
        session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])), new SurfaceIntent(SurfaceOp.Append));
        var u1 = session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock("hi")], new("user"))), new SurfaceIntent(SurfaceOp.Append));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writer = Task.Run(() =>
        {
            for (var i = 1; i <= 25; i++)
            {
                session.Append(
                    SessionEventTypes.AssistantMessage,
                    new AssistantMessageEventData(new AssistantMessage($"a{i}", [new ToolCallBlock($"c{i}", "bash", "{}")]), i, 1),
                    new SurfaceIntent(SurfaceOp.Append));
                session.Append(
                    SessionEventTypes.ToolResult,
                    new ToolResultEventData(new ToolResultMessage($"t{i}", new($"c{i}", "bash"), [new TextBlock("ok")]), i, 1),
                    new SurfaceIntent(SurfaceOp.Append));
            }
        }, cts.Token);

        var readers = Enumerable.Range(0, 4).Select(readerIdx => Task.Run(() =>
        {
            while (!writer.IsCompleted && !cts.IsCancellationRequested)
            {
                Assert.True(ToolPairingBalance.IsBalancedBefore(session, u1.Seq));
                var nodes = session.Surface.Nodes;
                var last = nodes[^1];
                _ = ToolPairingBalance.IsBalancedAfter(session, last);
            }
        }, cts.Token)).ToArray();

        await writer;
        await Task.WhenAll(readers);
    }

    [Fact]
    public async Task TokenMeterService_PricesMessagesAndTools_AndAnchorsProviderUsageWhenGreaterOrEqual()
    {
        var (root, store, meter, _) = await CreateHarnessAsync();
        try
        {
            var session = store.Create("sess-meter");
            using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"cmd":{"type":"string"}}}""");
            var toolSchema = new ToolSchema("bash", "Execute command", schemaDoc.RootElement.Clone());

            session.Append(SessionEventTypes.RequestHeader, new RequestHeaderEventData(new CallConfig("deepseek", "deepseek-chat"), [toolSchema]));
            var sysMsg = new SystemMessage("s0", [new TextBlock(new string('a', 40))]);
            session.Append(SessionEventTypes.SystemMessage, new SystemMessageEventData(sysMsg), new SurfaceIntent(SurfaceOp.Append));

            var userMsg = new UserMessage("u1", [new TextBlock(new string('b', 20)), new ImageBlock("img1", "image/png", Offloaded: false)], new("user"));
            session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(userMsg), new SurfaceIntent(SurfaceOp.Append));

            // Anchor usage is high (>= prefixEstimate): TotalTokens should anchor at anchorUsage + tailDelta.
            var assistantHighAnchor = new AssistantMessage(
                "a1",
                [new ReasoningBlock(new string('r', 12)), new TextBlock(new string('c', 16))],
                Usage: new TokenUsage(InputTokens: 2000, OutputTokens: 100, CacheReadTokens: 500, CacheWriteTokens: 50));
            session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(assistantHighAnchor, 1, 1), new SurfaceIntent(SurfaceOp.Append));

            var tailUser = new UserMessage("u2", [new TextBlock(new string('d', 40)), new FileBlock("f1", "notes.txt", "text/plain")], new("user"));
            session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(tailUser), new SurfaceIntent(SurfaceOp.Append));

            var m1 = meter.Measure(session);
            var expectedAnchor = 2000 + 500 + 50 + 100; // 2650
            var tailTokens = meter.EstimateMessage(tailUser);
            Assert.Equal(expectedAnchor, m1.AnchoredProviderInputTokens);
            Assert.True(m1.ToolSchemaTokens > 0);
            Assert.Equal(expectedAnchor + tailTokens, m1.TotalTokens);
            Assert.Equal(4, m1.Nodes.Count);

            // Override tools to verify overrideTools parameter takes precedence.
            var mOverride = meter.Measure(session, overrideTools: []);
            Assert.Equal(0, mOverride.ToolSchemaTokens);

            // Now append an assistant message whose Usage is below prefixEstimate -> fallback to surfaceTotal + toolTokens.
            var lowUsageAssistant = new AssistantMessage(
                "a2",
                [new TextBlock("tiny")],
                Usage: new TokenUsage(InputTokens: 10, OutputTokens: 5));
            session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(lowUsageAssistant, 2, 1), new SurfaceIntent(SurfaceOp.Append));

            var m2 = meter.Measure(session);
            Assert.Equal(15, m2.AnchoredProviderInputTokens);
            Assert.Equal(m2.SurfaceTokens + m2.ToolSchemaTokens, m2.TotalTokens);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContextPressureProjection_EnforcesStrictShadowPriceAdjacency()
    {
        var (root, store, meter, _) = await CreateHarnessAsync();
        try
        {
            var session = store.Create("sess-shadow-strict");
            var u1 = session.Append(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('x', 400))], new("user"))),
                new SurfaceIntent(SurfaceOp.Append));
            var a1 = session.Append(
                SessionEventTypes.AssistantMessage,
                new AssistantMessageEventData(new AssistantMessage("a1", [new TextBlock(new string('y', 200))], Usage: new TokenUsage(120, 50, CacheReadTokens: 30)), 1, 1),
                new SurfaceIntent(SurfaceOp.Append));

            var pressure = meter.ReadContextPressure(session);
            Assert.Equal(150, pressure.LastProviderPromptTokens);
            Assert.Null(pressure.PendingClaim);
            var initialSurface = pressure.ProjectedSurfaceTokens;

            // Valid atomic compaction/summary + replacement user/message
            var shadowed = TokenMeterService.EstimateHeuristicMessage(session.DeriveEventMessage(u1)!)
                         + TokenMeterService.EstimateHeuristicMessage(session.DeriveEventMessage(a1)!);
            var cpMsg = new UserMessage("cp-1", [new TextBlock("condensed")], CompactionCheckpoint.CreateSource("cmp-1"));
            session.AppendBatch([
                new SessionEventInput(
                    CompactionEventTypes.Summary,
                    new CompactionSummaryData("cmp-1", cpMsg.Content, new ShadowedRange(u1.Seq, a1.Seq), [u1.Seq, a1.Seq], shadowed, "deepseek", "deepseek-chat")),
                new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new UserMessageEventData(cpMsg),
                    new SurfaceIntent(SurfaceOp.Replace(u1.Seq, a1.Seq), SourceEventSeqs: [u1.Seq, a1.Seq]))
            ]);

            var afterCompaction = meter.ReadContextPressure(session);
            Assert.Null(afterCompaction.PendingClaim);
            Assert.Equal(TokenMeterService.EstimateHeuristicMessage(cpMsg), afterCompaction.ProjectedSurfaceTokens);
            Assert.True(afterCompaction.ProjectedSurfaceTokens < initialSurface);

            // Standalone projection protocol check: non-adjacent event after compaction/summary must throw.
            var proj = new ContextPressureProjection();
            var s0 = proj.Init(session.Header, 0);
            var summaryEv = new SessionEvent(
                0,
                1,
                CompactionEventTypes.Summary,
                LosslessJson.Snapshot(new CompactionSummaryData("cmp-bad", [new TextBlock("s")], new ShadowedRange(0, 1), [0, 1], 50, "deepseek", "deepseek-chat"), "test:summary"));
            var armed = proj.Apply(s0, summaryEv);
            Assert.NotNull(armed.PendingClaim);

            // Non-replace event immediately following summary -> violation
            var strayEv = new SessionEvent(1, 2, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(2), "test:turn-start"));
            var exStray = Assert.Throws<InvalidOperationException>(() => proj.Apply(armed, strayEv));
            Assert.Contains("Shadow-price protocol violation", exStray.Message);

            // Second compaction/summary back-to-back -> violation
            var backToBackSummary = new SessionEvent(1, 2, CompactionEventTypes.Summary, summaryEv.Data);
            var exDouble = Assert.Throws<InvalidOperationException>(() => proj.Apply(armed, backToBackSummary));
            Assert.Contains("Shadow-price protocol violation", exDouble.Message);

            // Mismatched ReplaceSurfaceOp range -> violation
            var wrongRangeReplace = new SessionEvent(
                1,
                2,
                SessionEventTypes.UserMessage,
                LosslessJson.Snapshot(new UserMessageEventData(cpMsg), "test:replace"),
                SurfaceOp: SurfaceOp.Replace(0, 2));
            var exMismatch = Assert.Throws<InvalidOperationException>(() => proj.Apply(armed, wrongRangeReplace));
            Assert.Contains("Shadow-price protocol violation", exMismatch.Message);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task ToolResultPruner_PreservesSurrogatePairs_AndUpdatesShadowPriceProjection()
    {
        var (root, store, meter, pruner) = await CreateHarnessAsync(
            new ToolResultPrunerConfig(ThresholdChars: 120, HeadChars: 40, TailChars: 20));
        try
        {
            var session = store.Create("sess-prune");

            // Build a string packed with surrogate-pair emoji (U+1F680 🚀 = 2 UTF-16 code units, 1 Rune).
            var hugeEmojiOutput = string.Concat(Enumerable.Repeat("🚀", 200));
            session.Append(
                SessionEventTypes.ToolResult,
                new ToolResultEventData(new ToolResultMessage("tr-huge", new("c1", "bash"), [new TextBlock(hugeEmojiOutput)]), 1, 1),
                new SurfaceIntent(SurfaceOp.Append));

            var beforeTokens = meter.ReadContextPressure(session).ProjectedSurfaceTokens;
            var result = pruner.PruneSession(session);
            var afterTokens = meter.ReadContextPressure(session).ProjectedSurfaceTokens;

            Assert.Single(result.Replacements);
            Assert.True(afterTokens < beforeTokens);

            var derived = (ToolResultMessage)session.DeriveMessages().Single();
            var text = ((TextBlock)derived.Content.Single()).Text;
            // Verify valid UTF-16 with zero orphaned surrogates.
            Assert.Contains("[... tool result middle pruned ...]", text);
            AssertValidUtf16(text);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task ToolResultPruner_PreservesNonTextBlockOrder_AndSkipsWithinBudget()
    {
        var (root, store, meter, pruner) = await CreateHarnessAsync(
            new ToolResultPrunerConfig(ThresholdChars: 80, HeadChars: 20, TailChars: 10));
        try
        {
            var session = store.Create("sess-prune-rich");

            var smallTool = new ToolResultMessage("tr-small", new("c0", "read"), [new TextBlock("ok")]);
            session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(smallTool, 1, 1), new SurfaceIntent(SurfaceOp.Append));

            var imgBefore = new ImageBlock("img-before", "image/png");
            var imgAfter = new ImageBlock("img-after", "image/jpeg");
            var fileAfter = new FileBlock("file-after", "out.log", "text/plain");
            var huge = string.Concat(Enumerable.Repeat("🚀", 120));

            var richTool = new ToolResultMessage(
                "tr-rich",
                new("c1", "inspect"),
                [imgBefore, new TextBlock(huge), imgAfter, fileAfter]);
            session.Append(SessionEventTypes.ToolResult, new ToolResultEventData(richTool, 1, 2), new SurfaceIntent(SurfaceOp.Append));

            var beforeTokens = meter.ReadContextPressure(session).ProjectedSurfaceTokens;
            var result = pruner.PruneSession(session);
            var afterTokens = meter.ReadContextPressure(session).ProjectedSurfaceTokens;

            Assert.Single(result.Replacements);
            Assert.True(afterTokens < beforeTokens);

            var messages = session.DeriveMessages();
            Assert.Equal(2, messages.Count);
            var untouched = Assert.IsType<ToolResultMessage>(messages[0]);
            Assert.Equal("tr-small", untouched.Id);

            var pruned = Assert.IsType<ToolResultMessage>(messages[1]);
            Assert.Equal(4, pruned.Content.Count);
            Assert.Equal(imgBefore, pruned.Content[0]);
            var textBlock = Assert.IsType<TextBlock>(pruned.Content[1]);
            Assert.Contains("[... tool result middle pruned ...]", textBlock.Text);
            AssertValidUtf16(textBlock.Text);
            Assert.Equal(imgAfter, pruned.Content[2]);
            Assert.Equal(fileAfter, pruned.Content[3]);

            // Emitted events are [compaction/prune, tool/result(Replace)] in order.
            var outcome = result.Replacements[0];
            Assert.Equal(outcome.PruneEventSeq + 1, outcome.ReplacementSeq);
            Assert.Equal(CompactionEventTypes.Prune, session.EventAt(outcome.PruneEventSeq)!.Type);
            Assert.IsType<ReplaceSurfaceOp>(session.EventAt(outcome.ReplacementSeq)!.SurfaceOp);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task TokenMeterService_InvalidatesStaleProviderAnchor_AfterPrefixReplacement()
    {
        var (root, store, meter, pruner) = await CreateHarnessAsync(
            new ToolResultPrunerConfig(ThresholdChars: 120, HeadChars: 40, TailChars: 20));
        try
        {
            var session = store.Create("sess-anchor-invalidate");
            session.Append(
                SessionEventTypes.SystemMessage,
                new SystemMessageEventData(new SystemMessage("s0", [new TextBlock("sys")])),
                new SurfaceIntent(SurfaceOp.Append));
            session.Append(
                SessionEventTypes.AssistantMessage,
                new AssistantMessageEventData(new AssistantMessage("a0", [new ToolCallBlock("c0", "bash", "{}")]), 1, 1),
                new SurfaceIntent(SurfaceOp.Append));
            session.Append(
                SessionEventTypes.ToolResult,
                new ToolResultEventData(new ToolResultMessage("tr0", new("c0", "bash"), [new TextBlock(new string('X', 4000))]), 1, 1),
                new SurfaceIntent(SurfaceOp.Append));
            session.Append(
                SessionEventTypes.AssistantMessage,
                new AssistantMessageEventData(
                    new AssistantMessage("a1", [new TextBlock("Done.")], Usage: new TokenUsage(InputTokens: 2000, OutputTokens: 50)),
                    1,
                    2),
                new SurfaceIntent(SurfaceOp.Append));

            var before = meter.Measure(session);
            Assert.Equal(2050, before.TotalTokens);
            Assert.Equal(2050, before.AnchoredProviderInputTokens);

            var pruned = pruner.PruneSession(session);
            Assert.Single(pruned.Replacements);

            var after = meter.Measure(session);
            Assert.Null(after.AnchoredProviderInputTokens);
            Assert.Equal(after.SurfaceTokens + after.ToolSchemaTokens, after.TotalTokens);
            Assert.True(after.TotalTokens < before.TotalTokens);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    private static void AssertValidUtf16(string text)
    {
        Assert.DoesNotContain('\uFFFD', text);
        for (var i = 0; i < text.Length;)
        {
            Assert.True(Rune.TryGetRuneAt(text, i, out var r), $"Orphaned UTF-16 surrogate at index {i}.");
            i += r.Utf16SequenceLength;
        }
    }
}
