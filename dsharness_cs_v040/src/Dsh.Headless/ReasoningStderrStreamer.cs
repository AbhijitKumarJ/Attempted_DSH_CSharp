using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Llm.Core;

namespace Dsh.Headless;

internal sealed class ReasoningStderrStreamer : IAsyncDisposable
{
    private readonly IAgent _agent;
    private readonly TextWriter _stderr;
    private readonly EffectHandle _subscription;
    private readonly Lock _gate = new();

    private bool _open;
    private bool _endsWithNewline = true;
    private bool _disposed;

    public ReasoningStderrStreamer(HarnessContext ctx, IAgent agent, TextWriter stderr)
    {
        _agent = agent;
        _stderr = stderr;
        _subscription = ctx.On(AgentKeys.AssistantStream, OnFrame, new EventOptions(Global: true));
    }

    private void OnFrame(AssistantStreamPayload payload)
    {
        if (!ReferenceEquals(payload.Agent, _agent))
            return;

        lock (_gate)
        {
            if (_disposed) return;

            switch (payload.Frame)
            {
                case AssistantStreamStartFrame:
                case AssistantStreamEndFrame:
                    CloseSectionLocked();
                    return;

                case AssistantStreamChunkFrame chunkFrame:
                    HandleChunkLocked(chunkFrame.Chunk);
                    return;
            }
        }
    }

    private void HandleChunkLocked(StreamChunk chunk)
    {
        switch (chunk)
        {
            case ReasoningDeltaChunk rd:
                if (string.IsNullOrEmpty(rd.Text))
                    return;

                if (!_open)
                {
                    _stderr.Write("dsh: reasoning:\n");
                    _open = true;
                }

                _stderr.Write(rd.Text);
                _endsWithNewline = rd.Text.EndsWith('\n');
                return;

            case BlockStartChunk bs:
                if (!string.Equals(bs.BlockType, "reasoning", StringComparison.Ordinal))
                    CloseSectionLocked();
                return;

            case BlockEndChunk be:
                if (be.Block is not ReasoningBlock)
                    CloseSectionLocked();
                return;

            case UsageChunk:
                return;

            case TextDeltaChunk:
            case ToolCallDeltaChunk:
            case FinishChunk:
                CloseSectionLocked();
                return;
        }
    }

    private void CloseSectionLocked()
    {
        if (!_open) return;
        if (!_endsWithNewline)
            _stderr.Write('\n');
        _open = false;
        _endsWithNewline = true;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CloseSectionLocked();
        }

        await _subscription.DisposeAsync().ConfigureAwait(false);
    }
}
