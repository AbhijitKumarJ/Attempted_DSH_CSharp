using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Llm.Generic;

public sealed record OpenAiCompatibleConfig(
    string ProviderName = "openai-compatible",
    string BaseUrl = "",
    string ApiKey = "",
    int ContextWindow = 128_000,
    int DefaultMaxTokens = 8192,
    int StreamIdleTimeoutMs = 300_000,
    bool IncludeStreamUsage = true,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null,
    bool SupportsImages = false);

public static class OpenAiCompatibleSerializer
{
    public static JsonObject SerializeRequest(
        GenerateOptions options,
        int defaultMaxTokens = 8192,
        bool includeStreamUsage = true,
        Func<string, byte[]?>? attachmentLoader = null)
    {
        var messages = new JsonArray();
        foreach (var msg in options.Messages)
        {
            switch (msg)
            {
                case SystemMessage sm:
                    var sysText = string.Join("\n\n", sm.Content.OfType<TextBlock>().Select(b => b.Text).Where(static t => t.Length > 0));
                    if (sysText.Length > 0)
                        messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = sysText });
                    break;

                case DeveloperMessage dm:
                    var devText = string.Join("\n\n", dm.Content.OfType<TextBlock>().Select(b => b.Text).Where(static t => t.Length > 0));
                    if (devText.Length > 0)
                        messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = devText });
                    break;

                case UserMessage um:
                    var hasImages = attachmentLoader is not null && um.Content.OfType<ImageBlock>().Any(static i => !i.Offloaded);
                    if (!hasImages)
                    {
                        var userText = string.Join("\n", um.Content.OfType<TextBlock>().Select(b => b.Text));
                        messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = userText });
                    }
                    else
                    {
                        var parts = new JsonArray();
                        foreach (var block in um.Content)
                        {
                            if (block is TextBlock tb && tb.Text.Length > 0)
                            {
                                parts.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = tb.Text });
                            }
                            else if (block is ImageBlock img && !img.Offloaded && attachmentLoader!(img.AttachmentId) is { Length: > 0 } bytes)
                            {
                                var b64 = Convert.ToBase64String(bytes);
                                parts.Add((JsonNode)new JsonObject
                                {
                                    ["type"] = "image_url",
                                    ["image_url"] = new JsonObject { ["url"] = $"data:{img.MediaType};base64,{b64}" }
                                });
                            }
                        }
                        messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = parts });
                    }
                    break;

                case AssistantMessage am:
                    var textParts = am.Content.OfType<TextBlock>().Select(b => b.Text).ToArray();
                    var reasoningParts = am.Content.OfType<ReasoningBlock>().Select(b => b.Text).ToArray();
                    var toolCalls = am.Content.OfType<ToolCallBlock>().ToArray();

                    var obj = new JsonObject { ["role"] = "assistant" };
                    if (textParts.Length > 0)
                        obj["content"] = string.Concat(textParts);
                    else
                        obj["content"] = null;

                    if (reasoningParts.Length > 0)
                        obj["reasoning_content"] = string.Concat(reasoningParts);

                    if (toolCalls.Length > 0)
                    {
                        var tcArray = new JsonArray();
                        foreach (var tc in toolCalls)
                        {
                            tcArray.Add((JsonNode)new JsonObject
                            {
                                ["id"] = tc.Id,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = tc.Name,
                                    ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                                }
                            });
                        }
                        obj["tool_calls"] = tcArray;
                    }
                    messages.Add((JsonNode)obj);
                    break;

                case ToolResultMessage tr:
                    var resultText = string.Join("\n", tr.Content.OfType<TextBlock>().Select(b => b.Text));
                    messages.Add((JsonNode)new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = tr.Source.CallId,
                        ["content"] = resultText
                    });
                    break;
            }
        }

        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["messages"] = messages,
            ["max_tokens"] = options.MaxTokens ?? defaultMaxTokens,
            ["stream"] = true
        };

        if (includeStreamUsage)
            body["stream_options"] = new JsonObject { ["include_usage"] = true };

        if (options.Tools is { Count: > 0 })
        {
            var toolArray = new JsonArray();
            foreach (var tool in options.Tools)
            {
                toolArray.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.Parameters.GetRawText())
                    }
                });
            }
            body["tools"] = toolArray;
        }

        if (options.StopSequences is { Count: > 0 })
        {
            var stops = new JsonArray();
            foreach (var s in options.StopSequences) stops.Add((JsonNode?)JsonValue.Create(s));
            body["stop"] = stops;
        }

        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort)
            && !string.Equals(options.ReasoningEffort, "off", StringComparison.OrdinalIgnoreCase))
        {
            body["reasoning_effort"] = options.ReasoningEffort;
        }

        return body;
    }
}

