using Dsh.Core.Agent;
using Dsh.Llm.Core;

namespace Dsh.Core.AgentLoop;

public sealed record AssistantAttemptData(
    int Turn,
    int Step,
    string AttemptId,
    IReadOnlyList<AssistantStreamRecord> Stream,
    FinishReason Finish,
    TokenUsage? Usage = null);

public sealed record AssistantMessageWithStreamData(
    AssistantMessage Message,
    int Turn,
    int Step,
    IReadOnlyList<AssistantStreamRecord> Stream,
    ReplayEnvelope? ReplayState = null);

internal sealed class AssistantStreamAttempt
{
    private readonly AssistantStreamAccumulator _accumulator = new();
    private readonly BlockAssembler _assembler = new();
    private readonly Func<int> _nextRevision;
    private readonly Action<AssistantStreamFrame> _emit;
    private int _index;
    private bool _ended;

    public string AttemptId { get; }
    public int Turn { get; }
    public int Step { get; }
    public bool Ended => _ended;

    public AssistantStreamAttempt(
        string sessionId,
        int attemptNumber,
        Func<int> nextRevision,
        int turn,
        int step,
        Action<AssistantStreamFrame> emit)
    {
        AttemptId = $"{sessionId}:{attemptNumber}";
        _nextRevision = nextRevision;
        Turn = turn;
        Step = step;
        _emit = emit;

        _emit(new AssistantStreamStartFrame(AttemptId, _nextRevision(), turn, step));
    }

    public void Push(StreamChunk chunk)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timed = _accumulator.Push(new TimedStreamChunk(time, chunk));
        _assembler.Push(timed.Chunk);
        _emit(new AssistantStreamChunkFrame(AttemptId, _nextRevision(), _index++, time, timed.Chunk));
    }

    public IReadOnlyList<ContentBlock> Blocks() => _assembler.Blocks();
    public IReadOnlyList<ContentBlock> InterruptedBlocks() => _assembler.InterruptedBlocks();
    public TokenUsage? Usage => _assembler.Usage;
    public FinishReason Finish => _assembler.Finish;
    public ReplayEnvelope? ReplayState => _assembler.ReplayState;
    public IReadOnlyList<AssistantStreamRecord> CompactStream() => _accumulator.Snapshot();

    public void SettleCommitted(string eventType, int seq)
    {
        if (_ended) return;
        _ended = true;
        _emit(new AssistantStreamEndFrame(
            AttemptId, _nextRevision(), _index,
            new AssistantStreamEndOutcome("committed", eventType, seq)));
    }

    public void Abandon()
    {
        if (_ended) return;
        _ended = true;
        _emit(new AssistantStreamEndFrame(
            AttemptId, _nextRevision(), _index,
            new AssistantStreamEndOutcome("abandoned")));
    }
}
