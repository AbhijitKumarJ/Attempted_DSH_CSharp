using System.Globalization;
using System.Text;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public sealed record RecentToolResultLimits(int ThresholdChars, int HeadChars, int TailChars);

/// <summary>
/// Renders recent dialogue and tool steps as compact text inside a compaction checkpoint.
/// Ported from <c>@deepseek-ai/dsh-compaction-basic/recent-messages</c>.
/// </summary>
public static class RecentMessagesFormatter
{
    private static readonly HashSet<string> DialogueSourceKinds = new(StringComparer.Ordinal)
    {
        "user",
        "user-question-reply",
        "im",
        "agent-message",
        "team-message",
        "goal",
        "goal-round",
        "schedule",
        "webhook",
    };

    public static string? Format(
        IReadOnlyList<Message> messages,
        int budgetTokens,
        Func<Message, int> price,
        RecentToolResultLimits limits,
        bool includeFailedToolCalls = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(limits);

        var kept = new List<string>();
        var results = new Dictionary<string, ToolResultMessage>(StringComparer.Ordinal);
        var usedTokens = 0;

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg is ToolResultMessage tr)
            {
                results[tr.Source.CallId] = tr;
                continue;
            }

            var entries = ExtractEntries(msg, limits, results, includeFailedToolCalls);
            if (msg is AssistantMessage)
                results.Clear();
            if (entries.Count == 0)
                continue;

            var recorded = string.Join('\n', entries);
            var probe = new UserMessage("recent", [new TextBlock(recorded)], new UserMessageSource("user"));
            usedTokens += price(probe);
            if (usedTokens > budgetTokens)
                break;
            kept.Add(recorded);
        }

        if (kept.Count == 0)
            return null;

        kept.Reverse();
        return string.Join("\n\n", kept);
    }

    private static List<string> ExtractEntries(
        Message message,
        RecentToolResultLimits limits,
        IReadOnlyDictionary<string, ToolResultMessage> results,
        bool includeFailedToolCalls)
    {
        var entries = new List<string>();
        switch (message)
        {
            case UserMessage user:
                if (!DialogueSourceKinds.Contains(user.Source.Kind))
                    return entries;
                var userText = RenderContent(user.Content);
                if (userText.Length > 0)
                    entries.Add($"[User] {userText}");
                return entries;

            case AssistantMessage assistant:
                var assistantText = string.Join('\n', assistant.Content.OfType<TextBlock>().Select(t => t.Text)).Trim();
                if (assistantText.Length > 0)
                    entries.Add($"[Assistant] {assistantText}");
                foreach (var call in assistant.Content.OfType<ToolCallBlock>())
                {
                    results.TryGetValue(call.Id, out var res);
                    var failed = res?.IsError == true;
                    if (failed && !includeFailedToolCalls)
                        continue;

                    entries.Add($"[Tool call] {call.Name}({CutMiddle(call.ArgumentsJson, limits)})");
                    if (res is not null)
                    {
                        var label = failed ? "[Tool error]" : "[Tool result]";
                        var body = CutMiddle(RenderContent(res.Content), limits);
                        entries.Add($"{label} {body}".TrimEnd());
                    }
                }
                return entries;

            default:
                return entries;
        }
    }

    private static string RenderContent(IReadOnlyList<ContentBlock> blocks)
    {
        var parts = new List<string>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text:
                    parts.Add(text.Text);
                    break;
                case ImageBlock:
                    parts.Add("[image]");
                    break;
            }
        }
        return string.Join('\n', parts).Trim();
    }

    private static string CutMiddle(string text, RecentToolResultLimits limits)
    {
        if (text.Length <= limits.ThresholdChars)
            return text;

        var elements = StringInfo.GetTextElementEnumerator(text);
        var list = new List<string>();
        while (elements.MoveNext())
            list.Add(elements.GetTextElement());

        if (list.Count <= limits.ThresholdChars)
            return text;

        var omitted = list.Count - limits.HeadChars - limits.TailChars;
        if (omitted <= 0)
            return text;

        var head = string.Concat(list.Take(limits.HeadChars));
        var tail = string.Concat(list.Skip(list.Count - limits.TailChars));
        return $"{head}\n[... {omitted} characters omitted ...]\n{tail}";
    }
}
