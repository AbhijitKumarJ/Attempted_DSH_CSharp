using Dsh.Llm.Core;

namespace Dsh.Core.Session;

public static class SessionRepair
{
    public const string ToolNotStartedCode = "TOOL_NOT_STARTED";
    public const string ToolOutcomeUnknownCode = "TOOL_OUTCOME_UNKNOWN";

    public sealed class ToolCallRecovery(string causeKind = "interrupted")
    {
        private sealed class PendingCall(int turn, int step, string name)
        {
            public int Turn { get; } = turn;
            public int Step { get; } = step;
            public string Name { get; } = name;
            public int? CallSeq { get; set; }
        }

        private readonly Dictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
        private int? _openTurn;
        private int? _openStep;
        private int _lastSeq = -1;
        private long _lastTime;

        public bool HasOpenTurn => _openTurn.HasValue;
        public bool HasOpenStep => _openStep.HasValue;

        public void Observe(SessionEvent ev)
        {
            _lastSeq = ev.Seq;
            _lastTime = ev.Time;

            switch (ev.Type)
            {
                case SessionEventTypes.TurnStart:
                    _openTurn = LosslessJson.Deserialize<TurnStartData>(ev.Data).Turn;
                    _openStep = null;
                    _pending.Clear();
                    break;

                case SessionEventTypes.TurnEnd:
                    _openTurn = null;
                    _openStep = null;
                    _pending.Clear();
                    break;

                case SessionEventTypes.StepStart:
                    var ss = LosslessJson.Deserialize<StepStartData>(ev.Data);
                    _openTurn ??= ss.Turn;
                    _openStep = ss.Step;
                    break;

                case SessionEventTypes.StepEnd:
                    _openStep = null;
                    _pending.Clear();
                    break;

                case SessionEventTypes.AssistantMessage:
                    var am = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
                    foreach (var block in am.Message.Content)
                    {
                        if (block is ToolCallBlock tc)
                            _pending[tc.Id] = new PendingCall(am.Turn, am.Step, tc.Name);
                    }
                    break;

                case SessionEventTypes.ToolCall:
                    var call = LosslessJson.Deserialize<ToolCallEventData>(ev.Data);
                    if (_pending.TryGetValue(call.CallId, out var entry))
                        entry.CallSeq = ev.Seq;
                    break;

                case SessionEventTypes.ToolResult:
                    if (ev.IsAppendSurfaceEvent)
                    {
                        var res = LosslessJson.Deserialize<ToolResultEventData>(ev.Data);
                        if (_pending.TryGetValue(res.Message.Source.CallId, out var p)
                            && p.Turn == res.Turn && p.Step == res.Step)
                        {
                            _pending.Remove(res.Message.Source.CallId);
                        }
                    }
                    break;
            }
        }

        public IReadOnlyList<SessionEvent> BuildClosers()
        {
            if (!_openTurn.HasValue && !_openStep.HasValue && _pending.Count == 0)
                return [];

            var closers = new List<SessionEvent>();
            var nextSeq = _lastSeq + 1;
            var time = _lastTime;

            foreach (var (callId, call) in _pending)
            {
                var started = call.CallSeq.HasValue;
                var errorCode = started ? ToolOutcomeUnknownCode : ToolNotStartedCode;
                var text = causeKind == "forked"
                    ? $"Tool call '{call.Name}' was not completed before this session was forked ({errorCode}). Re-run if still needed."
                    : $"Tool call '{call.Name}' was interrupted before producing a result ({errorCode}).";

                var msg = new ToolResultMessage(
                    Id: $"repair-{callId}",
                    Source: new ToolResultSource(callId, call.Name),
                    Content: [new TextBlock(text)],
                    IsError: true,
                    ErrorCode: errorCode);

                closers.Add(new SessionEvent(
                    Seq: nextSeq++,
                    Time: time,
                    Type: SessionEventTypes.ToolResult,
                    Data: LosslessJson.Snapshot(new ToolResultEventData(msg, call.Turn, call.Step), "repair:tool/result"),
                    SurfaceOp: SurfaceOp.Append));
            }

            if (_openStep.HasValue && _openTurn.HasValue)
            {
                closers.Add(new SessionEvent(
                    Seq: nextSeq++,
                    Time: time,
                    Type: SessionEventTypes.StepEnd,
                    Data: LosslessJson.Snapshot(new StepEndData(_openTurn.Value, _openStep.Value, causeKind), "repair:step/end")));
            }

            if (_openTurn.HasValue)
            {
                closers.Add(new SessionEvent(
                    Seq: nextSeq++,
                    Time: time,
                    Type: SessionEventTypes.TurnEnd,
                    Data: LosslessJson.Snapshot(new TurnEndData(_openTurn.Value, new TurnEndReason(causeKind)), "repair:turn/end")));
            }

            return closers;
        }
    }

    public static IReadOnlyList<SessionEvent> OpenTurnClosers(IReadOnlyList<SessionEvent> events, string causeKind)
    {
        var recovery = new ToolCallRecovery(causeKind);
        foreach (var ev in events)
            recovery.Observe(ev);
        return recovery.BuildClosers();
    }

    public static IReadOnlyList<SessionEvent> InterruptedTurnClosers(IReadOnlyList<SessionEvent> events) =>
        OpenTurnClosers(events, "interrupted");

    /// <summary>
    /// Copies [0..boundary], appends session/end-seed { inherited: true }, and closes any open tail with 'forked'.
    /// </summary>
    public static IReadOnlyList<SessionEvent> BuildForkSeed(IReadOnlyList<SessionEvent> sourceEvents, int boundarySeq)
    {
        if (boundarySeq < 0 || boundarySeq >= sourceEvents.Count)
            throw new ArgumentOutOfRangeException(nameof(boundarySeq), $"Fork boundary {boundarySeq} is outside [0..{sourceEvents.Count - 1}].");

        var seed = new List<SessionEvent>(boundarySeq + 5);
        for (var i = 0; i <= boundarySeq; i++)
            seed.Add(sourceEvents[i]);

        seed.Add(new SessionEvent(
            Seq: boundarySeq + 1,
            Time: sourceEvents[boundarySeq].Time,
            Type: SessionEventTypes.EndSeed,
            Data: LosslessJson.Snapshot(new EndSeedData(Inherited: true), "fork:end-seed")));

        seed.AddRange(OpenTurnClosers(seed, "forked"));
        return seed;
    }
}
