using Dsh.Llm.Core;

namespace Dsh.Core.Session;

public sealed record SurfaceFoldReplacement(
    int Seq,
    int Start,
    int End,
    IReadOnlyList<int> ShadowedSeqs);

public sealed record SurfaceFoldResult(
    IReadOnlyList<int> Nodes,
    IReadOnlyList<SurfaceFoldReplacement> Replacements,
    IReadOnlyDictionary<int, Message> ProjectedMessages);

public interface ISessionMessageProjection
{
    string EventType { get; }

    /// <summary>
    /// Returns updated immutable Message replacements keyed by target event Seq.
    /// </summary>
    IReadOnlyDictionary<int, Message> Project(
        SessionEvent projectionEvent,
        IReadOnlyList<SessionEvent> log,
        IReadOnlyDictionary<int, Message> currentOverrides);
}

public interface ISessionSurface
{
    IReadOnlyList<int> Nodes { get; }
    int ReplaceGeneration { get; }
    int ContentGeneration { get; }
    bool Contains(int seq);
}

public sealed class SurfaceManager : ISessionSurface
{
    private readonly Lock _gate;
    private readonly List<int> _nodes = [];
    private readonly HashSet<int> _nodeSet = [];
    private readonly Dictionary<int, Message> _projectedOverrides = [];
    private readonly Dictionary<string, ISessionMessageProjection> _projections = new(StringComparer.Ordinal);
    private readonly List<SessionEvent> _logRef;
    private int _replaceGeneration;
    private int _contentGeneration;

    public IReadOnlyList<int> Nodes { get { lock (_gate) return [.. _nodes]; } }
    public int ReplaceGeneration { get { lock (_gate) return _replaceGeneration; } }
    public int ContentGeneration { get { lock (_gate) return _contentGeneration; } }

    internal IReadOnlyList<int> NodesUnsafe => _nodes;
    internal int ContentGenerationUnsafe => _contentGeneration;
    internal IReadOnlyDictionary<int, Message> ProjectedOverrides => _projectedOverrides;

    public SurfaceManager(
        List<SessionEvent> logRef,
        IEnumerable<ISessionMessageProjection>? projections = null,
        Lock? gate = null)
    {
        _gate = gate ?? new Lock();
        _logRef = logRef;
        if (projections is not null)
        {
            foreach (var p in projections)
                _projections[p.EventType] = p;
        }
    }

    public bool Contains(int seq) { lock (_gate) return _nodeSet.Contains(seq); }

    internal void RegisterProjection(ISessionMessageProjection projection)
    {
        _projections[projection.EventType] = projection;
        RebuildFromLog();
    }

    internal void RebuildFromLog()
    {
        _nodes.Clear();
        _nodeSet.Clear();
        _projectedOverrides.Clear();
        foreach (var ev in _logRef)
        {
            var plan = ValidateAndPlan(ev, _nodes, _logRef, _projectedOverrides);
            ApplyPlan(ev, plan);
        }
        _contentGeneration++;
    }

    internal sealed record SurfacePlan(
        bool IsAppend,
        int ReplaceStartIndex,
        int ReplaceCount,
        IReadOnlyDictionary<int, Message>? ProjectionDelta);

    internal SurfacePlan? ValidateNext(SessionEvent candidate, IReadOnlyList<SessionEvent> priorLog) =>
        ValidateAndPlan(candidate, _nodes, priorLog, _projectedOverrides);

