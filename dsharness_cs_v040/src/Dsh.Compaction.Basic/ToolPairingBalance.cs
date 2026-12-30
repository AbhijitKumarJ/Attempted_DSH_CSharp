using System.Runtime.CompilerServices;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public static class ToolPairingBalance
{
    private sealed class BalanceCache
    {
        public bool Initialized { get; set; }
        public int Generation { get; set; }
        public List<bool> CutBalanced { get; } = [true]; // Entry 0: cut before node 0 is trivially balanced.
        public Dictionary<int, int> IndexBySeq { get; } = [];
        public int InProgressToolCalls { get; set; }
    }

    private static readonly ConditionalWeakTable<Dsh.Core.Session.Session, BalanceCache> CacheBySession = new();
    private static readonly Lock TableGate = new();

    public static bool IsBalancedBefore(Dsh.Core.Session.Session session, int seq) => ReadCutBalanced(session, seq, after: false);

    public static bool IsBalancedAfter(Dsh.Core.Session.Session session, int seq) => ReadCutBalanced(session, seq, after: true);

    private static bool ReadCutBalanced(Dsh.Core.Session.Session session, int seq, bool after)
    {
        ArgumentNullException.ThrowIfNull(session);
        var cache = GetOrCreateCache(session);
        lock (cache)
        {
            SyncCache(session, cache);
            if (!cache.IndexBySeq.TryGetValue(seq, out var idx))
                throw new InvalidOperationException($"tool-pairing balance: seq {seq} is not on the current surface.");
            return cache.CutBalanced[after ? idx + 1 : idx];
        }
    }

    private static BalanceCache GetOrCreateCache(Dsh.Core.Session.Session session)
    {
        lock (TableGate)
        {
            if (!CacheBySession.TryGetValue(session, out var cache))
            {
                cache = new BalanceCache();
                CacheBySession.Add(session, cache);
            }
            return cache;
        }
    }

    private static void SyncCache(Dsh.Core.Session.Session session, BalanceCache cache)
    {
        var (nodes, generation) = SnapshotSurface(session.Surface);
        var needsRebuild = !cache.Initialized
                           || cache.Generation != generation
                           || cache.CutBalanced.Count - 1 > nodes.Count;

        if (!needsRebuild && cache.CutBalanced.Count - 1 == nodes.Count)
            return;

        var processed = needsRebuild ? 0 : cache.CutBalanced.Count - 1;
        var inProgress = needsRebuild ? 0 : cache.InProgressToolCalls;
        var pendingCuts = new List<bool>(nodes.Count - processed);

        // Validate unseen tail before mutating cache state.
        for (var i = processed; i < nodes.Count; i++)
        {
            var seq = nodes[i];
            var ev = session.EventAt(seq);
            if (ev is null || ev.Seq != seq)
                throw new InvalidOperationException($"tool-pairing balance: surface seq {seq} has no matching session event.");

            inProgress += EventDelta(ev);
            if (inProgress < 0)
                throw new InvalidOperationException($"tool-pairing balance: tool/result at surface seq {seq} has no matching tool-call.");

            pendingCuts.Add(inProgress == 0);
        }

        if (needsRebuild)
        {
            cache.CutBalanced.Clear();
            cache.CutBalanced.Add(true);
            cache.IndexBySeq.Clear();
            cache.Generation = generation;
            cache.Initialized = true;
        }

        for (var i = processed; i < nodes.Count; i++)
            cache.IndexBySeq[nodes[i]] = i;

        cache.CutBalanced.AddRange(pendingCuts);
        cache.InProgressToolCalls = inProgress;
    }

    private static (IReadOnlyList<int> Nodes, int Generation) SnapshotSurface(ISessionSurface surface)
    {
        while (true)
        {
            var generation = surface.ReplaceGeneration;
            var nodes = surface.Nodes;
            if (generation == surface.ReplaceGeneration)
                return (nodes, generation);
        }
    }

    private static int EventDelta(SessionEvent ev) => ev.Type switch
    {
        SessionEventTypes.AssistantMessage =>
            LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data).Message.Content.Count(b => b is ToolCallBlock),
        SessionEventTypes.ToolResult => -1,
        _ => 0
    };
}
