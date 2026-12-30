using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Xunit;

namespace Dsh.BaseTools.Tests;

/// <summary>
/// End-to-end coverage of the shipped <c>--profile sdk</c> stack: source-generated config dump,
/// live stdio JSON-RPC, confined file tools, and a one-time approval escalation.
/// </summary>
public sealed class SdkProfileEndToEndTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dshHome;
    private readonly string _workspace;
    private readonly string _external;

    public SdkProfileEndToEndTests()
    {
        var repoRoot = FindRepoRoot();
        _tempRoot = Path.Combine(repoRoot, "artifacts", "e2e-tmp", $"dsh-sdk-{Guid.NewGuid():N}");
        _dshHome = Path.Combine(_tempRoot, "dsh-home");
        _workspace = Path.Combine(_tempRoot, "workspace");
        // WritableRoots intentionally includes the platform temp dir, so the "outside" fixture
        // must live outside it to exercise FS_SANDBOX_DENIED.
        _external = Path.Combine(_tempRoot, "external");
        Directory.CreateDirectory(_dshHome);
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_external);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    [Fact]
    public async Task DumpDefaultConfig_SdkProfile_EmitsAllDshBasePlugins()
    {
        var (exitCode, stdout, stderr) = await RunDshCliAsync(
            ["--profile", "sdk", "--dump-default-config"],
            _dshHome,
            _workspace);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr);
        string[] expected =
        [
            "@dsh/sandbox-policy", "@dsh/user-approval", "@dsh/fs-sandbox",
            "@dsh/fs-observation-policy", "@dsh/tool-fs", "@dsh/tool-fs-search",
            "@dsh/tool-bash", "@dsh/token-meter", "@dsh/compaction-basic",
            "@dsh/sdk-app", "sdk-jsonrpc-server"
        ];
        foreach (var plugin in expected)
            Assert.Contains(plugin, stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveSdkProfile_ReadDeniedWriteEscalationEditGlobGrep_AndCleanShutdown()
    {
        var source = Path.Combine(_workspace, "app.cs");
        await File.WriteAllTextAsync(source, "var greeting = \"hello\";\n");
        var outsideFile = Path.Combine(_external, "approved.txt");

        var stepIndex = 0;
        var toolOutputs = new List<string>();
        var approvalRequests = new List<ApprovalRequestParams>();

        await using var mockServer = new MockAnthropicSseServer((requestJson, _) =>
        {
            var idx = Interlocked.Increment(ref stepIndex) - 1;
            var messages = requestJson.GetProperty("messages");
            if (idx > 0)
                toolOutputs.Add(messages[messages.GetArrayLength() - 1].GetRawText());

            return idx switch
            {
                0 => BuildToolUseSse("c-read", "read", new JsonObject { ["path"] = "app.cs" }),
                1 => BuildToolUseSse("c-denied", "write", new JsonObject
                {
                    ["path"] = outsideFile,
                    ["content"] = "blocked"
                }),
                2 => BuildToolUseSse("c-escalate", "write", new JsonObject
                {
                    ["path"] = outsideFile,
                    ["content"] = "approved\n",
                    ["sandboxPermissions"] = "danger-full-access",
                    ["justification"] = "E2E approval check"
                }),
                3 => BuildToolUseSse("c-edit", "edit", new JsonObject
                {
                    ["path"] = "app.cs",
                    ["oldString"] = "hello",
                    ["newString"] = "world"
                }),
                4 => BuildToolUseSse("c-glob", "glob", new JsonObject { ["pattern"] = "**/*.cs" }),
                5 => BuildToolUseSse("c-grep", "grep", new JsonObject { ["pattern"] = "world" }),
                _ => BuildTextSse("sdk profile E2E complete")
            };
        });

        var env = BuildE2eEnvironment(mockServer.BaseUrl);
        var (exe, launchArgs) = ResolveDshCommand(["--profile", "sdk"]);
        var clientOpts = new HarnessClientOptions(
            ExecutablePath: exe,
            LaunchArguments: launchArgs,
            DshHome: _dshHome,
            ProcessCwd: _workspace,
            Environment: env,
            InitializeTimeoutMs: 20_000,
            RequestTimeoutMs: 40_000,
            OnApprovalRequest: (request, _) =>
            {
                approvalRequests.Add(request);
                return Task.FromResult("allowed-once");
            });

        await using var harness = new DeepSeekHarness(new DeepSeekHarnessOptions(
            Cwd: _workspace,
            Provider: "deepseek-official",
            Model: "deepseek-v4-flash",
            ApprovalRequests: true,
            ClientOptions: clientOpts));

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await harness.StartAsync(testCts.Token);

        var result = await harness.Session($"sdk-e2e-{Guid.NewGuid():N}")
            .RunAsync("Exercise read, write escalation, edit, glob and grep.", testCts.Token);

        Assert.NotNull(result.TurnEndReason);
        Assert.True(
            result.TurnEndReason!.Kind == "completed",
            $"Expected completed turn, got '{result.TurnEndReason.Kind}' (code={result.TurnEndReason.Code}, msg={result.TurnEndReason.Message}, requests={mockServer.Requests.Count}).");
        Assert.Equal("sdk profile E2E complete", result.FinalText);
        Assert.Empty(mockServer.Errors);

        Assert.True(toolOutputs.Count >= 6, $"Expected 6 tool results, got {toolOutputs.Count}.");
        Assert.Contains("hello", toolOutputs[0], StringComparison.Ordinal);
        Assert.Contains("FS_SANDBOX_DENIED", toolOutputs[1], StringComparison.Ordinal);

        Assert.Single(approvalRequests);
        Assert.Equal("write", approvalRequests[0].ToolName);
        Assert.Contains("E2E approval check", approvalRequests[0].Reason, StringComparison.Ordinal);
        Assert.Contains("approved", toolOutputs[2], StringComparison.Ordinal);
        Assert.Equal("approved\n", await File.ReadAllTextAsync(outsideFile));

        Assert.Contains("world", await File.ReadAllTextAsync(source), StringComparison.Ordinal);
        Assert.Contains("app.cs", toolOutputs[4], StringComparison.Ordinal);
        Assert.Contains("app.cs", toolOutputs[5], StringComparison.Ordinal);

        // Verify the advertised roster includes the full dsh-base tool set.
        Assert.NotEmpty(mockServer.Requests);
        var toolsProp = mockServer.Requests[0].GetProperty("tools");
        var advertised = Enumerable.Range(0, toolsProp.GetArrayLength())
            .Select(i => toolsProp[i].GetProperty("name").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "read", "write", "edit", "glob", "grep", "read_image" })
            Assert.Contains(name, advertised);

        await harness.CloseAsync();
        Assert.Equal(0, harness.Client.ExitCode);
    }

    private static string FindRepoRoot()
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        while (cursor is not null)
        {
            if (File.Exists(Path.Combine(cursor.FullName, "Dsh.slnx")))
                return cursor.FullName;
            cursor = cursor.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Dsh.slnx from the test assembly.");
    }

    private Dictionary<string, string?> BuildE2eEnvironment(string mockBaseUrl)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v)
            {
                if (k.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase))
                    continue;
                env[k] = v;
            }
        }
        env["NO_PROXY"] = "127.0.0.1,localhost";
        env["DSH_HOME"] = _dshHome;
        env["DSH_PROVIDER"] = "deepseek";
        env["DEEPSEEK_API_KEY"] = "test-api-key";
        env["DEEPSEEK_BASE_URL"] = $"{mockBaseUrl}/anthropic";
        env["DSH_SYSTEM_PROMPT"] = "You are running in an sdk profile E2E test.";
        return env;
    }

    private static (string Executable, IReadOnlyList<string>? LaunchArgs) ResolveDshCommand(
        IReadOnlyList<string> dshArgs)
    {
        var exeName = OperatingSystem.IsWindows() ? "dsh.exe" : "dsh";
        var exePath = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(exePath))
            return (exePath, dshArgs);

        var dllPath = Path.Combine(AppContext.BaseDirectory, "dsh.dll");
        return ("dotnet", ["exec", dllPath, .. dshArgs]);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDshCliAsync(
        IReadOnlyList<string> dshArgs,
        string dshHome,
        string cwd)
    {
        var (exe, launchArgs) = ResolveDshCommand(dshArgs);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in launchArgs ?? []) psi.ArgumentList.Add(arg);
        psi.Environment["DSH_HOME"] = dshHome;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dsh.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await proc.WaitForExitAsync(cts.Token);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static IReadOnlyList<string> BuildToolUseSse(string callId, string toolName, JsonObject args)
    {
        var argsJson = args.ToJsonString();
        return
        [
            FormatSse("message_start", new JsonObject
            {
                ["type"] = "message_start",
                ["message"] = new JsonObject
                {
                    ["usage"] = new JsonObject { ["input_tokens"] = 25, ["output_tokens"] = 1 }
                }
            }),
            FormatSse("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = 0,
                ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = callId, ["name"] = toolName }
            }),
            FormatSse("content_block_delta", new JsonObject
            {
                ["type"] = "content_block_delta",
                ["index"] = 0,
                ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = argsJson }
            }),
            FormatSse("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
            FormatSse("message_delta", new JsonObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject { ["stop_reason"] = "tool_use" },
                ["usage"] = new JsonObject { ["output_tokens"] = 12 }
            }),
            FormatSse("message_stop", new JsonObject { ["type"] = "message_stop" })
        ];
    }

    private static IReadOnlyList<string> BuildTextSse(string text) =>
    [
        FormatSse("message_start", new JsonObject
        {
            ["type"] = "message_start",
            ["message"] = new JsonObject
            {
                ["usage"] = new JsonObject { ["input_tokens"] = 30, ["output_tokens"] = 1 }
            }
        }),
        FormatSse("content_block_start", new JsonObject
        {
            ["type"] = "content_block_start",
            ["index"] = 0,
            ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }
        }),
        FormatSse("content_block_delta", new JsonObject
        {
            ["type"] = "content_block_delta",
            ["index"] = 0,
            ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text }
        }),
        FormatSse("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
        FormatSse("message_delta", new JsonObject
        {
            ["type"] = "message_delta",
            ["delta"] = new JsonObject { ["stop_reason"] = "end_turn" },
            ["usage"] = new JsonObject { ["output_tokens"] = 16 }
        }),
        FormatSse("message_stop", new JsonObject { ["type"] = "message_stop" })
    ];

    private static string FormatSse(string eventName, JsonObject payload) =>
        $"event: {eventName}\ndata: {payload.ToJsonString()}\n\n";

    private sealed class MockAnthropicSseServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly Func<JsonElement, string, IReadOnlyList<string>> _handler;
        private readonly List<JsonElement> _requests = [];
        private readonly List<Exception> _errors = [];
        private readonly Lock _gate = new();

        public string BaseUrl { get; }

        public IReadOnlyList<JsonElement> Requests
        {
            get { lock (_gate) { return [.. _requests]; } }
        }

        public IReadOnlyList<Exception> Errors
        {
            get { lock (_gate) { return [.. _errors]; } }
        }

        public MockAnthropicSseServer(Func<JsonElement, string, IReadOnlyList<string>> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    var (path, bodyBytes) = await ReadHttpRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(bodyBytes);
                    var cloned = doc.RootElement.Clone();
                    lock (_gate) { _requests.Add(cloned); }

                    var sseFrames = _handler(cloned, path);
                    var header = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(header), _cts.Token).ConfigureAwait(false);
                    foreach (var frame in sseFrames)
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(frame), _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    lock (_gate) { _errors.Add(ex); }
                }
            }
        }

        private static async Task<(string Path, byte[] Body)> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var tmp = new byte[4096];
            var headerEnd = -1;

            while (headerEnd < 0)
            {
                var n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                buffer.AddRange(tmp.AsSpan(0, n).ToArray());
                headerEnd = FindHeaderEnd(buffer);
            }

            var headerText = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var requestLineParts = lines[0].Split(' ');
            var path = requestLineParts.Length > 1 ? requestLineParts[1] : "/";

            var contentLength = 0;
            var isChunked = false;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(value, CultureInfo.InvariantCulture);
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    isChunked = true;
            }

            var bodyStart = headerEnd + 4;
            var bodyRemainder = buffer.GetRange(bodyStart, buffer.Count - bodyStart);

            if (!isChunked)
            {
                while (bodyRemainder.Count < contentLength)
                {
                    var n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    bodyRemainder.AddRange(tmp.AsSpan(0, n).ToArray());
                }
                return (path, bodyRemainder.GetRange(0, Math.Min(contentLength, bodyRemainder.Count)).ToArray());
            }

            var chunkedStream = new MemoryStream();
            var idx = 0;
            while (true)
            {
                string sizeLine;
                while (!TryReadLine(bodyRemainder, ref idx, out sizeLine))
                {
                    var n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
                    if (n <= 0) throw new EndOfStreamException();
                    bodyRemainder.AddRange(tmp.AsSpan(0, n).ToArray());
                }

                var semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine[..semi];
                var chunkSize = int.Parse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (chunkSize == 0) break;

                while (bodyRemainder.Count - idx < chunkSize + 2)
                {
                    var n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
                    if (n <= 0) throw new EndOfStreamException();
                    bodyRemainder.AddRange(tmp.AsSpan(0, n).ToArray());
                }

                chunkedStream.Write(bodyRemainder.GetRange(idx, chunkSize).ToArray());
                idx += chunkSize + 2;
            }

            return (path, chunkedStream.ToArray());
        }

        private static int FindHeaderEnd(List<byte> bytes)
        {
            for (var i = 0; i <= bytes.Count - 4; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static bool TryReadLine(List<byte> bytes, ref int idx, out string line)
        {
            for (var i = idx; i <= bytes.Count - 2; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n')
                {
                    line = Encoding.ASCII.GetString(bytes.GetRange(idx, i - idx).ToArray());
                    idx = i + 2;
                    return true;
                }
            }
            line = string.Empty;
            return false;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
