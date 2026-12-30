using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Llm.Generic;

public sealed record AnthropicCompatibleConfig(
    string ProviderName = "anthropic-compatible",
    string BaseUrl = "",
    string ApiKey = "",
    string AnthropicVersion = "2023-06-01",
    int ContextWindow = 200_000,
    int DefaultMaxTokens = 8192,
    int StreamIdleTimeoutMs = 300_000,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null,
    bool SupportsImages = false);

public static class AnthropicCompatibleSerializer
{
    public static JsonObject SerializeRequest(
        GenerateOptions options,
        int defaultMaxTokens = 8192,
        Func<string, byte[]?>? attachmentLoader = null)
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

            var (role, content) = ConvertMessage(msg, attachmentLoader);
            if (content.Count == 0) continue;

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
            if (string.Equals(options.ReasoningEffort, "off", StringComparison.OrdinalIgnoreCase))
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

    private static (string Role, JsonArray Content) ConvertMessage(Message msg, Func<string, byte[]?>? attachmentLoader)
    {
        var arr = new JsonArray();
        switch (msg)
        {
            case SystemMessage sm:
                foreach (var t in sm.Content.OfType<TextBlock>())
                    arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"<system-update>\n{t.Text}\n</system-update>" });
                return ("user", arr);

            case DeveloperMessage dm:
                foreach (var t in dm.Content.OfType<TextBlock>())
                    arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"<system-update>\n{t.Text}\n</system-update>" });
                return ("user", arr);

            case UserMessage um:
                foreach (var block in um.Content)
                {
                    if (block is TextBlock tb)
                    {
                        arr.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
                    }
                    else if (block is ImageBlock img && !img.Offloaded && attachmentLoader?.Invoke(img.AttachmentId) is { Length: > 0 } bytes)
                    {
                        arr.Add((JsonNode)new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = img.MediaType,
                                ["data"] = Convert.ToBase64String(bytes)
                            }
                        });
                    }
                }
                return ("user", arr);

            case ToolResultMessage tr:
                var inner = new JsonArray();
                foreach (var tb in tr.Content.OfType<TextBlock>())
                    inner.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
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

