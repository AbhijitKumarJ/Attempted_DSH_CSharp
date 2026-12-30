using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Core.AgentLoop;

public sealed record InboxSpliceData(
    string Target,
    int Start,
    int DeleteCount,
    IReadOnlyList<UserMessage> Insert);

internal sealed class ReactLoopInbox : IAgentInbox
{
    public const string SpliceEventType = "agent/inbox/spliced";

    private readonly Session.Session _session;
    private readonly Lock _gate = new();
    private readonly List<UserMessage> _nextTurn = [];
    private readonly List<UserMessage> _nextStep = [];

    public ReactLoopInbox(Session.Session session)
    {
        _session = session;
        // Reconstruct any pending inbox messages from a restored/seeded session log.
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type != SpliceEventType) continue;
            var splice = LosslessJson.Deserialize<InboxSpliceData>(ev.Data);
            ApplyLocal(splice);
        }
    }

    public IReadOnlyList<UserMessage> NextTurn { get { lock (_gate) return [.. _nextTurn]; } }
    public IReadOnlyList<UserMessage> NextStep { get { lock (_gate) return [.. _nextStep]; } }
    public bool HasAny { get { lock (_gate) return _nextTurn.Count > 0 || _nextStep.Count > 0; } }

    public void Enqueue(UserMessage message, InboxTarget target)
    {
        lock (_gate)
        {
            var list = target == InboxTarget.NextTurn ? _nextTurn : _nextStep;
            var splice = new InboxSpliceData(
                Target: target == InboxTarget.NextTurn ? "next-turn" : "next-step",
                Start: list.Count,
                DeleteCount: 0,
                Insert: [message]);

            _session.Append(SpliceEventType, splice);
            ApplyLocal(splice);
        }
    }

    /// <summary>
    /// At turn start: claims all next-step messages plus one next-turn prompt.
    /// Mid-turn: claims only next-step steering/injected messages.
    /// </summary>
    public IReadOnlyList<UserMessage> Claim(InboxTarget boundary)
    {
        lock (_gate)
        {
            var claimed = new List<UserMessage>();

            if (_nextStep.Count > 0)
            {
                claimed.AddRange(_nextStep);
                var stepSplice = new InboxSpliceData("next-step", 0, _nextStep.Count, []);
                _session.Append(SpliceEventType, stepSplice);
                ApplyLocal(stepSplice);
            }

            if (boundary == InboxTarget.NextTurn && _nextTurn.Count > 0)
            {
                claimed.Add(_nextTurn[0]);
                var turnSplice = new InboxSpliceData("next-turn", 0, 1, []);
                _session.Append(SpliceEventType, turnSplice);
                ApplyLocal(turnSplice);
            }

            return claimed;
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            if (_nextStep.Count > 0)
            {
                var s = new InboxSpliceData("next-step", 0, _nextStep.Count, []);
                _session.Append(SpliceEventType, s);
                ApplyLocal(s);
            }
            if (_nextTurn.Count > 0)
            {
                var s = new InboxSpliceData("next-turn", 0, _nextTurn.Count, []);
                _session.Append(SpliceEventType, s);
                ApplyLocal(s);
            }
        }
    }

    private void ApplyLocal(InboxSpliceData splice)
    {
        var list = splice.Target == "next-turn" ? _nextTurn : _nextStep;
        if (splice.DeleteCount > 0)
            list.RemoveRange(splice.Start, splice.DeleteCount);
        if (splice.Insert.Count > 0)
            list.InsertRange(splice.Start, splice.Insert);
    }
}
