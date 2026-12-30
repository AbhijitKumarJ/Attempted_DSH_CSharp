using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Session.Projection;

namespace Dsh.Compaction.Basic;

public sealed record PricedSurfaceNode(
    int Seq,
    int Tokens,
    int HeuristicTokens);

public sealed record TokenMeasurement(
    int LogRevision,
    int SurfaceTokens,
    int ToolSchemaTokens,
    int TotalTokens,
    IReadOnlyList<PricedSurfaceNode> Nodes,
    int? AnchoredProviderInputTokens);

public sealed record ShadowPriceClaim(int StartSeq, int EndSeq, int ShadowedTokens);

public sealed record ContextPressureState(
    int ProjectedSurfaceTokens,
    int? LastProviderPromptTokens,
    ShadowPriceClaim? PendingClaim);

public sealed record ContextPressureView(
    int ProjectedSurfaceTokens,
    int? LastProviderPromptTokens);

public sealed class ContextPressureProjection : IProjectionDefinition<ContextPressureState>
{
    private sealed class WireImpl : IProjectionWire<ContextPressureState>
    {
        public bool IncludeInSummary => false;
        public object View(ContextPressureState s) =>
            new ContextPressureView(s.ProjectedSurfaceTokens, s.LastProviderPromptTokens);
    }

    public string Key => "contextPressure";
    public int StateVersion => 1;
    public IProjectionWire<ContextPressureState> Wire { get; } = new WireImpl();

    public ContextPressureState Init(SessionHeader header, int inheritedEventCount) =>
        new(ProjectedSurfaceTokens: 0, LastProviderPromptTokens: null, PendingClaim: null);

    public ContextPressureState Apply(ContextPressureState state, SessionEvent ev)
    {
        // Strict one-event ShadowPriceClaim adjacency: if a claim is armed, the VERY NEXT event must be its matching ReplaceSurfaceOp.
        if (state.PendingClaim is { } claim)
        {
            if (ev.SurfaceOp is not ReplaceSurfaceOp rep || rep.StartSeq != claim.StartSeq || rep.EndSeq != claim.EndSeq)
            {
                throw new InvalidOperationException(
                    $"Shadow-price protocol violation at seq {ev.Seq}: expected surface replace [{claim.StartSeq}..{claim.EndSeq}], got '{ev.Type}'.");
            }

            var replacementMsg = SurfaceManager.DeriveEventMessage(ev);
            var replacementTokens = replacementMsg is null ? 0 : TokenMeterService.EstimateHeuristicMessage(replacementMsg);
            var delta = replacementTokens - claim.ShadowedTokens;

            return state with
            {
                ProjectedSurfaceTokens = Math.Max(0, state.ProjectedSurfaceTokens + delta),
                PendingClaim = null
            };
        }

        // Arm a one-event ShadowPriceClaim when compaction/summary or compaction/prune lands.
        if (ev.Type == CompactionEventTypes.Summary)
        {
            var data = LosslessJson.Deserialize<CompactionSummaryData>(ev.Data);
            return state with
            {
                PendingClaim = new ShadowPriceClaim(data.ShadowedRange.Start, data.ShadowedRange.End, data.ShadowedTokenCount)
            };
        }

        if (ev.Type == CompactionEventTypes.Prune)
        {
            var data = LosslessJson.Deserialize<CompactionPruneData>(ev.Data);
            return state with
            {
                PendingClaim = new ShadowPriceClaim(data.ShadowedRange.Start, data.ShadowedRange.End, data.ShadowedTokenCount)
            };
        }

        // Ordinary surface append.
        if (ev.SurfaceOp is AppendSurfaceOp)
        {
            var msg = SurfaceManager.DeriveEventMessage(ev);
            var added = msg is null ? 0 : TokenMeterService.EstimateHeuristicMessage(msg);
            var providerPrompt = state.LastProviderPromptTokens;

            if (ev.Type == SessionEventTypes.AssistantMessage)
            {
                var am = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data).Message;
                if (am.Usage is not null)
                    providerPrompt = am.Usage.InputTokens + am.Usage.CacheReadTokens + am.Usage.CacheWriteTokens;
            }

            return state with
            {
                ProjectedSurfaceTokens = state.ProjectedSurfaceTokens + added,
                LastProviderPromptTokens = providerPrompt
            };
        }

        return state;
    }
}

public sealed class TokenMeterPlugin : IPlugin
{
    public string Name => "@dsh/token-meter";
    public IReadOnlyList<string> Inject => ["sessionProjections"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var meter = new TokenMeterService(ctx);
        ctx.Provide(CompactionKeys.TokenMeter, meter);
        meter.RegisterProjections();
        return ValueTask.CompletedTask;
    }
}

public sealed class TokenMeterService(HarnessContext defContext) : HarnessService(defContext)
{
    private const int CharsPerToken = 4;
    private const int MessageOverheadTokens = 4;
    private const int ImageFallbackTokens = 1024;