    internal Action PrepareBatch(IReadOnlyList<SessionEvent> candidates, IReadOnlyList<SessionEvent> priorLog)
    {
        var simNodes = new List<int>(_nodes);
        var simLog = new List<SessionEvent>(priorLog.Count + candidates.Count);
        simLog.AddRange(priorLog);
        var simOverrides = new Dictionary<int, Message>(_projectedOverrides);
        var plans = new List<(SessionEvent Event, SurfacePlan? Plan)>(candidates.Count);

        foreach (var ev in candidates)
        {
            var plan = ValidateAndPlan(ev, simNodes, simLog, simOverrides);
            plans.Add((ev, plan));
            simLog.Add(ev);

            if (plan is not null)
            {
                if (plan.IsAppend)
                {
                    simNodes.Add(ev.Seq);
                }
                else if (plan.ReplaceCount > 0)
                {
                    simNodes.RemoveRange(plan.ReplaceStartIndex, plan.ReplaceCount);
                    simNodes.Insert(plan.ReplaceStartIndex, ev.Seq);
                }
                else if (plan.ProjectionDelta is { Count: > 0 })
                {
                    foreach (var (targetSeq, msg) in plan.ProjectionDelta)
                        simOverrides[targetSeq] = msg;
                }
            }
        }

        return () =>
        {
            foreach (var (ev, plan) in plans)
                ApplyPlan(ev, plan);
        };
    }

    internal void CommitSingle(SessionEvent ev, SurfacePlan? plan) => ApplyPlan(ev, plan);

    private SurfacePlan? ValidateAndPlan(
        SessionEvent ev,
        List<int> currentNodes,
        IReadOnlyList<SessionEvent> priorLog,
        IReadOnlyDictionary<int, Message> currentOverrides)
    {
        var eligible = SessionEventTypes.IsSurfaceEligible(ev.Type);

        if (eligible && ev.SurfaceOp is null)
            throw new InvalidOperationException($"Surface event '{ev.Type}' at seq {ev.Seq} requires a SurfaceOp.");

        if (!eligible && ev.SurfaceOp is not null)
            throw new InvalidOperationException($"Log-only event '{ev.Type}' at seq {ev.Seq} must not carry a SurfaceOp.");

        if (ev.SourceEventSeqs is not null)
        {
            if (ev.Type == SessionEventTypes.AssistantMessage)
                throw new InvalidOperationException($"assistant/message at seq {ev.Seq} cannot cite SourceEventSeqs.");

            var seen = new HashSet<int>();
            foreach (var src in ev.SourceEventSeqs)
            {
                if (src < 0 || src >= ev.Seq)
                    throw new InvalidOperationException($"SourceEventSeq {src} on event seq {ev.Seq} must reference an earlier event.");
                if (!seen.Add(src))
                    throw new InvalidOperationException($"Duplicate SourceEventSeq {src} on event seq {ev.Seq}.");
            }
        }

        if (ev.SurfaceOp is AppendSurfaceOp)
            return new SurfacePlan(IsAppend: true, ReplaceStartIndex: -1, ReplaceCount: 0, ProjectionDelta: null);

        if (ev.SurfaceOp is ReplaceSurfaceOp rep)
        {
            var startIdx = currentNodes.IndexOf(rep.StartSeq);
            var endIdx = currentNodes.IndexOf(rep.EndSeq);
            if (startIdx < 0 || endIdx < 0 || startIdx > endIdx)
                throw new InvalidOperationException(
                    $"Invalid replace range [{rep.StartSeq}..{rep.EndSeq}] at seq {ev.Seq}: endpoints must exist on surface in order.");

            var count = endIdx - startIdx + 1;

            // System prompt head protection: node 0 system/message can only be replaced by another system/message covering ONLY node 0.
            if (startIdx == 0 && priorLog[currentNodes[0]].Type == SessionEventTypes.SystemMessage)
            {
                if (ev.Type != SessionEventTypes.SystemMessage || count != 1)
                    throw new InvalidOperationException(
                        $"Surface replacement at seq {ev.Seq} cannot shadow system/message head at node 0.");
            }

            return new SurfacePlan(IsAppend: false, ReplaceStartIndex: startIdx, ReplaceCount: count, ProjectionDelta: null);
        }

        // Log-only event: check if a registered message projection interprets it.
        if (_projections.TryGetValue(ev.Type, out var projection))
        {
            var delta = projection.Project(ev, priorLog, currentOverrides);
            return new SurfacePlan(IsAppend: false, ReplaceStartIndex: -1, ReplaceCount: 0, ProjectionDelta: delta);
        }

        return null;
    }

