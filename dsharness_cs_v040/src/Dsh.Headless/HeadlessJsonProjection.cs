using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Headless;

public static class JsonLineBounder
{
    public const int DefaultMaxStringBytes = 8 * 1024;
    public const int MaxLineBytes = 32 * 1024;
    public const int MaxDepth = 64;

    public static string BoundErrorLine(string message, int maxStringBytes = DefaultMaxStringBytes)
    {
        var node = new JsonObject
        {
            ["type"] = "error",
            ["message"] = message
        };
        return BoundObjectLine(node, maxStringBytes);
    }

    public static string BoundObjectLine(JsonObject raw, int maxStringBytes = DefaultMaxStringBytes)
    {
        var truncated = false;
        var bounded = (JsonObject)BoundNode(raw, maxStringBytes, depth: 0, ref truncated)!;
        if (truncated)
            bounded["truncated"] = true;

        var line = bounded.ToJsonString();
        if (Utf8LineByteCount(line) <= MaxLineBytes)
            return line;

        // Tier 2: keep scalar fields, drop structured children, mark truncated.
        var scalarOnly = new JsonObject();
        foreach (var kv in bounded)
        {
            if (kv.Value is null or JsonValue)
                scalarOnly[kv.Key] = kv.Value?.DeepClone();
        }
        scalarOnly["truncated"] = true;

        var scalarLine = scalarOnly.ToJsonString();
        if (Utf8LineByteCount(scalarLine) <= MaxLineBytes)
            return scalarLine;

        // Tier 3: extreme fallback reduces to { type, truncated: true }.
        var typeStr = bounded["type"]?.GetValue<string>() ?? "event";
        var (safeType, _) = TruncateUtf8(typeStr, maxStringBytes);
        return ToJson(new HeadlessJsonTruncatedFallback(safeType, true));
    }

    private static string ToJson<T>(T value) =>
        Encoding.UTF8.GetString(Dsh.Core.Session.LosslessJson.SerializeToUtf8Bytes(value));

    private static JsonNode? BoundNode(JsonNode? node, int maxStringBytes, int depth, ref bool truncated)
    {
        if (node is null) return null;

        if (depth >= MaxDepth)
        {
            truncated = true;
            return JsonValue.Create("[truncated: max depth]");
        }

        switch (node)
        {
            case JsonValue val:
                if (val.TryGetValue<string>(out var s))
                {
                    var (cut, wasCut) = TruncateUtf8(s, maxStringBytes);
                    if (wasCut) truncated = true;
                    return JsonValue.Create(cut);
                }
                return val.DeepClone();

            case JsonArray arr:
                var nextArr = new JsonArray();
                foreach (var item in arr)
                    nextArr.Add(BoundNode(item, maxStringBytes, depth + 1, ref truncated));
                return nextArr;

            case JsonObject obj:
                var nextObj = new JsonObject();
                foreach (var kv in obj)
                {
                    var (safeKey, keyCut) = TruncateUtf8(kv.Key, maxStringBytes);
                    if (keyCut) truncated = true;
                    nextObj[safeKey] = BoundNode(kv.Value, maxStringBytes, depth + 1, ref truncated);
                }
                return nextObj;

            default:
                return node.DeepClone();
        }
    }

    public static (string Value, bool Truncated) TruncateUtf8(string input, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(input) <= maxBytes)
            return (input, false);

        if (maxBytes <= 0)
            return (string.Empty, input.Length > 0);

        var byteCount = 0;
        var charEnd = 0;
        foreach (var rune in input.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (byteCount + runeBytes > maxBytes)
                break;
            byteCount += runeBytes;
            charEnd += rune.Utf16SequenceLength;
        }

        return (input[..charEnd], true);
    }

    private static int Utf8LineByteCount(string line) => Encoding.UTF8.GetByteCount(line) + 1;
}

