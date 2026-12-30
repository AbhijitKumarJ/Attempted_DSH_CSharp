using System.Runtime.CompilerServices;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public sealed record ModelCompactPolicy(
    string Provider,
    string Model,
    double? ThresholdRatio = null,
    int? HeadroomTokens = null,
    double? RetainRatio = null,
    int? RetainTokens = null,
    int? MaxTokens = null);

public sealed record BasicCompactionConfig(
    double ThresholdRatio = 0.8,
    int HeadroomTokens = 65_536,
    double RetainRatio = 0.16,
    int? RetainTokens = null,
    string? SummarizationProvider = null,
    string? SummarizationModel = null,
    int? MaxTokens = 4096,
    int CompactionRetries = 1,
    int MaxOverflowRetries = 1,
    bool Auto = true,
    IReadOnlyList<ModelCompactPolicy>? ModelPolicies = null);

public sealed record ResolvedCompactSpec(
    int ContextWindow,
    int EffectiveMaxOutput,
    int ThresholdTokens,
    int RetainTokens,
    int? SummaryMaxTokens);

public sealed class BasicCompactionPlugin : IPlugin
{
    public string Name => "@dsh/compaction-basic";
    public IReadOnlyList<string> Inject => ["llm", "tokenMeter", "sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = config as BasicCompactionConfig ?? new BasicCompactionConfig();
        var engine = new BasicCompactionEngine(ctx, cfg);
        ctx.Provide(CompactionKeys.Compaction, engine);
        if (cfg.Auto) engine.RegisterAutomaticHooks(ctx);
        return ValueTask.CompletedTask;
    }
}