    private void ApplyPlan(SessionEvent ev, SurfacePlan? plan)
    {
        if (plan is null) return;

        if (plan.IsAppend)
        {
            _nodes.Add(ev.Seq);
            _nodeSet.Add(ev.Seq);
            return;
        }

        if (plan.ReplaceCount > 0)
        {
            for (var i = plan.ReplaceStartIndex; i < plan.ReplaceStartIndex + plan.ReplaceCount; i++)
                _nodeSet.Remove(_nodes[i]);

            _nodes.RemoveRange(plan.ReplaceStartIndex, plan.ReplaceCount);
            _nodes.Insert(plan.ReplaceStartIndex, ev.Seq);
            _nodeSet.Add(ev.Seq);
            _replaceGeneration++;
            _contentGeneration++;
        }

        if (plan.ProjectionDelta is { Count: > 0 })
        {
            foreach (var (targetSeq, msg) in plan.ProjectionDelta)
                _projectedOverrides[targetSeq] = msg;
            _contentGeneration++;
        }
    }

    public static Message? DeriveEventMessage(
        SessionEvent ev,
        IReadOnlyDictionary<int, Message>? overrides = null)
    {
        if (overrides is not null && overrides.TryGetValue(ev.Seq, out var projected))
            return IsEmptyWireMessage(projected) ? null : projected;

        Message? message = ev.Type switch
        {
            SessionEventTypes.SystemMessage => LosslessJson.Deserialize<SystemMessageEventData>(ev.Data).Message,
            SessionEventTypes.DeveloperMessage => LosslessJson.Deserialize<DeveloperMessageEventData>(ev.Data).Message,
            SessionEventTypes.UserMessage => LosslessJson.Deserialize<UserMessageEventData>(ev.Data).Message,
            SessionEventTypes.AssistantMessage => LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data).Message,
            SessionEventTypes.ToolResult => LosslessJson.Deserialize<ToolResultEventData>(ev.Data).Message,
            _ => null
        };

        return message is not null && !IsEmptyWireMessage(message) ? message : null;
    }

    private static bool IsEmptyWireMessage(Message msg) => msg switch
    {
        SystemMessage s => s.Content.Count == 0,
        DeveloperMessage d => d.Content.Count == 0,
        AssistantMessage a => a.Content.Count == 0,
        _ => false
    };

    /// <summary>Detached fold utility returning active nodes plus every shadowed replacement span.</summary>
    public static SurfaceFoldResult FoldSurface(
        IReadOnlyList<SessionEvent> events,
        IEnumerable<ISessionMessageProjection>? projections = null)
    {
        var nodes = new List<int>();
        var replacements = new List<SurfaceFoldReplacement>();
        var overrides = new Dictionary<int, Message>();
        var projMap = (projections ?? []).ToDictionary(p => p.EventType, StringComparer.Ordinal);

        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.SurfaceOp is AppendSurfaceOp)
            {
                nodes.Add(ev.Seq);
            }
            else if (ev.SurfaceOp is ReplaceSurfaceOp rep)
            {
                var startIdx = nodes.IndexOf(rep.StartSeq);
                var endIdx = nodes.IndexOf(rep.EndSeq);
                if (startIdx < 0 || endIdx < 0 || startIdx > endIdx)
                    throw new InvalidOperationException(
                        $"Invalid replace range [{rep.StartSeq}..{rep.EndSeq}] at seq {ev.Seq}: endpoints must exist on surface in order.");

                var count = endIdx - startIdx + 1;
                var shadowed = nodes.GetRange(startIdx, count);
                nodes.RemoveRange(startIdx, count);
                nodes.Insert(startIdx, ev.Seq);
                replacements.Add(new SurfaceFoldReplacement(ev.Seq, rep.StartSeq, rep.EndSeq, shadowed));
            }
            else if (projMap.TryGetValue(ev.Type, out var proj))
            {
                foreach (var (seq, msg) in proj.Project(ev, events, overrides))
                    overrides[seq] = msg;
            }
        }

        return new SurfaceFoldResult(nodes, replacements, overrides);
    }
}