public sealed class HeadlessJsonProjection : IAsyncDisposable
{
    private readonly IAgent _agent;
    private readonly TextWriter _sink;
    private readonly int _maxStringBytes;
    private readonly List<EffectHandle> _subs = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public HeadlessJsonProjection(
        HarnessContext ctx,
        IAgent agent,
        TextWriter sink,
        string cwd,
        int maxStringBytes = JsonLineBounder.DefaultMaxStringBytes)
    {
        _agent = agent;
        _sink = sink;
        _maxStringBytes = maxStringBytes;

        // Opening session event is written synchronously before subscriptions begin.
        WriteBounded(new JsonObject
        {
            ["type"] = "session",
            ["sessionId"] = agent.Id,
            ["cwd"] = cwd
        });

        _subs.Add(ctx.On(SessionKeys.Event, pair =>
        {
            if (!ReferenceEquals(pair.Session, _agent.Session)) return;
            OnSessionEvent(pair.Event);
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Status, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            WriteBounded(new JsonObject
            {
                ["type"] = "status",
                ["status"] = payload.Status == AgentStatus.Running ? "running" : "idle"
            });
        }, new EventOptions(Global: true)));
    }

    /// <summary>Emits the lossless, uncapped terminal final event.</summary>
    public void Finish(string text, TurnEndReason? reason)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var json = ToJson(new HeadlessJsonFinalEvent(
                Type: "final",
                SessionId: _agent.Id,
                Reason: reason,
                Text: text));
            _sink.Write(json);
            _sink.Write('\n');
        }
    }

    private static string ToJson<T>(T value) =>
        Encoding.UTF8.GetString(Dsh.Core.Session.LosslessJson.SerializeToUtf8Bytes(value));

    private void OnSessionEvent(SessionEvent ev)
    {
        if (ev.Type == SessionEventTypes.AssistantMessage)
        {
            var data = Dsh.Core.Session.LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
            foreach (var block in data.Message.Content)
            {
                switch (block)
                {
                    case ReasoningBlock rb when !string.IsNullOrEmpty(rb.Text):
                        WriteBounded(new JsonObject
                        {
                            ["type"] = "thinking",
                            ["text"] = rb.Text
                        });
                        break;

                    case TextBlock tb when !string.IsNullOrEmpty(tb.Text):
                        WriteBounded(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = tb.Text
                        });
                        break;

                    case ToolCallBlock tc:
                        WriteBounded(new JsonObject
                        {
                            ["type"] = "tool_call",
                            ["callId"] = tc.Id,
                            ["name"] = tc.Name,
                            ["arguments"] = ProjectToolArguments(tc.ArgumentsJson)
                        });
                        break;
                }
            }
        }
        else if (ev.Type == SessionEventTypes.ToolResult)
        {
            ProjectToolResult(ev.Data);
        }
    }

    private void ProjectToolResult(JsonElement data)
    {
        var result = Dsh.Core.Session.LosslessJson.Deserialize<ToolResultEventData>(data);
        var message = result.Message;
        var textParts = message.Content.OfType<TextBlock>().Select(b => b.Text).ToList();

        var obj = new JsonObject
        {
            ["type"] = "tool_result",
            ["callId"] = message.Source.CallId,
            ["isError"] = message.IsError,
            ["output"] = string.Join("\n", textParts)
        };

        if (message.IsError)
        {
            var errObj = new JsonObject
            {
                ["name"] = message.Source.ToolName,
                ["code"] = message.ErrorCode ?? "TOOL_EXECUTION_FAILED"
            };
            if (textParts.Count > 0)
                errObj["reason"] = string.Join("\n", textParts);
            obj["error"] = errObj;
        }

        WriteBounded(obj);
    }

    /// <summary>
    /// Empty tool arguments project as {}. Valid round-trippable JSON parses structurally;
    /// overflowing numbers (e.g. 1e400) or unparseable payloads preserve raw text.
    /// </summary>
    public static JsonNode ProjectToolArguments(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
            return new JsonObject();

        try
        {
            using var doc = JsonDocument.Parse(rawArgs);
            if (!IsRoundTrippableJson(doc.RootElement))
                return JsonValue.Create(rawArgs)!;

            return JsonNode.Parse(rawArgs) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return JsonValue.Create(rawArgs)!;
        }
    }

    private static bool IsRoundTrippableJson(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Number:
                if (!el.TryGetDouble(out var d) || !double.IsFinite(d))
                    return false;
                return true;

            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                    if (!IsRoundTrippableJson(prop.Value)) return false;
                return true;

            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                    if (!IsRoundTrippableJson(item)) return false;
                return true;

            default:
                return true;
        }
    }

    private void WriteBounded(JsonObject node)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _sink.Write(JsonLineBounder.BoundObjectLine(node, _maxStringBytes));
            _sink.Write('\n');
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        for (var i = _subs.Count - 1; i >= 0; i--)
            await _subs[i].DisposeAsync().ConfigureAwait(false);
        _subs.Clear();
    }
}
