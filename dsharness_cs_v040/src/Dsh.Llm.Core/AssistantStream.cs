using System.Text.Json.Serialization;

namespace Dsh.Llm.Core;

public sealed record TimedStreamChunk(long Time, StreamChunk Chunk);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RawStreamRecord), "chunk")]
[JsonDerivedType(typeof(TextChunksRecord), "text-chunks")]
[JsonDerivedType(typeof(ReasoningChunksRecord), "reasoning-chunks")]
[JsonDerivedType(typeof(ToolCallChunksRecord), "tool-call-chunks")]
public abstract record AssistantStreamRecord;

public sealed record RawStreamRecord(long Time, StreamChunk Chunk) : AssistantStreamRecord;
public sealed record TextChunksRecord(long Time0, int Index, IReadOnlyList<long> Dt, IReadOnlyList<string> Texts) : AssistantStreamRecord;
public sealed record ReasoningChunksRecord(long Time0, int Index, IReadOnlyList<long> Dt, IReadOnlyList<string> Texts) : AssistantStreamRecord;
public sealed record ToolCallChunksRecord(long Time0, int Index, IReadOnlyList<long> Dt, string Id, string? Name, IReadOnlyList<string> Args) : AssistantStreamRecord;

public sealed class AssistantStreamAccumulator
{
    private sealed class MutableRun(string kind, long time0, int index, string? id = null, string? name = null)
    {
        public string Kind { get; } = kind;
        public long Time0 { get; } = time0;
        public long LastTime { get; set; } = time0;
        public int Index { get; } = index;
        public string? Id { get; } = id;
        public string? Name { get; } = name;
        public List<long> Dt { get; } = [];
        public List<string> Fragments { get; } = [];
    }

    private readonly List<object> _entries = []; // RawStreamRecord or MutableRun

    public TimedStreamChunk Push(TimedStreamChunk timed)
    {
        var lastRun = _entries.Count > 0 ? _entries[^1] as MutableRun : null;

        switch (timed.Chunk)
        {
            case TextDeltaChunk td:
                AppendDelta("text-chunks", timed.Time, td.Index, td.Text, lastRun);
                break;

            case ReasoningDeltaChunk rd:
                AppendDelta("reasoning-chunks", timed.Time, rd.Index, rd.Text, lastRun);
                break;

            case ToolCallDeltaChunk tcd when !string.IsNullOrEmpty(tcd.Id):
                if (lastRun is { Kind: "tool-call-chunks" }
                    && lastRun.Index == tcd.Index
                    && lastRun.Id == tcd.Id
                    && lastRun.Name == tcd.Name)
                {
                    lastRun.Dt.Add(timed.Time - lastRun.LastTime);
                    lastRun.Fragments.Add(tcd.ArgumentsDelta);
                    lastRun.LastTime = timed.Time;
                }
                else
                {
                    var run = new MutableRun("tool-call-chunks", timed.Time, tcd.Index, tcd.Id, tcd.Name);
                    run.Fragments.Add(tcd.ArgumentsDelta);
                    _entries.Add(run);
                }
                break;

            default:
                _entries.Add(new RawStreamRecord(timed.Time, timed.Chunk));
                break;
        }

        return timed;
    }

    public IReadOnlyList<AssistantStreamRecord> Snapshot()
    {
        var result = new List<AssistantStreamRecord>(_entries.Count);
        foreach (var entry in _entries)
        {
            result.Add(entry switch
            {
                RawStreamRecord raw => raw,
                MutableRun { Kind: "text-chunks" } r => new TextChunksRecord(r.Time0, r.Index, [.. r.Dt], [.. r.Fragments]),
                MutableRun { Kind: "reasoning-chunks" } r => new ReasoningChunksRecord(r.Time0, r.Index, [.. r.Dt], [.. r.Fragments]),
                MutableRun { Kind: "tool-call-chunks" } r => new ToolCallChunksRecord(r.Time0, r.Index, [.. r.Dt], r.Id!, r.Name, [.. r.Fragments]),
                _ => throw new InvalidOperationException("Unexpected stream entry.")
            });
        }
        return result;
    }

    private void AppendDelta(string kind, long time, int index, string text, MutableRun? lastRun)
    {
        if (lastRun is not null && lastRun.Kind == kind && lastRun.Index == index)
        {
            lastRun.Dt.Add(time - lastRun.LastTime);
            lastRun.Fragments.Add(text);
            lastRun.LastTime = time;
        }
        else
        {
            var run = new MutableRun(kind, time, index);
            run.Fragments.Add(text);
            _entries.Add(run);
        }
    }

    public static BlockAssembler Assemble(IReadOnlyList<AssistantStreamRecord> stream, BlockAssembler? assembler = null)
    {
        assembler ??= new BlockAssembler();
        foreach (var rec in stream)
        {
            switch (rec)
            {
                case RawStreamRecord r: assembler.Push(r.Chunk); break;
                case TextChunksRecord t: assembler.Push(new TextDeltaChunk(t.Index, string.Concat(t.Texts))); break;
                case ReasoningChunksRecord r: assembler.Push(new ReasoningDeltaChunk(r.Index, string.Concat(r.Texts))); break;
                case ToolCallChunksRecord tc: assembler.Push(new ToolCallDeltaChunk(tc.Index, tc.Id, tc.Name, string.Concat(tc.Args))); break;
            }
        }
        return assembler;
    }

    public static IReadOnlyList<TimedStreamChunk> Expand(IReadOnlyList<AssistantStreamRecord> stream)
    {
        var expanded = new List<TimedStreamChunk>();
        foreach (var rec in stream)
        {
            switch (rec)
            {
                case RawStreamRecord r:
                    expanded.Add(new TimedStreamChunk(r.Time, r.Chunk));
                    break;

                case TextChunksRecord t:
                    ExpandRun(t.Time0, t.Dt, t.Texts, (time, txt) => expanded.Add(new(time, new TextDeltaChunk(t.Index, txt))));
                    break;

                case ReasoningChunksRecord r:
                    ExpandRun(r.Time0, r.Dt, r.Texts, (time, txt) => expanded.Add(new(time, new ReasoningDeltaChunk(r.Index, txt))));
                    break;

                case ToolCallChunksRecord tc:
                    ExpandRun(tc.Time0, tc.Dt, tc.Args, (time, arg) => expanded.Add(new(time, new ToolCallDeltaChunk(tc.Index, tc.Id, tc.Name, arg))));
                    break;
            }
        }
        return expanded;
    }

    private static void ExpandRun(long time0, IReadOnlyList<long> dt, IReadOnlyList<string> items, Action<long, string> emit)
    {
        if (items.Count == 0 || dt.Count != items.Count - 1)
            throw new FormatException("Malformed compact AssistantStreamRecord: dt length must equal items.Count - 1.");

        var t = time0;
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) t += dt[i - 1];
            emit(t, items[i]);
        }
    }
}
