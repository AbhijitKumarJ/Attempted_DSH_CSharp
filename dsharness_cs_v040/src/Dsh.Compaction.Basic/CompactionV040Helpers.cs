using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public sealed record AnsweredRoute(string Provider, string Model);

/// <summary>
/// Tracks the provider/model route of the latest assistant message.
/// Ported from <c>@deepseek-ai/dsh-compaction-basic/answered-route</c>.
/// </summary>
public static class AnsweredRouteProjection
{
    public static AnsweredRoute? Apply(AnsweredRoute? state, SessionEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (ev.Data.ValueKind != JsonValueKind.Object)
            return state;

        if (string.Equals(ev.Type, "model/selection", StringComparison.Ordinal))
        {
            if (ev.Data.TryGetProperty("provider", out var sp) && sp.ValueKind == JsonValueKind.String
                && ev.Data.TryGetProperty("model", out var sm) && sm.ValueKind == JsonValueKind.String)
            {
                var p = sp.GetString()!;
                var m = sm.GetString()!;
                if (p.Length > 0 && m.Length > 0)
                    return state is not null && state.Provider == p && state.Model == m ? state : new AnsweredRoute(p, m);
            }
            return state;
        }

        if (!string.Equals(ev.Type, SessionEventTypes.AssistantMessage, StringComparison.Ordinal))
            return state;
        if (!ev.Data.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return state;
        if (!msg.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
            return state;
        if (!source.TryGetProperty("provider", out var pEl) || pEl.ValueKind != JsonValueKind.String)
            return state;
        if (!source.TryGetProperty("model", out var mEl) || mEl.ValueKind != JsonValueKind.String)
            return state;

        var provider = pEl.GetString()!;
        var model = mEl.GetString()!;
        return state is not null && state.Provider == provider && state.Model == model
            ? state
            : new AnsweredRoute(provider, model);
    }
}

/// <summary>
/// Summary-request output cap and input-budget calculations ported from
/// <c>@deepseek-ai/dsh-compaction-basic/output-cap</c>.
/// </summary>
public static class CompactionOutputCap
{
    public const int MarginTokens = 32_768;
    public const int MarginRoomShare = 4;

    public static int FittedOutputCap(int maxTokens, int contextWindow, int inputTokens)
    {
        var room = contextWindow - inputTokens;
        var margin = Math.Min(MarginTokens, (double)room / MarginRoomShare);
        return Math.Min(maxTokens, (int)Math.Floor(room - margin));
    }

    public static int InputBudget(int minSummaryTokens, int contextWindow)
    {
        var room = minSummaryTokens <= MarginTokens * (MarginRoomShare - 1)
            ? (int)Math.Ceiling((double)minSummaryTokens * MarginRoomShare / (MarginRoomShare - 1))
            : minSummaryTokens + MarginTokens;
        return contextWindow - room;
    }
}

/// <summary>
/// Thrown when a summary request's input leaves less than <c>minSummaryTokens</c> of output room.
/// Ported from <c>@deepseek-ai/dsh-compaction-basic/summarizer</c>.
/// </summary>
public sealed class SummaryTooLargeException(string message, int inputBudgetTokens)
    : HarnessException(message, "COMPACTION_SUMMARY_TOO_LARGE")
{
    public int InputBudgetTokens { get; } = inputBudgetTokens;
}

/// <summary>
/// Classifies compaction summary failures so input-size/image-offload errors skip fallback model retries.
/// </summary>
public static class CompactionSummaryErrors
{
    public static bool IsSummarySizeFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error is SummaryTooLargeException
               || (error is LlmException llm && string.Equals(llm.Failure.Code, LlmFailureCodes.ContextWindowExceeded, StringComparison.Ordinal));
    }

    public static bool IsSummaryInputFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return IsSummarySizeFailure(error)
               || (error is LlmException llm && string.Equals(llm.Failure.Code, LlmFailureCodes.ImageOffloadRequired, StringComparison.Ordinal));
    }
}