public static class AnthropicCompatibleSseTranslator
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

            using var doc = ParseJson(sse.Data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Malformed("SSE JSON payload must be an object.");

            var eventType = root.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString()
                : sse.EventType;

            if (eventType == "error")
            {
                var errMsg = root.TryGetProperty("error", out var eObj) && eObj.ValueKind == JsonValueKind.Object
                    && eObj.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "Provider stream error"
                    : "Provider stream error";
                var code = GenericAdapterHelpers.ClassifyProviderError(errMsg, null);
                throw new LlmException(new LlmFailure(code, errMsg, Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server));
            }

            if (eventType == "message_start")
            {
                if (started) throw Malformed("Duplicate message_start.");
                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object
                    && msg.TryGetProperty("usage", out var u))
                {
                    UpdateUsage(u, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);
                }
                started = true;
                continue;
            }

            if (eventType is not ("content_block_start" or "content_block_delta" or "content_block_stop" or "message_delta" or "message_stop"))
                continue;

            if (!started) throw Malformed($"Event '{eventType}' preceded message_start.");

            if (eventType == "content_block_start")
            {
                var wireIdx = root.GetProperty("index").GetInt32();
                var cb = root.GetProperty("content_block");
                var cbType = cb.GetProperty("type").GetString() ?? throw Malformed("content_block.type missing");
                var open = cbType switch
                {
                    "text" => new OpenBlock(blocks.Count, "text"),
                    "thinking" => new OpenBlock(blocks.Count, "reasoning"),
                    "tool_use" => new OpenBlock(
                        blocks.Count,
                        "tool-call",
                        cb.GetProperty("id").GetString() ?? throw Malformed("tool_use.id missing"),
                        cb.GetProperty("name").GetString() ?? throw Malformed("tool_use.name missing")),
                    _ => throw Malformed($"Unsupported content_block type '{cbType}'.")
                };

                blocks[wireIdx] = open;
                yield return new BlockStartChunk(open.Index, open.Kind);

                if (open.Kind == "text" && cb.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String && txt.GetString() is { Length: > 0 } t)
                {
                    open.Text.Append(t);
                    yield return new TextDeltaChunk(open.Index, t);
                }
                else if (open.Kind == "reasoning" && cb.TryGetProperty("thinking", out var th) && th.ValueKind == JsonValueKind.String && th.GetString() is { Length: > 0 } r)
                {
                    open.Text.Append(r);
                    yield return new ReasoningDeltaChunk(open.Index, r);
                }
                else if (open.Kind == "tool-call")
                {
                    yield return new ToolCallDeltaChunk(open.Index, open.ToolId!, open.ToolName, string.Empty);
                }
            }
            else if (eventType == "content_block_delta")
            {
                var wireIdx = root.GetProperty("index").GetInt32();
                if (!blocks.TryGetValue(wireIdx, out var open) || open.Closed)
                    throw Malformed("content_block_delta without open block.");

                var delta = root.GetProperty("delta");
                var dType = delta.GetProperty("type").GetString();
                if (dType == "text_delta")
                {
                    var td = delta.GetProperty("text").GetString() ?? string.Empty;
                    open.Text.Append(td);
                    yield return new TextDeltaChunk(open.Index, td);
                }
                else if (dType == "thinking_delta")
                {
                    var rd = delta.GetProperty("thinking").GetString() ?? string.Empty;
                    open.Text.Append(rd);
                    yield return new ReasoningDeltaChunk(open.Index, rd);
                }
                else if (dType == "signature_delta")
                {
                    open.Signature.Append(delta.GetProperty("signature").GetString() ?? string.Empty);
                }
                else if (dType == "input_json_delta")
                {
                    var pj = delta.GetProperty("partial_json").GetString() ?? string.Empty;
                    open.Json.Append(pj);
                    yield return new ToolCallDeltaChunk(open.Index, open.ToolId!, null, pj);
                }
            }
            else if (eventType == "content_block_stop")
            {
                var wireIdx = root.GetProperty("index").GetInt32();
                if (!blocks.TryGetValue(wireIdx, out var open) || open.Closed)
                    throw Malformed("content_block_stop without open block.");

                open.Closed = true;
                ContentBlock closed = open.Kind switch
                {
                    "text" => new TextBlock(open.Text.ToString()),
                    "reasoning" => new ReasoningBlock(open.Text.ToString(), open.Signature.Length > 0 ? open.Signature.ToString() : null),
                    "tool-call" => new ToolCallBlock(open.ToolId!, open.NameOrEmpty(), open.Json.Length == 0 ? "{}" : open.Json.ToString()),
                    _ => throw Malformed("Unknown block kind.")
                };
                yield return new BlockEndChunk(open.Index, closed);
            }
            else if (eventType == "message_delta")
            {
                if (root.TryGetProperty("usage", out var u))
                    UpdateUsage(u, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);

                if (root.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object
                    && d.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
                {
                    var stopStr = sr.GetString();
                    if (stopStr == "refusal")
                    {
                        refusalError = new LlmException(new LlmFailure(LlmFailureCodes.ContentRefused, "Model refused the request."));
                    }
                    else
                    {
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
                if (finishReason is null || blocks.Values.Any(static b => !b.Closed))
                    throw Malformed("message_stop arrived without settled blocks and stop_reason.");

                yield return new UsageChunk(usage);
                yield return new FinishChunk(finishReason);
                yield break;
            }
        }

        throw new LlmException(new LlmFailure(LlmFailureCodes.StreamClosed, "Anthropic-compatible SSE stream closed before message_stop."));
    }

    private static string NameOrEmpty(this OpenBlock open) => open.ToolName ?? string.Empty;

    private static void UpdateUsage(
        JsonElement u,
        ref int inputTokens,
        ref int outputTokens,
        ref int cacheReadTokens,
        ref int cacheWriteTokens)
    {
        if (u.ValueKind != JsonValueKind.Object) return;
        if (GenericAdapterHelpers.TryReadInt32(u, "input_tokens", out var iv)) inputTokens = iv;
        if (GenericAdapterHelpers.TryReadInt32(u, "output_tokens", out var ov)) outputTokens = ov;
        if (GenericAdapterHelpers.TryReadInt32(u, "cache_read_input_tokens", out var crv)) cacheReadTokens = crv;
        if (GenericAdapterHelpers.TryReadInt32(u, "cache_creation_input_tokens", out var cwv)) cacheWriteTokens = cwv;
    }

    private static JsonDocument ParseJson(string raw)
    {
        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException ex)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.MalformedResponse, $"Invalid JSON in Anthropic SSE frame: {ex.Message}"), ex);
        }
    }

    private static LlmException Malformed(string message) =>
        new(new LlmFailure(LlmFailureCodes.MalformedResponse, message));
}

/// <summary>
/// Vendor-neutral Anthropic Messages API adapter (no DeepSeek headers, explicit BaseUrl required).
/// </summary>
public sealed class AnthropicCompatibleAdapter : ILlmAdapter, IDisposable
{
    private readonly AnthropicCompatibleConfig _config;
    private readonly HttpClient _http;
    private readonly Func<string, byte[]?>? _attachmentLoader;
    private readonly bool _ownsHttp;

