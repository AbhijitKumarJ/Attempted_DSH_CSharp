using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Subagent.External;

namespace Dsh.Acp.Server.Mcp;

/// <summary>
/// MCP Streamable HTTP (2025-03-26) transport. Redirects are disabled so bearer tokens
/// and declaration headers can never leak to a redirected host.
/// </summary>
public sealed class StreamableHttpMcpTransport : IMcpTransport
{
    private const string McpSessionIdHeader = "Mcp-Session-Id";
    private const string McpProtocolVersionHeader = "MCP-Protocol-Version";

    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    private long _nextId;
    private string? _mcpSessionId;
    private string? _negotiatedProtocolVersion;
    private int _disposed;

    public event Action<string, JsonElement?>? NotificationReceived;

    public StreamableHttpMcpTransport(
        AcpHttpMcpDeclaration declaration,
        HttpMessageHandler? handlerOverride = null,
        TimeSpan? requestTimeout = null)
    {
        _endpoint = declaration.Url;
        _headers = declaration.Headers;

        var handler = handlerOverride ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        _http = new HttpClient(handler, disposeHandler: handlerOverride is null)
        {
            Timeout = requestTimeout ?? TimeSpan.FromSeconds(60)
        };
        _ownsHttpClient = true;
    }

    public void SetNegotiatedProtocolVersion(string protocolVersion) =>
        _negotiatedProtocolVersion = protocolVersion;

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams? parameters,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var id = Interlocked.Increment(ref _nextId);
        JsonElement? paramEl = parameters is null ? null : LosslessJson.SerializeToElement(parameters);
        var payload = Frame(new McpRpcRequest("2.0", id, method, paramEl));

        using var req = BuildPostRequest(payload);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        CaptureSessionId(resp);

        if (!resp.IsSuccessStatusCode)
        {
            var body = await ReadBoundedErrorBodyAsync(resp, ct).ConfigureAwait(false);
            throw new McpProtocolException(
                $"Streamable HTTP MCP '{method}' failed with HTTP {(int)resp.StatusCode} ({resp.StatusCode}){(string.IsNullOrEmpty(body) ? "" : $": {body}")}.");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        JsonElement? matchedResult;

        if (mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            matchedResult = await ReadSseResponseAsync(resp, id, ct).ConfigureAwait(false);
        }
        else
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            matchedResult = ParseJsonRpcBody(text, id);
        }

        if (matchedResult is null)
            throw new McpProtocolException($"Streamable HTTP MCP method '{method}' completed without a response for id {id}.");

        return LosslessJson.Deserialize<TResult>(matchedResult.Value);
    }

    public async ValueTask NotifyAsync<TParams>(string method, TParams? parameters, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        JsonElement? paramEl = parameters is null ? null : LosslessJson.SerializeToElement(parameters);
        var payload = Frame(new McpRpcNotification("2.0", method, paramEl));

        using var req = BuildPostRequest(payload);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        CaptureSessionId(resp);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.Accepted)
        {
            var body = await ReadBoundedErrorBodyAsync(resp, ct).ConfigureAwait(false);
            throw new McpProtocolException($"Streamable HTTP MCP notification '{method}' failed with HTTP {(int)resp.StatusCode}: {body}");
        }
    }

    private static string Frame<T>(T value) =>
        Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value));

    private HttpRequestMessage BuildPostRequest(string jsonBody)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };

        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        foreach (var (k, v) in _headers)
            req.Headers.TryAddWithoutValidation(k, v);

        if (!string.IsNullOrEmpty(_mcpSessionId))
            req.Headers.TryAddWithoutValidation(McpSessionIdHeader, _mcpSessionId);

        if (!string.IsNullOrEmpty(_negotiatedProtocolVersion))
            req.Headers.TryAddWithoutValidation(McpProtocolVersionHeader, _negotiatedProtocolVersion);

        return req;
    }

    private void CaptureSessionId(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues(McpSessionIdHeader, out var values))
        {
            var sid = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
                _mcpSessionId = sid.Trim();
        }
    }

    private async Task<JsonElement?> ReadSseResponseAsync(HttpResponseMessage resp, long expectedId, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var dataBuilder = new StringBuilder();
        JsonElement? matched = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                if (dataBuilder.Length > 0)
                    matched ??= ProcessSseFrame(dataBuilder.ToString(), expectedId);
                break;
            }

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    var found = ProcessSseFrame(dataBuilder.ToString(), expectedId);
                    dataBuilder.Clear();
                    if (found is not null)
                    {
                        matched = found;
                        break;
                    }
                }
                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var slice = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                dataBuilder.Append(slice);
            }
        }

        return matched;
    }

    private JsonElement? ProcessSseFrame(string rawData, long expectedId)
    {
        var trimmed = rawData.Trim();
        if (trimmed.Length == 0) return null;
        return ParseJsonRpcBody(trimmed, expectedId);
    }

    private JsonElement? ParseJsonRpcBody(string json, long expectedId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            JsonElement? matched = null;
            foreach (var item in root.EnumerateArray())
                matched ??= ProcessJsonRpcObject(item, expectedId);
            return matched;
        }

        return root.ValueKind == JsonValueKind.Object
            ? ProcessJsonRpcObject(root, expectedId)
            : null;
    }

    private JsonElement? ProcessJsonRpcObject(JsonElement obj, long expectedId)
    {
        var hasMethod = obj.TryGetProperty("method", out var mProp) && mProp.ValueKind == JsonValueKind.String;
        var hasId = obj.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;

        if (hasMethod)
        {
            if (!hasId)
            {
                JsonElement? p = obj.TryGetProperty("params", out var pr) ? pr.Clone() : null;
                try { NotificationReceived?.Invoke(mProp.GetString()!, p); } catch { }
            }
            return null;
        }

        if (hasId && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var id) && id == expectedId)
        {
            if (obj.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
            {
                var code = errProp.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32000;
                var msg = errProp.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()! : "Streamable HTTP MCP error";
                throw new McpProtocolException($"MCP error ({code}): {msg}", code);
            }

            return obj.TryGetProperty("result", out var resProp) ? resProp.Clone() : null;
        }

        return null;
    }

    private static async Task<string> ReadBoundedErrorBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var raw = DiagnosticSanitizer.Sanitize(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) ?? string.Empty;
            return raw.Length > 512 ? raw[..512] : raw;
        }
        catch { return string.Empty; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (!string.IsNullOrEmpty(_mcpSessionId))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var del = new HttpRequestMessage(HttpMethod.Delete, _endpoint);
                foreach (var (k, v) in _headers)
                    del.Headers.TryAddWithoutValidation(k, v);
                del.Headers.TryAddWithoutValidation(McpSessionIdHeader, _mcpSessionId);
                await _http.SendAsync(del, cts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        if (_ownsHttpClient)
            _http.Dispose();
    }
}
