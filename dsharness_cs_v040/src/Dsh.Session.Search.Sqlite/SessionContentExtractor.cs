using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Session.Search;

namespace Dsh.Session.Search.Sqlite;

internal sealed record ExtractedDoc(int Seq, long Time, SessionSearchField Field, string Body);

internal static class SessionContentExtractor
{
    public static IEnumerable<ExtractedDoc> Extract(SessionHeader header, IReadOnlyList<SessionEvent> events)
    {
        // Optional title from session metadata if present (gracefully omitted without dsh-session-title).
        foreach (var ev in events)
        {
            if (ev.Data.ValueKind != JsonValueKind.Object)
                continue;

            switch (ev.Type)
            {
                case SessionEventTypes.UserMessage:
                    foreach (var text in ExtractMessageBlocks(ev.Data, "text"))
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.Prompt, text);
                    break;

                case SessionEventTypes.AssistantMessage:
                    foreach (var text in ExtractMessageBlocks(ev.Data, "text"))
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.Response, text);
                    foreach (var thinking in ExtractMessageBlocks(ev.Data, "thinking"))
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.Thinking, thinking);
                    foreach (var reasoning in ExtractMessageBlocks(ev.Data, "reasoning"))
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.Thinking, reasoning);
                    break;

                case SessionEventTypes.ToolCall:
                {
                    var name = ev.Data.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                    var args = ev.Data.TryGetProperty("argumentsJson", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
                    var combined = string.Join(' ', new[] { name, args }.Where(static s => !string.IsNullOrWhiteSpace(s)));
                    if (combined.Length > 0)
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.ToolCall, combined);
                    break;
                }

                case SessionEventTypes.ToolResult:
                    foreach (var text in ExtractMessageBlocks(ev.Data, "text"))
                        yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.ToolResult, text);
                    break;

                case "session/title":
                    if (ev.Data.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        var title = tEl.GetString();
                        if (!string.IsNullOrWhiteSpace(title))
                            yield return new ExtractedDoc(ev.Seq, ev.Time, SessionSearchField.Title, title);
                    }
                    break;
            }
        }
    }

    private static IEnumerable<string> ExtractMessageBlocks(JsonElement data, string blockType)
    {
        if (!data.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            yield break;
        if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
                continue;
            if (!block.TryGetProperty("type", out var typeEl) || typeEl.GetString() != blockType)
                continue;

            var prop = blockType switch
            {
                "thinking" => "thinking",
                "reasoning" => "text",
                _ => "text"
            };
            if (block.TryGetProperty(prop, out var textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                var value = textEl.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    yield return value;
            }
            else if (blockType == "reasoning" && block.TryGetProperty("thinking", out var fallback) && fallback.ValueKind == JsonValueKind.String)
            {
                var value = fallback.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    yield return value;
            }
        }
    }
}
