using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Llm.DeepSeek;

public sealed record DeepSeekAdapterConfig(
    string ProviderName = "deepseek",
    string BaseUrl = "https://api.deepseek.com/anthropic",
    string ApiKey = "",
    int ContextWindow = 128_000,
    int DefaultMaxTokens = 8192,
    int StreamIdleTimeoutMs = 300_000);

public sealed class DeepSeekAdapter : ILlmAdapter, IDisposable
{
    private readonly DeepSeekAdapterConfig _config;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public DeepSeekAdapter(DeepSeekAdapterConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            // AllowAutoRedirect = false prevents credential leaks across redirects.
            _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan // Bounded by our per-frame idle watchdog.
            };
            _ownsHttp = true;
        }
    }

    public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
        ValueTask.FromResult(new ResolvedModelInfo(
            Model: model,
            ContextWindow: _config.ContextWindow,
            DefaultMaxTokens: _config.DefaultMaxTokens,
            InputModalities: new HashSet<string>(StringComparer.Ordinal) { "text" },
            SystemPromptUpdate: SystemPromptUpdateMode.InHistory,
            ToolUpdate: ToolUpdateMode.None,
            SupportedReasoningEfforts: ["off", "low", "high", "max"]));

    public async IAsyncEnumerable<StreamChunk> StreamAsync(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var endpoint = $"{_config.BaseUrl.TrimEnd('/')}/v1/messages";
        var payloadJson = DeepSeekSerializer.SerializeRequest(options, _config.DefaultMaxTokens).ToJsonString();

        using var watchdogCts = new CancellationTokenSource(_config.StreamIdleTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, watchdogCts.Token);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };

        req.Headers.UserAgent.ParseAdd("deepseek-harness-dotnet/0.1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(_config.ApiKey))
            req.Headers.Add("x-api-key", _config.ApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        if (!string.IsNullOrEmpty(options.SessionId))
            req.Headers.Add("x-deepseek-harness-session-id", options.SessionId);
        if (options.Purpose == "compaction")
            req.Headers.Add("x-deepseek-harness-compact", "1");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && watchdogCts.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "DeepSeek Messages request timed out waiting for headers.", Retryable: true));
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string body;
                try
                {
                    body = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && watchdogCts.IsCancellationRequested)
                {
                    throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "DeepSeek Messages request timed out reading error body.", Retryable: true));
                }
                var status = (int)response.StatusCode;
                var code = DeepSeekSseTranslator.ClassifyProviderError(body, status);
                int? retryAfterMs = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalMilliseconds : null;
                throw new LlmException(new LlmFailure(
                    code,
                    $"DeepSeek HTTP {status}: {body}",
                    Retryable: code is LlmFailureCodes.RateLimit or LlmFailureCodes.Server,
                    HttpStatus: status,
                    RetryAfterMs: retryAfterMs));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            var enumerator = DeepSeekSseTranslator.TranslateAsync(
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
                        throw new LlmException(new LlmFailure(LlmFailureCodes.Timeout, "DeepSeek SSE stream exceeded idle timeout.", Retryable: true));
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

public sealed class DeepSeekApiKeyPlugin : IPlugin
{
    public string Name => "@dsh/llm-deepseek-api-key";
    public IReadOnlyList<string> Inject => ["llm"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = ParseConfig(config);
        var adapter = new DeepSeekAdapter(cfg);
        IReadOnlyList<string> routes = string.Equals(cfg.ProviderName, "deepseek", StringComparison.Ordinal)
            ? ["deepseek"]
            : [cfg.ProviderName, "deepseek"];

        ctx.Get(LlmKeys.Llm).RegisterAdapter(routes, adapter);
        ctx.Effect(() => adapter.Dispose(), "dispose-deepseek-adapter");
        return ValueTask.CompletedTask;
    }

    private static DeepSeekAdapterConfig ParseConfig(object? config)
    {
        if (config is DeepSeekAdapterConfig typed)
            return typed;

        var defaults = new DeepSeekAdapterConfig();
        var map = config as IReadOnlyDictionary<string, object?>;

        var providerName = ReadNonEmptyString(map, "providerName")
            ?? ReadNonEmptyString(map, "provider")
            ?? defaults.ProviderName;

        var apiKeyEnv = ReadNonEmptyString(map, "apiKeyEnv") ?? "DEEPSEEK_API_KEY";
        var apiKey = ReadNonEmptyString(map, "apiKey")
            ?? Environment.GetEnvironmentVariable(apiKeyEnv)
            ?? string.Empty;

        var baseUrl = ReadNonEmptyString(map, "baseUrl")
            ?? Environment.GetEnvironmentVariable("DEEPSEEK_BASE_URL")
            ?? defaults.BaseUrl;

        var contextWindow = ReadInt(map, "contextWindow")
            ?? ReadInt(map, "defaultContextWindow")
            ?? defaults.ContextWindow;

        var defaultMaxTokens = ReadInt(map, "defaultMaxTokens")
            ?? defaults.DefaultMaxTokens;

        var streamIdleTimeoutMs = ReadInt(map, "streamIdleTimeoutMs")
            ?? defaults.StreamIdleTimeoutMs;

        return new DeepSeekAdapterConfig(
            ProviderName: providerName,
            BaseUrl: baseUrl,
            ApiKey: apiKey,
            ContextWindow: contextWindow,
            DefaultMaxTokens: defaultMaxTokens,
            StreamIdleTimeoutMs: streamIdleTimeoutMs);
    }

    private static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;

    private static int? ReadInt(IReadOnlyDictionary<string, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var raw) && raw is not null
            ? Convert.ToInt32(raw, CultureInfo.InvariantCulture)
            : null;
}
