using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public enum CompactionTrigger { Pressure, ContextOverflow }

public static class CompactionEventTypes
{
    public const string Start = "compaction/start";
    public const string Summary = "compaction/summary";
    public const string End = "compaction/end";
    public const string Prune = "compaction/prune";
}

public sealed record ShadowedRange(int Start, int End);

// Log-only compaction bracket & shadow-price event payloads (never surface-eligible).
public sealed record CompactionStartData(string CompactionId, int? Turn, string? SourceCommandId = null);

public sealed record CompactionSummaryData(
    string CompactionId,
    IReadOnlyList<ContentBlock> Summary,
    ShadowedRange ShadowedRange,
    IReadOnlyList<int> ShadowedSeqs,
    int ShadowedTokenCount,
    string Provider,
    string Model,
    int? MaxTokens = null,
    TokenUsage? Usage = null,
    IReadOnlyList<ContentBlock>? RawOutput = null,
    bool LlmStreamCall = false,
    string? SourceCommandId = null);

public sealed record CompactionEndData(
    string CompactionId,
    int? Turn,
    string? Error = null,
    string? SourceCommandId = null);

public sealed record CompactionPruneData(
    ShadowedRange ShadowedRange,
    IReadOnlyList<int> ShadowedSeqs,
    int ShadowedTokenCount);

public sealed record CompactionResult(
    string CompactionId,
    int StartSeq,
    int SummarySeq,
    int ReplacementSeq,
    int EndSeq,
    ShadowedRange ShadowedRange,
    IReadOnlyList<int> ShadowedSeqs,
    int ShadowedTokenCount,
    int FramedSummaryTokenCount);

public sealed class ManualCompactionException(string code, string message, Exception? inner = null)
    : HarnessException(message, code, inner);

public static class CompactionCheckpoint
{
    public const string Kind = "compact-checkpoint";

    public static UserMessageSource CreateSource(string compactionId, string? sourceCommandId = null) =>
        new(Kind, sourceCommandId is null ? compactionId : $"{compactionId}:{sourceCommandId}");

    public static bool IsCheckpointSource(UserMessageSource source) =>
        string.Equals(source.Kind, Kind, StringComparison.Ordinal);
}

public sealed record SummaryErrorPayload(
    Dsh.Core.Session.Session Session,
    IReadOnlyList<int> SourceEventSeqs,
    Exception Error,
    CancellationToken CancellationToken);

public interface ICompactionEngine
{
    Task<CompactionResult?> CompactIfNeededAsync(IAgent agent, CompactionTrigger trigger, CancellationToken ct = default);
    Task<CompactionResult?> CompactNowAsync(IAgent agent, string? sourceCommandId = null, CancellationToken ct = default);
    Task<CompactionResult> CompactRegionAsync(int startSeq, int endSeq, IAgent agent, CancellationToken ct = default);
}

public static class CompactionKeys
{
    public static readonly ServiceKey<ICompactionEngine> Compaction = new("compaction");
    public static readonly ServiceKey<TokenMeterService> TokenMeter = new("tokenMeter");
    public static readonly ServiceKey<ToolResultPruner> ToolResultPruner = new("toolResultPruner");

    public static readonly EventKey<SummaryErrorPayload, bool> SummaryError = new("compaction/summary-error");
}
