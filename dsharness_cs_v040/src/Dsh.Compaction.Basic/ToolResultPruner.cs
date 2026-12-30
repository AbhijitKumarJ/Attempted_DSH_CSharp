using System.Text;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public sealed record ToolResultPrunerConfig(
    int ThresholdChars = 8192,
    int HeadChars = 4096,
    int TailChars = 1024,
    string Marker = "\n\n[... tool result middle pruned ...]\n\n",
    bool OverflowOnlyPruning = false);

public sealed record PrunedNodeOutcome(int ShadowedSeq, int PruneEventSeq, int ReplacementSeq, int SavedCodePoints);
public sealed record PruneResult(IReadOnlyList<PrunedNodeOutcome> Replacements, int TotalSavedCodePoints);

public sealed class ToolResultPrunerPlugin : IPlugin
{
    public string Name => "@dsh/compaction-tool-result-pruner";
    public IReadOnlyList<string> Inject => ["tokenMeter"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = config as ToolResultPrunerConfig ?? new ToolResultPrunerConfig();
        ctx.Provide(CompactionKeys.ToolResultPruner, new ToolResultPruner(ctx, cfg));
        return ValueTask.CompletedTask;
    }
}

public sealed class ToolResultPruner(HarnessContext defContext, ToolResultPrunerConfig config)
    : HarnessService(defContext)
{
    public int MeasureContent(IReadOnlyList<ContentBlock> blocks)
    {
        var total = 0;
        foreach (var b in blocks)
        {
            if (b is TextBlock t)
                total += CountRunes(t.Text);
        }
        return total;
    }

    /// <summary>
    /// Slices over-budget text by Unicode scalar value (Rune), never splitting a UTF-16 surrogate pair,
    /// while preserving non-text block order. Returns null if content is already within budget.
    /// </summary>
    public IReadOnlyList<ContentBlock>? PruneContent(IReadOnlyList<ContentBlock> blocks, bool isOverflowRecovery = false)
    {
        if (config.OverflowOnlyPruning && !isOverflowRecovery)
            return null;

        var totalRunes = MeasureContent(blocks);
        if (totalRunes <= config.ThresholdChars) return null;

        var markerRunes = CountRunes(config.Marker);
        var maxRetained = Math.Max(0, config.ThresholdChars - markerRunes);
        var headBudget = Math.Min(config.HeadChars, maxRetained);
        var tailBudget = Math.Min(config.TailChars, Math.Max(0, maxRetained - headBudget));

        // Flatten text blocks into Runes while remembering non-text block positions.
        var allRunes = new List<Rune>(totalRunes);
        var richPositions = new List<(int RuneOffset, ContentBlock Block)>();

        foreach (var b in blocks)
        {
            if (b is TextBlock t)
            {
                foreach (var rune in t.Text.EnumerateRunes())
                    allRunes.Add(rune);
            }
            else
            {
                richPositions.Add((allRunes.Count, b));
            }
        }

        var headText = RunesToString(allRunes, 0, headBudget);
        var tailStart = Math.Max(headBudget, allRunes.Count - tailBudget);
        var tailText = RunesToString(allRunes, tailStart, allRunes.Count - tailStart);

        var result = new List<ContentBlock>();

        // Emit non-text blocks that preceded the head cut.
        foreach (var (offset, block) in richPositions)
        {
            if (offset == 0) result.Add(block);
        }

        result.Add(new TextBlock(headText + config.Marker + tailText));

        // Emit remaining rich blocks in their original relative order.
        foreach (var (offset, block) in richPositions)
        {
            if (offset > 0) result.Add(block);
        }

        return result;
    }

    public PruneResult PruneSession(Dsh.Core.Session.Session session)
    {
        _ = DefContext.Get(CompactionKeys.TokenMeter);
        var snapshotNodes = session.Surface.Nodes.ToArray();
        var outcomes = new List<PrunedNodeOutcome>();
        var totalSaved = 0;

        foreach (var seq in snapshotNodes)
        {
            var ev = session.EventAt(seq);
            if (ev is null || ev.Type != SessionEventTypes.ToolResult) continue;

            var payload = LosslessJson.Deserialize<ToolResultEventData>(ev.Data);
            var originalCodePoints = MeasureContent(payload.Message.Content);
            var prunedBlocks = PruneContent(payload.Message.Content);
            if (prunedBlocks is null) continue;

            var prunedCodePoints = MeasureContent(prunedBlocks);
            var saved = Math.Max(0, originalCodePoints - prunedCodePoints);

            var originalDerived = session.DeriveEventMessage(ev) ?? payload.Message;
            var shadowedHeuristicTokens = TokenMeterService.EstimateHeuristicMessage(originalDerived);

            var replacementMsg = payload.Message with
            {
                Id = $"tool-pruned-{Guid.NewGuid():N}",
                Content = prunedBlocks
            };

            // Atomic shadow-priced pair: compaction/prune immediately followed by replacement tool/result.
            var committed = session.AppendBatch([
                new SessionEventInput(
                    CompactionEventTypes.Prune,
                    new CompactionPruneData(
                        new ShadowedRange(seq, seq),
                        [seq],
                        shadowedHeuristicTokens)),
                new SessionEventInput(
                    SessionEventTypes.ToolResult,
                    new ToolResultEventData(replacementMsg, payload.Turn, payload.Step),
                    new SurfaceIntent(SurfaceOp.Replace(seq, seq), SourceEventSeqs: [seq]))
            ]);

            outcomes.Add(new PrunedNodeOutcome(seq, committed[0].Seq, committed[1].Seq, saved));
            totalSaved += saved;
        }

        return new PruneResult(outcomes, totalSaved);
    }

    private static int CountRunes(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    private static string RunesToString(List<Rune> runes, int start, int count)
    {
        if (count <= 0) return string.Empty;
        var sb = new StringBuilder(count);
        for (var i = start; i < start + count; i++)
            sb.Append(runes[i].ToString());
        return sb.ToString();
    }
}
