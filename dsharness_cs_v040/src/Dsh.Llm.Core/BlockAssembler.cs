using System.Text;
using System.Text.Json;

namespace Dsh.Llm.Core;

public sealed class BlockAssembler
{
    private sealed class PartialBlock(string blockType)
    {
        public string BlockType { get; } = blockType;
        public StringBuilder Text { get; } = new();
        public string? ToolCallId { get; set; }
        public string? ToolCallName { get; set; }
        public StringBuilder ToolCallArguments { get; } = new();
        public ContentBlock? ClosedBlock { get; set; }
    }

    private readonly Dictionary<int, PartialBlock> _partials = [];
    private readonly List<int> _order = [];
    private TokenUsage? _usage;
    private FinishReason? _finish;
    private ReplayEnvelope? _replayState;

    public TokenUsage? Usage => _usage;
    public FinishReason Finish => _finish ?? new StopFinish();

    public void Push(StreamChunk chunk)
    {
        switch (chunk)
        {
            case BlockStartChunk s:
                if (!_partials.ContainsKey(s.Index))
                {
                    _partials[s.Index] = new PartialBlock(s.BlockType);
                    _order.Add(s.Index);
                }
                break;

            case TextDeltaChunk td:
                var tp = GetOrOpen(td.Index, "text");
                if (tp.ClosedBlock is null) tp.Text.Append(td.Text);
                break;

            case ReasoningDeltaChunk rd:
                var rp = GetOrOpen(rd.Index, "reasoning");
                if (rp.ClosedBlock is null) rp.Text.Append(rd.Text);
                break;

            case ToolCallDeltaChunk tcd:
                var tcp = GetOrOpen(tcd.Index, "tool-call");
                if (tcp.ClosedBlock is null)
                {
                    if (!string.IsNullOrEmpty(tcd.Id)) tcp.ToolCallId = tcd.Id;
                    if (!string.IsNullOrEmpty(tcd.Name)) tcp.ToolCallName = tcd.Name;
                    tcp.ToolCallArguments.Append(tcd.ArgumentsDelta);
                }
                break;

            case BlockEndChunk be:
                var bp = GetOrOpen(be.Index, be.Block switch
                {
                    TextBlock => "text",
                    ReasoningBlock => "reasoning",
                    ToolCallBlock => "tool-call",
                    _ => "unknown"
                });
                bp.ClosedBlock ??= be.Block;
                break;

            case UsageChunk u:
                _usage = u.Usage;
                break;

            case FinishChunk f:
                _finish = f.Reason;
                _replayState = f.ReplayState;
                break;
        }
    }

    public IReadOnlyList<ContentBlock> Blocks() => AssembleAligned().Blocks;
    public ReplayEnvelope? ReplayState => AssembleAligned().Replay;

    /// <summary>
    /// Extracts closed or open text/reasoning blocks with non-whitespace content;
    /// omits tool calls because cancellation precedes dispatch.
    /// </summary>
    public IReadOnlyList<ContentBlock> InterruptedBlocks()
    {
        var kept = new List<ContentBlock>();
        foreach (var idx in _order)
        {
            var p = _partials[idx];
            ContentBlock? candidate = p.ClosedBlock ?? p.BlockType switch
            {
                "text" => new TextBlock(p.Text.ToString()),
                "reasoning" => new ReasoningBlock(p.Text.ToString()),
                _ => null
            };

            if (candidate is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
                kept.Add(tb);
            else if (candidate is ReasoningBlock rb && !string.IsNullOrWhiteSpace(rb.Text))
                kept.Add(rb);
        }
        return kept;
    }

    private (IReadOnlyList<ContentBlock> Blocks, ReplayEnvelope? Replay) AssembleAligned()
    {
        var all = new List<ContentBlock>(_order.Count);
        foreach (var idx in _order)
            all.Add(Materialize(_partials[idx], idx));

        var dropToolCalls = Finish is MaxTokensFinish;
        List<ContentBlock> keptBlocks;
        List<bool>? keepMask = null;

        if (dropToolCalls)
        {
            keptBlocks = [];
            keepMask = new List<bool>(all.Count);
            foreach (var b in all)
            {
                var keep = b is not ToolCallBlock;
                keepMask.Add(keep);
                if (keep) keptBlocks.Add(b);
            }
        }
        else
        {
            keptBlocks = all;
        }

        var envelope = _replayState;
        if (envelope?.Blocks is null)
            return (keptBlocks, envelope);

        if (envelope.Blocks.Count != all.Count)
            return (keptBlocks, null);

        if (keepMask is null || keptBlocks.Count == all.Count)
            return (keptBlocks, envelope);

        var prunedReplayBlocks = new List<JsonElement?>(keptBlocks.Count);
        for (var i = 0; i < keepMask.Count; i++)
        {
            if (keepMask[i]) prunedReplayBlocks.Add(envelope.Blocks[i]);
        }

        return (keptBlocks, new ReplayEnvelope(envelope.Response, prunedReplayBlocks));
    }

    private PartialBlock GetOrOpen(int index, string blockType)
    {
        if (!_partials.TryGetValue(index, out var p))
        {
            p = new PartialBlock(blockType);
            _partials[index] = p;
            _order.Add(index);
        }
        return p;
    }

    private static ContentBlock Materialize(PartialBlock p, int index)
    {
        if (p.ClosedBlock is not null) return p.ClosedBlock;

        return p.BlockType switch
        {
            "text" => new TextBlock(p.Text.ToString()),
            "reasoning" => new ReasoningBlock(p.Text.ToString()),
            "tool-call" => new ToolCallBlock(
                p.ToolCallId ?? $"call_{index}",
                p.ToolCallName ?? string.Empty,
                p.ToolCallArguments.Length == 0 ? "{}" : p.ToolCallArguments.ToString()),
            _ => throw new InvalidOperationException($"Unclosed unknown content block '{p.BlockType}' at index {index}.")
        };
    }
}