public static class OpenAiCompatibleSseTranslator
{
    private sealed class OpenToolBlock(int blockIndex, string id, string name)
    {
        public int BlockIndex { get; } = blockIndex;
        public string Id { get; set; } = id;
        public string Name { get; set; } = name;
        public StringBuilder Arguments { get; } = new();
    }

    public static async IAsyncEnumerable<StreamChunk> TranslateAsync(
        Stream sseStream,
        Action pulseWatchdog,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var nextBlockIndex = 0;
        int? reasoningIndex = null;
        var reasoningBuf = new StringBuilder();
        int? textIndex = null;
        var textBuf = new StringBuilder();
        var toolBlocks = new Dictionary<int, OpenToolBlock>();
        var seenDone = false;
        FinishReason? finishReason = null;
        TokenUsage? usage = null;
        var refused = false;

        var parser = SseParser.Create(sseStream);
        await foreach (var sse in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            pulseWatchdog();
            if (string.IsNullOrWhiteSpace(sse.Data)) continue;
            var payload = sse.Data.Trim();
            if (payload == "[DONE]")
            {
                seenDone = true;
                break;
            }

            using var doc = ParseJson(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Malformed("OpenAI SSE frame must be a JSON object.");

            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind != JsonValueKind.Null)
            {
                var errMsg = errEl.ValueKind == JsonValueKind.Object
                    && errEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "Provider stream error"
                    : errEl.GetRawText();
                var code = GenericAdapterHelpers.ClassifyProviderError(errMsg, null);
                throw new LlmException(new LlmFailure(code, errMsg, Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server));
            }

            if (root.TryGetProperty("usage", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
                usage = ReadUsage(uEl);

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                continue;

            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object)
                throw Malformed("OpenAI SSE choice must be an object.");

            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                // Reasoning delta (OpenAI-compatible extensions: reasoning_content or reasoning)
                string? rd = null;
                if (delta.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
                    rd = rcEl.GetString();
                else if (delta.TryGetProperty("reasoning", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                    rd = rEl.GetString();

                if (!string.IsNullOrEmpty(rd))
                {
                    if (reasoningIndex is null)
                    {
                        reasoningIndex = nextBlockIndex++;
                        yield return new BlockStartChunk(reasoningIndex.Value, "reasoning");
                    }
                    reasoningBuf.Append(rd);
                    yield return new ReasoningDeltaChunk(reasoningIndex.Value, rd);
                }

                if (delta.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                {
                    var text = cEl.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (textIndex is null)
                        {
                            textIndex = nextBlockIndex++;
                            yield return new BlockStartChunk(textIndex.Value, "text");
                        }
                        textBuf.Append(text);
                        yield return new TextDeltaChunk(textIndex.Value, text);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcArray.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object)
                            throw Malformed("OpenAI tool_call delta must be an object.");

                        var wireIdx = GenericAdapterHelpers.TryReadInt32(tc, "index", out var wi) ? wi : 0;
                        var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                        string? name = null;
                        string? argsDelta = null;
                        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            if (fn.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                                name = nEl.GetString();
                            if (fn.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                                argsDelta = aEl.GetString();
                        }

                        if (!toolBlocks.TryGetValue(wireIdx, out var open))
                        {
                            open = new OpenToolBlock(nextBlockIndex++, id ?? $"call_{wireIdx}", name ?? string.Empty);
                            toolBlocks[wireIdx] = open;
                            yield return new BlockStartChunk(open.BlockIndex, "tool-call");
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(id)) open.Id = id;
                            if (!string.IsNullOrEmpty(name)) open.Name += name;
                        }

                        if (!string.IsNullOrEmpty(argsDelta))
                            open.Arguments.Append(argsDelta);

                        yield return new ToolCallDeltaChunk(open.BlockIndex, open.Id, string.IsNullOrEmpty(name) ? null : name, argsDelta ?? string.Empty);
                    }
                }
            }

            if (choice.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
            {
                var fr = frEl.GetString();
                if (string.Equals(fr, "content_filter", StringComparison.Ordinal))
                {
                    refused = true;
                }
                else
                {
                    finishReason = fr switch
                    {
                        "length" => new MaxTokensFinish(),
                        "tool_calls" or "function_call" => new ToolCallsFinish(),
                        _ => new StopFinish()
                    };
                }
            }
        }

        if (refused)
            throw new LlmException(new LlmFailure(LlmFailureCodes.ContentRefused, "Model refused the request (content_filter)."));

        if (!seenDone && finishReason is null)
            throw new LlmException(new LlmFailure(LlmFailureCodes.StreamClosed, "OpenAI-compatible SSE stream closed before completion."));

        if (reasoningIndex is { } ri)
            yield return new BlockEndChunk(ri, new ReasoningBlock(reasoningBuf.ToString()));
        if (textIndex is { } ti)
            yield return new BlockEndChunk(ti, new TextBlock(textBuf.ToString()));
        foreach (var open in toolBlocks.Values.OrderBy(static b => b.BlockIndex))
        {
            var argsJson = open.Arguments.Length == 0 ? "{}" : open.Arguments.ToString();
            yield return new BlockEndChunk(open.BlockIndex, new ToolCallBlock(open.Id, open.Name, argsJson));
        }

        if (usage is not null)
            yield return new UsageChunk(usage);

        yield return new FinishChunk(finishReason ?? new StopFinish());
    }

    private static TokenUsage ReadUsage(JsonElement u)
    {
        var input = GenericAdapterHelpers.TryReadInt32(u, "prompt_tokens", out var pi) ? pi : 0;
        var output = GenericAdapterHelpers.TryReadInt32(u, "completion_tokens", out var ci) ? ci : 0;
        var cached = 0;
        if (u.TryGetProperty("prompt_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object
            && GenericAdapterHelpers.TryReadInt32(d, "cached_tokens", out var cti))
        {
            cached = cti;
        }
        return new TokenUsage(input, output, CacheReadTokens: cached);
    }

    private static JsonDocument ParseJson(string raw)
    {
        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException ex)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.MalformedResponse, $"Invalid JSON in OpenAI SSE frame: {ex.Message}"), ex);
        }
    }