public class BasicCompactionEngine(HarnessContext defContext, BasicCompactionConfig config)
    : HarnessService(defContext), ICompactionEngine
{
    private enum StabilityMode { WholeSurface, SelectedSpan }

    private sealed record EntryState(int? OpenTurn, SessionEvent? UnmatchedStart, int? LatestEndSeedSeq);

    private sealed class OverflowRetryState
    {
        public int Turn { get; set; } = -1;
        public int Step { get; set; } = -1;
        public int Count { get; set; }
    }

    private readonly ConditionalWeakTable<IAgent, OverflowRetryState> _overflowRetries = new();

    public BasicCompactionConfig Config => config;

    internal void RegisterAutomaticHooks(HarnessContext ctx)
    {
        // 1. Pre-step pressure compaction.
        ctx.On<PreStepPayload, PreStepDecision>(AgentKeys.PreStep, async (payload, next) =>
        {
            try
            {
                await CompactIfNeededAsync(payload.Agent, CompactionTrigger.Pressure, payload.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Pre-step pressure failure logs/preserves latest durable surface and lets the step continue.
            }

            return await next().ConfigureAwait(false);
        }, new EventOptions(Global: true));

        // 2. Context-overflow recovery on agent/request-error.
        ctx.On<RequestErrorPayload, RequestErrorAction?>(AgentKeys.RequestError, async (payload, next) =>
        {
            if (payload.Failure.Code != LlmFailureCodes.ContextWindowExceeded)
                return await next().ConfigureAwait(false);

            var state = _overflowRetries.GetOrCreateValue(payload.Agent);
            bool allowed;
            lock (state)
            {
                if (payload.Turn != state.Turn || payload.Step != state.Step)
                {
                    state.Turn = payload.Turn;
                    state.Step = payload.Step;
                    state.Count = 0;
                }

                allowed = state.Count < config.MaxOverflowRetries;
                if (allowed)
                    state.Count++;
            }

            if (!allowed)
                return await next().ConfigureAwait(false);

            var genBefore = payload.Agent.Session.Surface.ReplaceGeneration;

            try
            {
                await CompactIfNeededAsync(payload.Agent, CompactionTrigger.ContextOverflow, payload.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Even if summarization threw after pruning succeeded, retry if surface generation advanced.
            }

            if (payload.Agent.Session.Surface.ReplaceGeneration > genBefore)
                return RequestErrorAction.Retry;

            return await next().ConfigureAwait(false);
        }, new EventOptions(Global: true));
    }

    public async Task<CompactionResult?> CompactIfNeededAsync(
        IAgent agent,
        CompactionTrigger trigger,
        CancellationToken ct = default)
    {
        var session = agent.Session;
        var meter = DefContext.Get(CompactionKeys.TokenMeter);
        var spec = await ResolveSpecAsync(agent, ct).ConfigureAwait(false);
        if (spec is null) return null;

        var initial = meter.Measure(session);
        var qualifies = trigger == CompactionTrigger.ContextOverflow || initial.TotalTokens >= spec.ThresholdTokens;
        if (!qualifies) return null;

        // Optional model-free companion: prune oversized tool results first.
        var pruner = DefContext.TryGet(CompactionKeys.ToolResultPruner);
        if (pruner is not null)
        {
            var pruned = pruner.PruneSession(session);
            if (pruned.Replacements.Count > 0 && trigger == CompactionTrigger.Pressure)
            {
                var afterPrune = meter.Measure(session);
                if (afterPrune.TotalTokens < spec.ThresholdTokens)
                    return null; // Pruning alone brought pressure under threshold; skip model call!
            }
        }

        // Select compactable prefix preserving node 0 system prompt, retainTokens tail, and tool-pairing balance.
        var measurement = meter.Measure(session);
        var span = SelectCompactableRange(session, measurement, spec.RetainTokens);
        if (span is null) return null;

        return await RunRegionTransactionAsync(
            session,
            span.Value.StartSeq,
            span.Value.EndSeq,
            agent,
            requireOpenTurn: true,
            stability: StabilityMode.WholeSurface,
            sourceCommandId: null,
            ct).ConfigureAwait(false);
    }

    public Task<CompactionResult?> CompactNowAsync(IAgent agent, string? sourceCommandId = null, CancellationToken ct = default) =>
        agent.RunMaintenanceAsync(async maintenanceCt =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, maintenanceCt);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();

            var session = agent.Session;
            var meter = DefContext.Get(CompactionKeys.TokenMeter);
            var spec = await ResolveSpecAsync(agent, token).ConfigureAwait(false);
            var retainTokens = spec?.RetainTokens ?? (config.RetainTokens ?? 0);

            var measurement = meter.Measure(session);
            var span = SelectCompactableRange(session, measurement, retainTokens);
            if (span is null) return null;

            try
            {
                return await RunRegionTransactionAsync(
                    session,
                    span.Value.StartSeq,
                    span.Value.EndSeq,
                    agent,
                    requireOpenTurn: false, // Manual /compact records turn: null between turns.
                    stability: StabilityMode.SelectedSpan,
                    sourceCommandId: sourceCommandId,
                    token).ConfigureAwait(false);
            }
            finally
            {
                // Flush every closed attempt before later queued prompts derive from the new surface.
                var store = DefContext.Get(SessionKeys.Sessions);
                if (store.Get(session.Id) is not null)
                    await store.FlushAsync(session).ConfigureAwait(false);
            }
        });

    public Task<CompactionResult> CompactRegionAsync(int startSeq, int endSeq, IAgent agent, CancellationToken ct = default) =>
        RunRegionTransactionAsync(
            agent.Session,
            startSeq,
            endSeq,
            agent,
            requireOpenTurn: true,
            stability: StabilityMode.WholeSurface,
            sourceCommandId: null,
            ct);

    /// <summary>Sole subclass hook for template or remote summarizers.</summary>
    protected virtual Task<SummaryResult> SummarizeAsync(
        SummarizationInput input,
        IAgent agent,
        int? maxTokens,
        CancellationToken ct) =>
        KvCacheSummarizer.SummarizeWithLlmAsync(
            DefContext.Get(LlmKeys.Llm),
            input,
            agent,
            config.SummarizationProvider,
            config.SummarizationModel,
            maxTokens,
            ct);

    /// <summary>
    /// Selects [firstIdx .. keepFromIdx-1], protecting a system/message at surface node 0,
    /// retaining newest retainTokens verbatim, and backing up until ToolPairingBalance.IsBalancedBefore succeeds.
    /// </summary>
    public static (int StartSeq, int EndSeq)? SelectCompactableRange(
        Dsh.Core.Session.Session session,
        TokenMeasurement measurement,
        int retainTokens)
    {
        var nodes = session.Surface.Nodes;
        if (nodes.Count < 2) return null;

        var firstIdx = session.EventAt(nodes[0])?.Type == SessionEventTypes.SystemMessage ? 1 : 0;
        if (firstIdx >= nodes.Count - 1) return null;

        var keepFromIdx = nodes.Count;
        var retained = 0;

        for (var i = nodes.Count - 1; i >= firstIdx; i--)
        {
            retained += measurement.Nodes[i].Tokens;
            keepFromIdx = i;
            if (retained >= retainTokens) break;
        }

        // Back up until the cut before keepFromIdx never severs an active tool-call / tool-result pair.
        while (keepFromIdx > firstIdx)
        {
            if (keepFromIdx < nodes.Count && ToolPairingBalance.IsBalancedBefore(session, nodes[keepFromIdx]))
                break;
            keepFromIdx--;
        }

        if (keepFromIdx <= firstIdx) return null;

        return (nodes[firstIdx], nodes[keepFromIdx - 1]);
    }

    private async Task<CompactionResult> RunRegionTransactionAsync(
        Dsh.Core.Session.Session session,
        int startSeq,
        int endSeq,
        IAgent agent,
        bool requireOpenTurn,
        StabilityMode stability,
        string? sourceCommandId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Resolve spec before synchronous validation/lock checks so there is zero await before appending compaction/start.
        var spec = await ResolveSpecAsync(agent, ct).ConfigureAwait(false);

        // 1. Validate surface span and tool-pairing boundaries.
        var (startIdx, endIdx, shadowedSeqs) = ValidateSurfaceSpan(session, startSeq, endSeq);

        // 2. Fork-safe durable lock check against compaction/start and session/end-seed.
        var entry = InspectEntryState(session);
        if (entry.UnmatchedStart is not null && (entry.LatestEndSeedSeq is null || entry.UnmatchedStart.Seq > entry.LatestEndSeedSeq.Value))
        {
            throw new ManualCompactionException(
                "busy",
                $"Session '{session.Id}' already has an active compaction lock at seq {entry.UnmatchedStart.Seq}.");
        }

        int? ownerTurn;
        if (requireOpenTurn)
        {
            ownerTurn = entry.OpenTurn ?? throw new InvalidOperationException("compactRegion requires an open turn.");
        }
        else
        {
            ownerTurn = null;
        }

        var compactionId = $"cmp-{Guid.NewGuid():N}";
        var meter = DefContext.Get(CompactionKeys.TokenMeter);
        var replaceGenAtStart = session.Surface.ReplaceGeneration;
        var nodeCountAtStart = session.Surface.Nodes.Count;

        // 3. Acquire durable lock synchronously before any async summarization yields.
        var startEvent = session.Append(
            CompactionEventTypes.Start,
            new CompactionStartData(compactionId, ownerTurn, sourceCommandId));

        var closing = false;
        try
        {
            var (shadowedHeuristic, shadowedRoute, input) = PrepareSnapshot(session, meter, startIdx, endIdx, shadowedSeqs);

            SummaryResult summaryResult;
            var retries = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    summaryResult = await SummarizeAsync(input, agent, spec?.SummaryMaxTokens ?? config.MaxTokens, ct)
                        .ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AssertStable(session, stability, replaceGenAtStart, nodeCountAtStart, shadowedSeqs);

                    if (retries >= config.CompactionRetries)
                        throw;

                    // Synchronous compaction/summary-error recovery waterfall (e.g., image-offload).
                    var recovered = await DefContext.Root.Events.WaterfallAsync(
                        CompactionKeys.SummaryError,
                        new SummaryErrorPayload(session, shadowedSeqs, ex, ct),
                        () => ValueTask.FromResult(false)).ConfigureAwait(false);

                    if (!recovered) throw;

                    retries++;
                    // Re-derive and re-price the mutated selection before retrying inside the same bracket.
                    (shadowedHeuristic, shadowedRoute, input) = PrepareSnapshot(session, meter, startIdx, endIdx, shadowedSeqs);
                }
            }

            // 4. Revalidate surface stability and enforce shrink check.
            AssertStable(session, stability, replaceGenAtStart, nodeCountAtStart, shadowedSeqs);

            var checkpointMessage = new UserMessage(
                Id: $"cmp-msg-{compactionId}",
                Content: KvCacheSummarizer.FrameSummary(summaryResult.Summary),
                Source: CompactionCheckpoint.CreateSource(compactionId, sourceCommandId));

            var framedTokens = meter.EstimateMessage(checkpointMessage);
            if (framedTokens >= shadowedRoute)
            {
                throw new ManualCompactionException(
                    "summary-failed",
                    $"Compaction summary did not shrink span ({framedTokens} framed tokens >= {shadowedRoute} shadowed tokens).");
            }

            // 5. Commit compaction/summary immediately followed by the sole replacement user/message.
            var committed = session.AppendBatch([
                new SessionEventInput(
                    CompactionEventTypes.Summary,
                    new CompactionSummaryData(
                        CompactionId: compactionId,
                        Summary: summaryResult.Summary,
                        ShadowedRange: new ShadowedRange(startSeq, endSeq),
                        ShadowedSeqs: shadowedSeqs,
                        ShadowedTokenCount: shadowedHeuristic,
                        Provider: summaryResult.Provider,
                        Model: summaryResult.Model,
                        MaxTokens: summaryResult.MaxTokens,
                        Usage: summaryResult.Usage,
                        RawOutput: summaryResult.RawOutput,
                        LlmStreamCall: summaryResult.LlmStreamCall,
                        SourceCommandId: sourceCommandId)),
                new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new UserMessageEventData(checkpointMessage),
                    new SurfaceIntent(SurfaceOp.Replace(startSeq, endSeq), SourceEventSeqs: shadowedSeqs))
            ]);

            // 6. Release durable lock.
            closing = true;
            var endEvent = session.Append(
                CompactionEventTypes.End,
                new CompactionEndData(compactionId, ownerTurn, Error: null, SourceCommandId: sourceCommandId));

            return new CompactionResult(
                CompactionId: compactionId,
                StartSeq: startEvent.Seq,
                SummarySeq: committed[0].Seq,
                ReplacementSeq: committed[1].Seq,
                EndSeq: endEvent.Seq,
                ShadowedRange: new ShadowedRange(startSeq, endSeq),
                ShadowedSeqs: shadowedSeqs,
                ShadowedTokenCount: shadowedHeuristic,
                FramedSummaryTokenCount: framedTokens);
        }
        catch (Exception ex)
        {
            // Exactly one close attempt; a failed close deliberately leaves an orphaned lock.
            if (!closing)
            {
                closing = true;
                session.Append(
                    CompactionEventTypes.End,
                    new CompactionEndData(compactionId, ownerTurn, Error: ex.Message, SourceCommandId: sourceCommandId));
            }
            throw;
        }
    }

    private async Task<ResolvedCompactSpec?> ResolveSpecAsync(IAgent agent, CancellationToken ct)
    {
        var route = agent.CurrentModel();
        if (route is null) return null;

        var llm = DefContext.Get(LlmKeys.Llm);
        var prepared = await llm.PrepareCallAsync(
            new CallConfig(route.Provider, route.Model, agent.Options.MaxTokens, route.ReasoningEffort),
            ct).ConfigureAwait(false);

        if (prepared.ModelInfo.ContextWindow is not { } w || w <= 0)
            return null;

        var policy = config.ModelPolicies?.FirstOrDefault(p =>
            string.Equals(p.Provider, route.Provider, StringComparison.Ordinal) &&
            string.Equals(p.Model, route.Model, StringComparison.Ordinal));

        var thresholdRatio = policy?.ThresholdRatio ?? config.ThresholdRatio;
        var headroom = policy?.HeadroomTokens ?? config.HeadroomTokens;
        var retainRatio = policy?.RetainRatio ?? config.RetainRatio;
        var explicitRetain = policy?.RetainTokens ?? config.RetainTokens;
        var summaryMax = policy?.MaxTokens ?? config.MaxTokens;

        var o = prepared.ResolvedConfig.MaxTokens ?? prepared.ModelInfo.DefaultMaxTokens ?? 4096;
        var messageBudget = Math.Max(0, w - o);
        var pressureBudget = Math.Max(0, messageBudget - headroom);
        var thresholdTokens = (int)Math.Floor(Math.Min(w * thresholdRatio, pressureBudget));
        var retainTokens = explicitRetain ?? (int)Math.Floor(messageBudget * retainRatio);

        return new ResolvedCompactSpec(w, o, thresholdTokens, retainTokens, summaryMax);
    }

    private static (int StartIdx, int EndIdx, List<int> ShadowedSeqs) ValidateSurfaceSpan(
        Dsh.Core.Session.Session session,
        int startSeq,
        int endSeq)
    {
        var nodes = session.Surface.Nodes;
        var startIdx = -1;
        var endIdx = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] == startSeq) startIdx = i;
            if (nodes[i] == endSeq) endIdx = i;
        }

        if (startIdx < 0 || endIdx < 0 || startIdx > endIdx)
            throw new InvalidOperationException($"Invalid compaction range [{startSeq}..{endSeq}].");

        if (startIdx == 0 && session.EventAt(nodes[0])?.Type == SessionEventTypes.SystemMessage)
            throw new InvalidOperationException("Compaction cannot shadow the system/message at surface node 0.");

        if (!ToolPairingBalance.IsBalancedBefore(session, startSeq) || !ToolPairingBalance.IsBalancedAfter(session, endSeq))
            throw new InvalidOperationException($"Compaction range [{startSeq}..{endSeq}] splits an active tool-call/result pair.");

        var shadowed = new List<int>(endIdx - startIdx + 1);
        for (var i = startIdx; i <= endIdx; i++)
            shadowed.Add(nodes[i]);

        return (startIdx, endIdx, shadowed);
    }

    private static (int ShadowedHeuristic, int ShadowedRoute, SummarizationInput Input) PrepareSnapshot(
        Dsh.Core.Session.Session session,
        TokenMeterService meter,
        int startIdx,
        int endIdx,
        IReadOnlyList<int> shadowedSeqs)
    {
        _ = endIdx;
        var measurement = meter.Measure(session);
        var heuristic = 0;
        var route = 0;

        if (startIdx + shadowedSeqs.Count > measurement.Nodes.Count)
            throw new ManualCompactionException("surface-changed", "Selected surface shrunk before summarization began.");

        for (var i = 0; i < shadowedSeqs.Count; i++)
        {
            var node = measurement.Nodes[startIdx + i];
            if (node.Seq != shadowedSeqs[i])
                throw new ManualCompactionException("surface-changed", "Selected surface changed before summarization began.");
            heuristic += node.HeuristicTokens;
            route += node.Tokens;
        }

        return (heuristic, route, KvCacheSummarizer.BuildInput(session, shadowedSeqs));
    }

    private static void AssertStable(
        Dsh.Core.Session.Session session,
        StabilityMode mode,
        int replaceGenAtStart,
        int nodeCountAtStart,
        IReadOnlyList<int> shadowedSeqs)
    {
        var nodes = session.Surface.Nodes;
        if (mode == StabilityMode.WholeSurface)
        {
            if (session.Surface.ReplaceGeneration != replaceGenAtStart || nodes.Count != nodeCountAtStart)
                throw new ManualCompactionException("surface-changed", "Surface mutated during automatic compaction.");
            return;
        }

        // Manual /compact tolerates append-only growth outside the selected contiguous span.
        var startIdx = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] == shadowedSeqs[0]) { startIdx = i; break; }
        }

        if (startIdx < 0 || startIdx + shadowedSeqs.Count > nodes.Count)
            throw new ManualCompactionException("surface-changed", "Selected span is no longer present on the surface.");

        for (var i = 0; i < shadowedSeqs.Count; i++)
        {
            if (nodes[startIdx + i] != shadowedSeqs[i])
                throw new ManualCompactionException("surface-changed", "Selected span changed during manual compaction.");
        }
    }

    private static EntryState InspectEntryState(Dsh.Core.Session.Session session)
    {
        int? openTurn = null;
        var sawTurnEnd = false;
        SessionEvent? unmatchedStart = null;
        var sawCompactionEnd = false;
        int? latestEndSeedSeq = null;

        for (var seq = session.Seq - 1; seq >= 0; seq--)
        {
            var ev = session.EventAt(seq)!;
            if (latestEndSeedSeq is null && ev.Type == SessionEventTypes.EndSeed)
                latestEndSeedSeq = seq;

            if (!sawTurnEnd && openTurn is null)
            {
                if (ev.Type == SessionEventTypes.TurnEnd) sawTurnEnd = true;
                else if (ev.Type == SessionEventTypes.TurnStart) openTurn = LosslessJson.Deserialize<TurnStartData>(ev.Data).Turn;
            }

            if (!sawCompactionEnd && unmatchedStart is null)
            {
                if (ev.Type == CompactionEventTypes.End) sawCompactionEnd = true;
                else if (ev.Type == CompactionEventTypes.Start) unmatchedStart = ev;
            }
        }

        return new EntryState(openTurn, unmatchedStart, latestEndSeedSeq);
    }
}