    private IProjectionHandle<ContextPressureState>? _pressureHandle;

    internal void RegisterProjections()
    {
        var projections = DefContext.Get(ProjectionKeys.Projections);
        _pressureHandle = projections.Register(new ContextPressureProjection());
    }

    public ContextPressureState ReadContextPressure(Dsh.Core.Session.Session session) =>
        _pressureHandle is not null
            ? _pressureHandle.StateOf(session)
            : new ContextPressureState(Measure(session).SurfaceTokens, null, null);

    public TokenMeasurement Measure(Dsh.Core.Session.Session session, IReadOnlyList<ToolSchema>? overrideTools = null)
    {
        var nodes = session.Surface.Nodes;
        var priced = new List<PricedSurfaceNode>(nodes.Count);
        var surfaceTotal = 0;
        int? anchorUsage = null;
        var anchorIndex = -1;
        SessionEvent? anchorEvent = null;

        for (var i = 0; i < nodes.Count; i++)
        {
            var seq = nodes[i];
            var ev = session.EventAt(seq)!;
            var msg = session.DeriveEventMessage(ev);
            var heuristic = msg is null ? 0 : EstimateHeuristicMessage(msg);
            var routeTokens = msg is null ? 0 : EstimateRouteMessage(msg);

            priced.Add(new PricedSurfaceNode(seq, routeTokens, heuristic));
            surfaceTotal += routeTokens;

            if (ev.Type == SessionEventTypes.AssistantMessage)
            {
                var am = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data).Message;
                if (am.Usage is not null)
                {
                    anchorUsage = am.Usage.InputTokens + am.Usage.CacheReadTokens + am.Usage.CacheWriteTokens + am.Usage.OutputTokens;
                    anchorIndex = i;
                    anchorEvent = ev;
                }
            }
        }

        var tools = overrideTools ?? session.LatestRequestHeader()?.Tools ?? [];
        var toolTokens = EstimateTools(tools);
        var estimatedTotal = surfaceTotal + toolTokens;

        // Provider anchoring: reuse provider prompt+output baseline unless a post-anchor prune/replacement mutated nodes[0..anchorIndex].
        if (anchorUsage is not null && anchorIndex >= 0 && anchorEvent is not null)
        {
            var prefixInvalidated = false;
            for (var i = 0; i <= anchorIndex; i++)
            {
                if (nodes[i] > anchorEvent.Seq)
                {
                    prefixInvalidated = true;
                    break;
                }
            }

            if (prefixInvalidated)
            {
                anchorUsage = null;
            }
            else
            {
                var prefixEstimate = toolTokens;
                for (var i = 0; i <= anchorIndex; i++)
                    prefixEstimate += priced[i].Tokens;

                if (anchorUsage.Value >= prefixEstimate)
                {
                    var tailDelta = 0;
                    for (var i = anchorIndex + 1; i < priced.Count; i++)
                        tailDelta += priced[i].Tokens;
                    estimatedTotal = anchorUsage.Value + tailDelta;
                }
            }
        }

        return new TokenMeasurement(
            LogRevision: session.Seq,
            SurfaceTokens: surfaceTotal,
            ToolSchemaTokens: toolTokens,
            TotalTokens: estimatedTotal,
            Nodes: priced,
            AnchoredProviderInputTokens: anchorUsage);
    }

    public int EstimateMessage(Message message) => EstimateRouteMessage(message);

    public static int EstimateHeuristicMessage(Message message)
    {
        var blocks = message switch
        {
            SystemMessage s => s.Content,
            DeveloperMessage d => d.Content,
            UserMessage u => u.Content,
            AssistantMessage a => a.Content,
            ToolResultMessage t => t.Content,
            _ => []
        };

        var tokens = MessageOverheadTokens;
        foreach (var block in blocks)
        {
            tokens += block switch
            {
                TextBlock t => CeilTokens(t.Text.Length),
                ReasoningBlock r => CeilTokens(r.Text.Length),
                ToolCallBlock tc => CeilTokens(tc.Name.Length + tc.ArgumentsJson.Length) + 6,
                ImageBlock img => img.Offloaded ? 16 : ImageFallbackTokens,
                FileBlock f => CeilTokens(f.FileName.Length + f.MediaType.Length) + 12,
                _ => 4
            };
        }
        return tokens;
    }

    private static int EstimateRouteMessage(Message message) => EstimateHeuristicMessage(message);

    private static int EstimateTools(IReadOnlyList<ToolSchema> tools)
    {
        var total = 0;
        foreach (var t in tools)
        {
            var schemaLen = t.Parameters.ValueKind == JsonValueKind.Undefined ? 2 : t.Parameters.GetRawText().Length;
            total += CeilTokens(t.Name.Length + t.Description.Length + schemaLen) + 8;
        }
        return total;
    }

    private static int CeilTokens(int charCount) => (charCount + CharsPerToken - 1) / CharsPerToken;
}