    private static LlmException Malformed(string message) =>
        new(new LlmFailure(LlmFailureCodes.MalformedResponse, message));
}

/// <summary>
/// Vendor-neutral OpenAI Chat Completions API adapter. Requires an explicit BaseUrl (no hardcoded vendor endpoint).
/// </summary>
public sealed class OpenAiCompatibleAdapter : ILlmAdapter, IDisposable
{
    private readonly OpenAiCompatibleConfig _config;
    private readonly HttpClient _http;
    private readonly Func<string, byte[]?>? _attachmentLoader;
    private readonly bool _ownsHttp;

    public OpenAiCompatibleAdapter(
        OpenAiCompatibleConfig config,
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
            SystemPromptUpdate: SystemPromptUpdateMode.ReplaceHead,
            ToolUpdate: ToolUpdateMode.None,
            SupportedReasoningEfforts: ["off", "low", "medium", "high"]));
    }

    public async IAsyncEnumerable<StreamChunk> StreamAsync(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var endpoint = GenericAdapterHelpers.BuildEndpoint(_config.BaseUrl, "/v1/chat/completions");
        var payloadJson = OpenAiCompatibleSerializer
            .SerializeRequest(options, _config.DefaultMaxTokens, _config.IncludeStreamUsage, _attachmentLoader)
            .ToJsonString();

        using var watchdogCts = new CancellationTokenSource(_config.StreamIdleTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, watchdogCts.Token);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd(GenericAdapterHelpers.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(_config.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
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
            throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "OpenAI-compatible request timed out waiting for headers.", Retryable: true));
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
                    $"OpenAI-compatible HTTP {status}: {body}",
                    Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server,
                    HttpStatus: status,
                    RetryAfterMs: retryAfterMs));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            var enumerator = OpenAiCompatibleSseTranslator.TranslateAsync(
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
                        throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "OpenAI-compatible SSE stream exceeded idle timeout.", Retryable: true));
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