    public AnthropicCompatibleAdapter(
        AnthropicCompatibleConfig config,
        HttpClient? httpClient = null,
        Func<string, byte[]?>? attachmentLoader = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _attachmentLoader = attachmentLoader;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttp = true;
        }
    }

    public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default)
    {
        var modalities = new HashSet<string>(StringComparer.Ordinal) { "text" };
        if (_config.SupportsImages) modalities.Add("image");
        return ValueTask.FromResult(new ResolvedModelInfo(
            Model: model,
            ContextWindow: _config.ContextWindow,
            DefaultMaxTokens: _config.DefaultMaxTokens,
            InputModalities: modalities,
            SystemPromptUpdate: SystemPromptUpdateMode.InHistory,
            ToolUpdate: ToolUpdateMode.None,
            SupportedReasoningEfforts: ["off", "low", "high", "max"]));
    }

    public async IAsyncEnumerable<StreamChunk> StreamAsync(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var endpoint = GenericAdapterHelpers.BuildEndpoint(_config.BaseUrl, "/v1/messages");
        var payloadJson = AnthropicCompatibleSerializer.SerializeRequest(options, _config.DefaultMaxTokens, _attachmentLoader).ToJsonString();

        using var watchdogCts = new CancellationTokenSource(_config.StreamIdleTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, watchdogCts.Token);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd(GenericAdapterHelpers.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(_config.ApiKey))
            req.Headers.Add("x-api-key", _config.ApiKey);
        req.Headers.Add("anthropic-version", _config.AnthropicVersion);
        if (_config.ExtraHeaders is { } headers)
        {
            foreach (var (k, v) in headers)
                req.Headers.TryAddWithoutValidation(k, v);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && watchdogCts.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "Anthropic-compatible request timed out waiting for headers.", Retryable: true));
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                var code = GenericAdapterHelpers.ClassifyProviderError(body, status);
                int? retryAfterMs = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalMilliseconds : null;
                throw new LlmException(new LlmFailure(
                    code,
                    $"Anthropic-compatible HTTP {status}: {body}",
                    Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server,
                    HttpStatus: status,
                    RetryAfterMs: retryAfterMs));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            var enumerator = AnthropicCompatibleSseTranslator.TranslateAsync(
                stream,
                pulseWatchdog: () => watchdogCts.CancelAfter(_config.StreamIdleTimeoutMs),
                linkedCts.Token).GetAsyncEnumerator(linkedCts.Token);

            await using (enumerator)
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && watchdogCts.IsCancellationRequested)
                    {
                        throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "Anthropic-compatible SSE stream exceeded idle timeout.", Retryable: true));
                    }

                    if (!moved) break;
                    yield return enumerator.Current;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

public sealed class AnthropicCompatiblePlugin : IPlugin
{
    public string Name => "@dsh/llm-anthropic-compatible";
    public IReadOnlyList<string> Inject => ["llm"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var adapter = new AnthropicCompatibleAdapter(cfg);
        ctx.Get(LlmKeys.Llm).RegisterAdapter([cfg.ProviderName], adapter);
        ctx.Effect(() => adapter.Dispose(), "dispose-anthropic-compatible-adapter");
        return ValueTask.CompletedTask;
    }

    private static AnthropicCompatibleConfig ParseConfig(object? config)
    {
        if (config is AnthropicCompatibleConfig typed) return typed;
        var defaults = new AnthropicCompatibleConfig();
        var map = config as IReadOnlyDictionary<string, object?>;

        var providerName = GenericAdapterHelpers.ReadNonEmptyString(map, "providerName")
            ?? GenericAdapterHelpers.ReadNonEmptyString(map, "provider")
            ?? defaults.ProviderName;
        var apiKeyEnv = GenericAdapterHelpers.ReadNonEmptyString(map, "apiKeyEnv") ?? "ANTHROPIC_API_KEY";
        var apiKey = GenericAdapterHelpers.ReadNonEmptyString(map, "apiKey")
            ?? Environment.GetEnvironmentVariable(apiKeyEnv)
            ?? string.Empty;
        var baseUrlEnv = GenericAdapterHelpers.ReadNonEmptyString(map, "baseUrlEnv") ?? "ANTHROPIC_BASE_URL";
        var baseUrl = GenericAdapterHelpers.ReadNonEmptyString(map, "baseUrl")
            ?? Environment.GetEnvironmentVariable(baseUrlEnv)
            ?? string.Empty;
        var version = GenericAdapterHelpers.ReadNonEmptyString(map, "anthropicVersion") ?? defaults.AnthropicVersion;

        return new AnthropicCompatibleConfig(
            ProviderName: providerName,
            BaseUrl: baseUrl,
            ApiKey: apiKey,
            AnthropicVersion: version,
            ContextWindow: GenericAdapterHelpers.ReadInt(map, "contextWindow") ?? defaults.ContextWindow,
            DefaultMaxTokens: GenericAdapterHelpers.ReadInt(map, "defaultMaxTokens") ?? defaults.DefaultMaxTokens,
            StreamIdleTimeoutMs: GenericAdapterHelpers.ReadInt(map, "streamIdleTimeoutMs") ?? defaults.StreamIdleTimeoutMs,
            ExtraHeaders: GenericAdapterHelpers.ReadHeaders(map, "extraHeaders"),
            SupportsImages: GenericAdapterHelpers.ReadBool(map, "supportsImages") ?? defaults.SupportsImages);
    }
}
