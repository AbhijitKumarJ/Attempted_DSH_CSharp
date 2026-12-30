using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm.Core;

namespace Dsh.Llm.DeepSeek;

public static class DeepSeekSerializer
{
    public static JsonObject SerializeRequest(GenerateOptions options, int defaultMaxTokens = 8192)
    {
        var systemParts = new List<string>();
        var wireMessages = new JsonArray();

        foreach (var msg in options.Messages)
        {
            if (msg is SystemMessage sm && wireMessages.Count == 0)
            {
                foreach (var b in sm.Content.OfType<TextBlock>())
                    if (!string.IsNullOrEmpty(b.Text)) systemParts.Add(b.Text);
                continue;
            }

            var (role, content) = ConvertMessage(msg);
            if (content.Count == 0) continue;

            // Merge consecutive same-role wire turns (tool_result maps to role="user").
            if (wireMessages.Count > 0
                && wireMessages[^1] is JsonObject prev
                && prev["role"]?.GetValue<string>() == role
                && prev["content"] is JsonArray prevContent)
            {
                foreach (var node in content.ToArray())
                {
                    content.Remove(node);
                    prevContent.Add(node);
                }
            }
            else
            {
                wireMessages.Add((JsonNode)new JsonObject { ["role"] = role, ["content"] = content });
            }
        }

        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["max_tokens"] = options.MaxTokens ?? defaultMaxTokens,
            ["stream"] = true,
            ["messages"] = wireMessages
        };

        if (systemParts.Count > 0)
            body["system"] = string.Join("\n\n", systemParts);

        if (options.Tools is { Count: > 0 })
        {
            var toolArray = new JsonArray();
            foreach (var tool in options.Tools)
            {
                toolArray.Add((JsonNode)new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = JsonNode.Parse(tool.Parameters.GetRawText())
                });
            }
            body["tools"] = toolArray;
        }

        if (options.StopSequences is { Count: > 0 })
        {
            var stops = new JsonArray();
            foreach (var s in options.StopSequences) stops.Add((JsonNode?)JsonValue.Create(s));
            body["stop_sequences"] = stops;
        }

        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
        {
            if (options.ReasoningEffort == "off")
            {
                body["thinking"] = new JsonObject { ["type"] = "disabled" };
            }
            else
            {
                body["thinking"] = new JsonObject { ["type"] = "enabled" };
                body["output_config"] = new JsonObject { ["effort"] = options.ReasoningEffort };
            }
        }

        return body;
    }

    private static (string Role, JsonArray Content) ConvertMessage(Message msg)
    {
        var arr = new JsonArray();
        switch (msg)
        {
            case SystemMessage sm:
                foreach (var t in sm.Content.OfType<TextBlock>())
                    arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"<system-update>\n{t.Text}\n</system-update>" });
                return ("user", arr);

            case UserMessage um:
                foreach (var b in um.Content)
                {
                    if (b is TextBlock tb)
                        arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
                }
                return ("user", arr);

            case ToolResultMessage tr:
                var inner = new JsonArray();
                foreach (var b in tr.Content)
                {
                    if (b is TextBlock tb)
                        inner.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
                }
                var trObj = new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = tr.Source.CallId,
                    ["content"] = inner
                };
                if (tr.IsError) trObj["is_error"] = true;
                arr.Add((JsonNode)trObj);
                return ("user", arr);

            case AssistantMessage am:
                foreach (var b in am.Content)
                {
                    switch (b)
                    {
                        case ReasoningBlock rb:
                            var tObj = new JsonObject { ["type"] = "thinking", ["thinking"] = rb.Text };
                            if (rb.Signature is not null) tObj["signature"] = rb.Signature;
                            arr.Add((JsonNode)tObj);
                            break;
                        case TextBlock tb:
                            arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
                            break;
                        case ToolCallBlock tc:
                            arr.Add((JsonNode)new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = tc.Id,
                                ["name"] = tc.Name,
                                ["input"] = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson)
                            });
                            break;
                    }
                }
                return ("assistant", arr);

            default:
                return ("user", arr);
        }
    }
}
