using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Dsh.Llm.Core;
using Dsh.Llm.Generic;
using Xunit;

namespace Dsh.Llm.Generic.Tests;

public sealed class GenericProviderE2ETests : IDisposable
{
    private readonly string _tempDir;

    public GenericProviderE2ETests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-generic-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ImageBlocks_SerializeBase64_WhenSupportsImagesEnabled()
    {
        byte[] samplePng = [137, 80, 78, 71];
        var b64 = Convert.ToBase64String(samplePng);
        var opts = new GenerateOptions(
            Provider: "generic",
            Model: "vision-model",
            Messages: [new UserMessage("u1", [new TextBlock("describe"), new ImageBlock("att-1", "image/png")], new UserMessageSource("user"))]);

        var openAiBody = OpenAiCompatibleSerializer.SerializeRequest(opts, attachmentLoader: id => id == "att-1" ? samplePng : null).ToJsonString();
        Assert.Contains($"data:image/png;base64,{b64}", openAiBody);

        var anthropicBody = AnthropicCompatibleSerializer.SerializeRequest(opts, attachmentLoader: id => id == "att-1" ? samplePng : null).ToJsonString();
        Assert.Contains("\"type\":\"image\"", anthropicBody);
        Assert.Contains($"\"data\":\"{b64}\"", anthropicBody);

        using var oa = new OpenAiCompatibleAdapter(new OpenAiCompatibleConfig(SupportsImages: true));
        Assert.True((await oa.ResolveModelAsync("openai", "m")).SupportsImages);

        using var an = new AnthropicCompatibleAdapter(new AnthropicCompatibleConfig(SupportsImages: true));
        Assert.True((await an.ResolveModelAsync("anthropic", "m")).SupportsImages);
    }

    [Fact]
    public async Task NativeAot_UnconfiguredSdk_FailsLoudlyWithActionableProviderMessage()
    {
        var bin = FindAotBinary();
        var dshHome = Path.Combine(_tempDir, "home-unconfigured");
        var ws = Path.Combine(_tempDir, "ws-unconfigured");
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(ws);

        using var proc = StartDsh(bin, ["--profile", "sdk"], dshHome, ws, new Dictionary<string, string?>());
        await SendJsonLineAsync(proc, """{"jsonrpc":"2.0","id":"1","method":"initialize","params":{"cwd":"%WS%","provider":"deepseek-official","model":"m1"}}""".Replace("%WS%", ws.Replace("\\", "\\\\")));

        var respLine = await ReadResponseForIdAsync(proc, "1");
        Assert.Contains("error", respLine);
        Assert.Contains("--provider", respLine);

        proc.StandardInput.Close();
        await proc.WaitForExitAsync(new CancellationTokenSource(5000).Token);
    }

