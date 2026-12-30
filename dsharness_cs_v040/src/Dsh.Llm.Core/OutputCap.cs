namespace Dsh.Llm.Core;

/// <summary>
/// Output-cap fitting inside a model's context window, ported from
/// <c>@deepseek-ai/dsh-llm/output-cap</c>.
/// </summary>
public static class OutputCap
{
    public const int CharsPerToken = 4;
    public const int BlockOverhead = 4;
    public const int RoleOverhead = 4;
    public const int MarginTokens = 32_768;
    public const int MarginRoomShare = 4;
    public const int MinRequestTokens = 1_024;

    public static int Fit(int maxTokens, int contextWindow, int inputTokens)
    {
        var room = contextWindow - inputTokens;
        var margin = Math.Min(MarginTokens, (double)room / MarginRoomShare);
        var fitted = Math.Min(maxTokens, (int)Math.Floor(room - margin));
        return Math.Max(Math.Min(MinRequestTokens, maxTokens), fitted);
    }

    public static int? FitOptional(int? maxTokens, int? contextWindow, int inputTokens) =>
        maxTokens is null || contextWindow is null
            ? maxTokens
            : Fit(maxTokens.Value, contextWindow.Value, inputTokens);
}
