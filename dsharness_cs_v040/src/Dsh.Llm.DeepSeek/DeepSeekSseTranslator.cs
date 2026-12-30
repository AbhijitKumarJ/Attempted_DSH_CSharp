using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Dsh.Llm.Core;

namespace Dsh.Llm.DeepSeek;

public static class DeepSeekSseTranslator
{
    private sealed class OpenBlock(int index, string kind, string? toolId = null, string? toolName = null)
    {
        public int Index { get; } = index;
        public string Kind { get; } = kind;
        public string? ToolId { get; } = toolId;
        public string? ToolName { get; } = toolName;
        public StringBuilder Text { get; } = new();
        public StringBuilder Json { get; } = new();
        public StringBuilder Signature { get; } = new();
        public bool Closed { get; set; }
    }

    public static async IAsyncEnumerable<StreamChunk> TranslateAsync(
        Stream sseStream,
        Action pulseWatchdog,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var blocks = new Dictionary<int, OpenBlock>();
        var inputTokens = 0;
        var outputTokens = 0;
        var cacheReadTokens = 0;
        var cacheWriteTokens = 0;
        var started = false;
        FinishReason? finishReason = null;
        LlmException? refusalError = null;

        var parser = SseParser.Create(sseStream);
        await foreach (var sse in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            pulseWatchdog();
            if (string.IsNullOrWhiteSpace(sse.Data)) continue;
            if (sse.Data.Trim() == "[DONE]") continue;

            using var doc = ParseFrameJson(sse.Data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Malformed("SSE JSON payload must be an object.");

            var eventType = root.TryGetProperty("type", out var tProp)
                ? RequireString(tProp, "type")
                : sse.EventType;

            if (eventType == "error")
            {
                var errMsg = root.TryGetProperty("error", out var eObj) && eObj.ValueKind == JsonValueKind.Object
                    && eObj.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "Provider stream error"
                    : "Provider stream error";
                var code = ClassifyProviderError(errMsg, statusCode: null);
                throw new LlmException(new LlmFailure(code, errMsg, Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server));
            }

            if (eventType == "message_start")
            {
                if (started) throw Malformed("Duplicate message_start");
                if (root.TryGetProperty("message", out var msg))
                {
                    if (msg.ValueKind != JsonValueKind.Object)
                        throw Malformed("'message' must be an object.");
                    if (msg.TryGetProperty("usage", out var u))
                        UpdateUsage(u, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);
                }
                started = true;
                continue;
            }

            if (eventType is not ("content_block_start" or "content_block_delta" or "content_block_stop" or "message_delta" or "message_stop"))
                continue;

            if (!started) throw Malformed($"Event '{eventType}' preceded message_start");

            if (eventType == "content_block_start")
            {
                var wireIdx = RequireInt32Property(root, "index");
                var cb = RequireObjectProperty(root, "content_block");
                var cbType = RequireStringProperty(cb, "type");
                var localIdx = blocks.Count;

                OpenBlock open = cbType switch
                {
                    "text" => new OpenBlock(localIdx, "text"),
                    "thinking" => new OpenBlock(localIdx, "reasoning"),
                    "tool_use" => new OpenBlock(localIdx, "tool-call",
                        RequireNonEmptyStringProperty(cb, "id"),
                        RequireNonEmptyStringProperty(cb, "name")),
                    _ => throw Malformed($"Unsupported content_block type '{cbType}'")
                };

                blocks[wireIdx] = open;
                yield return new BlockStartChunk(open.Index, open.Kind);

                if (open.Kind == "text" && TryGetOptionalStringProperty(cb, "text", out var txt) && txt.Length > 0)
                {
                    open.Text.Append(txt);
                    yield return new TextDeltaChunk(open.Index, txt);
                }
                else if (open.Kind == "reasoning" && TryGetOptionalStringProperty(cb, "thinking", out var th) && th.Length > 0)
                {
                    open.Text.Append(th);
                    yield return new ReasoningDeltaChunk(open.Index, th);
                }
                else if (open.Kind == "tool-call")
                {
                    yield return new ToolCallDeltaChunk(open.Index, open.ToolId!, open.ToolName, string.Empty);
                }
            }
            else if (eventType == "content_block_delta")
            {
                var wireIdx = RequireInt32Property(root, "index");
                if (!blocks.TryGetValue(wireIdx, out var open) || open.Closed)
                    throw Malformed("content_block_delta without open block");

                var delta = RequireObjectProperty(root, "delta");
                var dType = RequireStringProperty(delta, "type");

                if (dType == "text_delta")
                {
                    var td = RequireStringProperty(delta, "text");
                    open.Text.Append(td);
                    yield return new TextDeltaChunk(open.Index, td);
                }
                else if (dType == "thinking_delta")
                {
                    var rd = RequireStringProperty(delta, "thinking");
                    open.Text.Append(rd);
                    yield return new ReasoningDeltaChunk(open.Index, rd);
                }
                else if (dType == "signature_delta")
                {
                    var sig = RequireStringProperty(delta, "signature");
                    open.Signature.Append(sig);
                }
                else if (dType == "input_json_delta")
                {
                    var pj = RequireStringProperty(delta, "partial_json");
                    open.Json.Append(pj);
                    yield return new ToolCallDeltaChunk(open.Index, open.ToolId!, null, pj);
                }
            }
            else if (eventType == "content_block_stop")
            {
                var wireIdx = RequireInt32Property(root, "index");
                if (!blocks.TryGetValue(wireIdx, out var open) || open.Closed)
                    throw Malformed("content_block_stop without open block");

                open.Closed = true;
                ContentBlock closed = open.Kind switch
                {
                    "text" => new TextBlock(open.Text.ToString()),
                    "reasoning" => new ReasoningBlock(open.Text.ToString(), open.Signature.Length > 0 ? open.Signature.ToString() : null),
                    "tool-call" => new ToolCallBlock(open.ToolId!, open.ToolName!, open.Json.Length == 0 ? "{}" : open.Json.ToString()),
                    _ => throw Malformed("Unknown block kind")
                };
                yield return new BlockEndChunk(open.Index, closed);
            }
            else if (eventType == "message_delta")
            {
                if (root.TryGetProperty("usage", out var u))
                    UpdateUsage(u, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);

                if (root.TryGetProperty("delta", out var d))
                {
                    if (d.ValueKind != JsonValueKind.Object)
                        throw Malformed("'delta' must be an object.");
                    if (d.TryGetProperty("stop_reason", out var sr) && sr.ValueKind != JsonValueKind.Null)
                    {
                        var stopStr = RequireString(sr, "stop_reason");
                        if (stopStr == "refusal")
                            refusalError = new LlmException(new LlmFailure(LlmFailureCodes.ContentRefused, "Model refused the request."));
                        else
                            finishReason = stopStr switch
                            {
                                "max_tokens" => new MaxTokensFinish(),
                                "tool_use" => new ToolCallsFinish(),
                                _ => new StopFinish()
                            };
                    }
                }
            }
            else if (eventType == "message_stop")
            {
                var usage = new TokenUsage(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens);
                if (refusalError is not null)
                {
                    yield return new UsageChunk(usage);
                    throw refusalError;
                }

                if (finishReason is null || blocks.Values.Any(b => !b.Closed))
                    throw Malformed("message_stop arrived without settled blocks and stop_reason");

                if (blocks.Count == 0 && finishReason is StopFinish)
                    throw new LlmException(new LlmFailure(LlmFailureCodes.EmptyResponse, "DeepSeek Messages returned no content.", Retryable: true));

                // Validate tool JSON unless truncated by max_tokens (where BlockAssembler prunes it).
                if (finishReason is not MaxTokensFinish)
                {
                    foreach (var b in blocks.Values.Where(x => x.Kind == "tool-call"))
                        ValidateToolJson(b.Json.Length == 0 ? "{}" : b.Json.ToString(), b.ToolName);
                }

                yield return new UsageChunk(usage);
                yield return new FinishChunk(finishReason);
                yield break;
            }
        }

        throw new LlmException(new LlmFailure(LlmFailureCodes.StreamClosed, "SSE stream ended before message_stop.", Retryable: true));
    }

    public static string ClassifyProviderError(string message, int? statusCode)
    {
        if (message.Contains("context", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("exceed", StringComparison.OrdinalIgnoreCase) || message.Contains("too long", StringComparison.OrdinalIgnoreCase)))
            return LlmFailureCodes.ContextWindowExceeded;

        return statusCode switch
        {
            401 or 403 => LlmFailureCodes.Auth,
            402 => LlmFailureCodes.Quota,
            429 => LlmFailureCodes.RateLimit,
            >= 500 => LlmFailureCodes.Server,
            400 => LlmFailureCodes.InvalidRequest,
            _ => LlmFailureCodes.Transport
        };
    }

    private static JsonDocument ParseFrameJson(string data)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.MalformedResponse, "Invalid JSON in SSE frame"), ex);
        }
    }

    private static void ValidateToolJson(string json, string? toolName)
    {
        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.MalformedResponse, $"Tool '{toolName}' input is invalid JSON."), ex);
        }
    }

    private static void UpdateUsage(JsonElement u, ref int input, ref int output, ref int cacheRead, ref int cacheWrite)
    {
        if (u.ValueKind != JsonValueKind.Object)
            throw Malformed("'usage' must be an object.");
        if (TryGetOptionalInt32Property(u, "input_tokens", out var i)) input = i;
        if (TryGetOptionalInt32Property(u, "output_tokens", out var o)) output = o;
        if (TryGetOptionalInt32Property(u, "cache_read_input_tokens", out var cr)) cacheRead = cr;
        else if (TryGetOptionalInt32Property(u, "prompt_cache_hit_tokens", out var pch)) cacheRead = pch;
        if (TryGetOptionalInt32Property(u, "cache_creation_input_tokens", out var cw)) cacheWrite = cw;
    }

    private static string RequireString(JsonElement elem, string field)
    {
        if (elem.ValueKind != JsonValueKind.String)
            throw Malformed($"Field '{field}' must be a string.");
        return elem.GetString()!;
    }

    private static string RequireStringProperty(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop))
            throw Malformed($"Missing required string property '{propName}'.");
        return RequireString(prop, propName);
    }

    private static string RequireNonEmptyStringProperty(JsonElement obj, string propName)
    {
        var value = RequireStringProperty(obj, propName);
        if (string.IsNullOrEmpty(value))
            throw Malformed($"Property '{propName}' must be a non-empty string.");
        return value;
    }

    private static bool TryGetOptionalStringProperty(JsonElement obj, string propName, out string value)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            value = string.Empty;
            return false;
        }
        value = RequireString(prop, propName);
        return true;
    }

    private static int RequireInt32Property(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop))
            throw Malformed($"Missing required integer property '{propName}'.");
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var val))
            throw Malformed($"Property '{propName}' must be a 32-bit integer.");
        return val;
    }

    private static bool TryGetOptionalInt32Property(JsonElement obj, string propName, out int value)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            value = 0;
            return false;
        }
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out value))
            throw Malformed($"Property '{propName}' must be a 32-bit integer.");
        return true;
    }

    private static JsonElement RequireObjectProperty(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Object)
            throw Malformed($"Missing or non-object property '{propName}'.");
        return prop;
    }

    private static LlmException Malformed(string reason) =>
        new(new LlmFailure(LlmFailureCodes.MalformedResponse, reason));
}