    [Fact]
    public async Task NativeAot_OpenAiProvider_CompletesToolCallRoundTrip_ViaMockHttp()
    {
        var bin = FindAotBinary();
        var dshHome = Path.Combine(_tempDir, "home-oa");
        var ws = Path.Combine(_tempDir, "ws-oa");
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "hello.txt"), "OPENAI_E2E_OK");

        var step = 0;
        var seenAuth = string.Empty;
        await using var mock = new MockSseServer((req, body) =>
        {
            seenAuth = req.Headers["Authorization"] ?? string.Empty;
            var cur = Interlocked.Increment(ref step);
            if (cur == 1)
            {
                return """
                    data: {"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"checking file"},"finish_reason":null}]}

                    data: {"id":"c1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_oa_1","type":"function","function":{"name":"read","arguments":"{\"path\":\"hello.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                    data: {"id":"c1","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5}}

                    data: [DONE]


                    """;
            }
            Assert.Contains("OPENAI_E2E_OK", body);
            return """
                data: {"id":"c2","choices":[{"index":0,"delta":{"content":"Verified OPENAI_E2E_OK"},"finish_reason":"stop"}]}

                data: {"id":"c2","choices":[],"usage":{"prompt_tokens":20,"completion_tokens":4}}

                data: [DONE]


                """;
        });

        var env = new Dictionary<string, string?>
        {
            ["OPENAI_BASE_URL"] = mock.BaseUrl,
            ["OPENAI_API_KEY"] = "sk-local-e2e"
        };
        using var proc = StartDsh(bin, ["--profile", "sdk", "--provider", "openai"], dshHome, ws, env);
        await SendJsonLineAsync(proc, """{"jsonrpc":"2.0","id":"1","method":"initialize","params":{"cwd":"%WS%","provider":"openai","model":"test-model"}}""".Replace("%WS%", ws.Replace("\\", "\\\\")));
        var initResp = await ReadResponseForIdAsync(proc, "1");
        Assert.Contains("\"result\"", initResp);

        await SendJsonLineAsync(proc, """{"jsonrpc":"2.0","id":"2","method":"session/prompt","params":{"sessionId":"oa-e2e","contentBlocks":[{"type":"text","text":"read hello.txt"}]}}""");
        var promptResp = await ReadResponseForIdAsync(proc, "2");
        Assert.Contains("\"result\"", promptResp);
        var turnText = await ReadNotificationsUntilIdleAsync(proc, "oa-e2e");
        Assert.Contains("OPENAI_E2E_OK", turnText);
        Assert.Equal("Bearer sk-local-e2e", seenAuth);

        proc.StandardInput.Close();
        await proc.WaitForExitAsync(new CancellationTokenSource(5000).Token);
    }

    [Fact]
    public async Task NativeAot_AnthropicProvider_CompletesToolCallRoundTrip_WithNoDeepSeekHeaders()
    {
        var bin = FindAotBinary();
        var dshHome = Path.Combine(_tempDir, "home-an");
        var ws = Path.Combine(_tempDir, "ws-an");
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "hello.txt"), "ANTHROPIC_E2E_OK");

        var step = 0;
        var seenDeepSeekHeader = false;
        var seenApiKey = string.Empty;
        await using var mock = new MockSseServer((req, body) =>
        {
            seenApiKey = req.Headers["x-api-key"] ?? string.Empty;
            foreach (string key in req.Headers.Keys)
            {
                if (key.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
                    seenDeepSeekHeader = true;
            }
            var cur = Interlocked.Increment(ref step);
            if (cur == 1)
            {
                return """
                    event: message_start
                    data: {"type":"message_start","message":{"usage":{"input_tokens":8,"output_tokens":0}}}

                    event: content_block_start
                    data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tu_1","name":"read"}}

                    event: content_block_delta
                    data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"hello.txt\"}"}}

                    event: content_block_stop
                    data: {"type":"content_block_stop","index":0}

                    event: message_delta
                    data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":6}}

                    event: message_stop
                    data: {"type":"message_stop"}


                    """;
            }
            Assert.Contains("ANTHROPIC_E2E_OK", body);
            return """
                event: message_start
                data: {"type":"message_start","message":{"usage":{"input_tokens":14,"output_tokens":0}}}

                event: content_block_start
                data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                event: content_block_delta
                data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Verified ANTHROPIC_E2E_OK"}}

                event: content_block_stop
                data: {"type":"content_block_stop","index":0}

                event: message_delta
                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

                event: message_stop
                data: {"type":"message_stop"}


                """;
        });

        var env = new Dictionary<string, string?>
        {
            ["ANTHROPIC_BASE_URL"] = mock.BaseUrl,
            ["ANTHROPIC_API_KEY"] = "ak-local-e2e"
        };
        using var proc = StartDsh(bin, ["--profile", "sdk", "--provider", "anthropic"], dshHome, ws, env);
        await SendJsonLineAsync(proc, """{"jsonrpc":"2.0","id":"1","method":"initialize","params":{"cwd":"%WS%","provider":"anthropic","model":"test-model"}}""".Replace("%WS%", ws.Replace("\\", "\\\\")));
        var initResp = await ReadResponseForIdAsync(proc, "1");
        Assert.Contains("\"result\"", initResp);

        await SendJsonLineAsync(proc, """{"jsonrpc":"2.0","id":"2","method":"session/prompt","params":{"sessionId":"an-e2e","contentBlocks":[{"type":"text","text":"read hello.txt"}]}}""");
        var promptResp = await ReadResponseForIdAsync(proc, "2");
        Assert.Contains("\"result\"", promptResp);
        var turnText = await ReadNotificationsUntilIdleAsync(proc, "an-e2e");
        Assert.Contains("ANTHROPIC_E2E_OK", turnText);
        Assert.Equal("ak-local-e2e", seenApiKey);
        Assert.False(seenDeepSeekHeader);

        proc.StandardInput.Close();
        await proc.WaitForExitAsync(new CancellationTokenSource(5000).Token);
    }

    private static string FindAotBinary()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "artifacts", "aot", OperatingSystem.IsWindows() ? "dsh.exe" : "dsh");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate artifacts/aot/dsh binary.");
    }

    private static Process StartDsh(
        string exe,
        IReadOnlyList<string> args,
        string dshHome,
        string cwd,
        IReadOnlyDictionary<string, string?> extraEnv)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DSH_HOME"] = dshHome;
        psi.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        psi.Environment.Remove("DSH_PROVIDER");
        psi.Environment.Remove("DEEPSEEK_API_KEY");
        psi.Environment.Remove("OPENAI_API_KEY");
        psi.Environment.Remove("ANTHROPIC_API_KEY");
        foreach (var (k, v) in extraEnv)
        {
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        }
        return Process.Start(psi)!;
    }

    private static async Task SendJsonLineAsync(Process proc, string line)
    {
        await proc.StandardInput.WriteLineAsync(line);
        await proc.StandardInput.FlushAsync();
    }

    private static async Task<string> ReadResponseForIdAsync(Process proc, string expectedId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
            if (line is null)
            {
                var err = await proc.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"dsh exited before responding to id={expectedId}. stderr={err}");
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() == expectedId)
                return line;
        }
    }

    private static async Task<string> ReadNotificationsUntilIdleAsync(Process proc, string sessionId)
    {
        var sb = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
            if (line is null)
            {
                var err = await proc.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"dsh exited before session '{sessionId}' went idle. seen={sb} stderr={err}");
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            sb.AppendLine(line);
            if (line.Contains("\"session.status\"", StringComparison.Ordinal)
                && line.Contains(sessionId, StringComparison.Ordinal)
                && line.Contains("\"idle\"", StringComparison.Ordinal))
            {
                return sb.ToString();
            }
        }
    }

    private sealed class MockSseServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public MockSseServer(Func<HttpListenerRequest, string, string> responder)
        {
            var port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }

                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    var sse = responder(ctx.Request, body);
                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.OutputStream.Close();
                }
            });
        }

        private static int GetFreePort()
        {
            using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _listener.Close();
            _cts.Dispose();
        }
    }
}