public sealed class OpenAiCompatiblePlugin : IPlugin
{
    public string Name => "@dsh/llm-openai-compatible";
    public IReadOnlyList<string> Inject => ["llm"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var adapter = new OpenAiCompatibleAdapter(cfg);
        ctx.Get(LlmKeys.Llm).RegisterAdapter([cfg.ProviderName], adapter);
        ctx.Effect(() => adapter.Dispose(), "dispose-openai-compatible-adapter");
        return ValueTask.CompletedTask;
    }

    private static OpenAiCompatibleConfig ParseConfig(object? config)
    {
        if (config is OpenAiCompatibleConfig typed) return typed;
        var defaults = new OpenAiCompatibleConfig();
        var map = config as IReadOnlyDictionary<string, object?>;

        var providerName = GenericAdapterHelpers.ReadNonEmptyString(map, "providerName")
            ?? GenericAdapterHelpers.ReadNonEmptyString(map, "provider")
            ?? defaults.ProviderName;
        var apiKeyEnv = GenericAdapterHelpers.ReadNonEmptyString(map, "apiKeyEnv") ?? "OPENAI_API_KEY";
        var apiKey = GenericAdapterHelpers.ReadNonEmptyString(map, "apiKey")
            ?? Environment.GetEnvironmentVariable(apiKeyEnv)
            ?? string.Empty;
        var baseUrlEnv = GenericAdapterHelpers.ReadNonEmptyString(map, "baseUrlEnv") ?? "OPENAI_BASE_URL";
        var baseUrl = GenericAdapterHelpers.ReadNonEmptyString(map, "baseUrl")
            ?? Environment.GetEnvironmentVariable(baseUrlEnv)
            ?? string.Empty;

        return new OpenAiCompatibleConfig(
            ProviderName: providerName,
            BaseUrl: baseUrl,
            ApiKey: apiKey,
            ContextWindow: GenericAdapterHelpers.ReadInt(map, "contextWindow") ?? defaults.ContextWindow,
            DefaultMaxTokens: GenericAdapterHelpers.ReadInt(map, "defaultMaxTokens") ?? defaults.DefaultMaxTokens,
            StreamIdleTimeoutMs: GenericAdapterHelpers.ReadInt(map, "streamIdleTimeoutMs") ?? defaults.StreamIdleTimeoutMs,
            IncludeStreamUsage: GenericAdapterHelpers.ReadBool(map, "includeStreamUsage") ?? defaults.IncludeStreamUsage,
            ExtraHeaders: GenericAdapterHelpers.ReadHeaders(map, "extraHeaders"),
            SupportsImages: GenericAdapterHelpers.ReadBool(map, "supportsImages") ?? defaults.SupportsImages);
    }
}
