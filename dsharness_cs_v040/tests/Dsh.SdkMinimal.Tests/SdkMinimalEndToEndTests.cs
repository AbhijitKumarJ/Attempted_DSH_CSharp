using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.SdkMinimal.Tests;

public sealed partial class SdkMinimalEndToEndTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dshHome;
    private readonly string _workspace;

    public SdkMinimalEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"dsh-m5-e2e-{Guid.NewGuid():N}");
        _dshHome = Path.Combine(_tempRoot, "dsh-home");
        _workspace = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_dshHome);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task DumpDefaultConfig_PrintsAll18SdkMinimalPlugins_AndExitsZero()
    {
        var (exitCode, stdout, stderr) = await RunDshCliAsync(
            ["sdk-minimal", "--dump-default-config"],
            _dshHome,
            _workspace);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr);

        string[] expectedPlugins =
        [
            "@dsh/agent",
            "@dsh/llm",
            "@dsh/session",
            "@dsh/session-persistence-jsonl",
            "@dsh/session-checkpoint-policy",
            "@dsh/system-prompt",
            "@dsh/tools",
            "@dsh/tool-executor-native",
            "@dsh/working-directory",
            "@dsh/tool-working-directory",
            "@dsh/tool-shell-persistent",
            "@dsh/tool-bash",
            "@dsh/tool-pwsh",
            "@dsh/tool-read-image",
            "@dsh/agent-loop",
            "sdk-jsonrpc-server",
            "@dsh/sdk-app"
        ];

        foreach (var plugin in expectedPlugins)
            Assert.Contains(plugin, stdout);

        Assert.DoesNotContain("@dsh/llm-deepseek-api-key", stdout);
        Assert.DoesNotContain("providerName: deepseek-official", stdout);
        Assert.Contains("dshHomePath", stdout);
    }

    [Fact]
    public async Task VersionFlags_PrintVersionToStdout_AndExitZero()
    {
        var (standaloneCode, standaloneOut, standaloneErr) = await RunDshCliAsync(
            ["--version"],
            _dshHome,
            _workspace);

        Assert.Equal(0, standaloneCode);
        Assert.Equal(string.Empty, standaloneErr);
        Assert.Equal("dsh 0.1.0", standaloneOut.Trim());

        var (appCode, appOut, appErr) = await RunDshCliAsync(
            ["sdk-minimal", "--", "--version"],
            _dshHome,
            _workspace);

        Assert.Equal(0, appCode);
        Assert.Equal(string.Empty, appErr);
        Assert.Equal("dsh 0.1.0", appOut.Trim());

        var (helpCode, helpOut, helpErr) = await RunDshCliAsync(
            ["sdk-minimal", "--", "--help"],
            _dshHome,
            _workspace);

        Assert.Equal(0, helpCode);
        Assert.Equal(string.Empty, helpErr);
        Assert.Contains("Usage: dsh sdk-minimal", helpOut);
    }

    [Fact]
    public async Task UnknownAppFlag_ExitsNonZero_WritesStderrOnly_LeavesStdoutEmpty()
    {
        var (exitCode, stdout, stderr) = await RunDshCliAsync(
            ["sdk-minimal", "--", "--bogus-flag"],
            _dshHome,
            _workspace);

        Assert.NotEqual(0, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("--bogus-flag", stderr);
    }

    [Fact]
    public async Task Subprocess_JsonRpc_MultiStepTools_ZstdPersistence_Attachments_AndCleanShutdown()
    {
        // 1x1 valid PNG bytes
        byte[] pngBytes =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
            0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82
        ];
        var imagePath = Path.Combine(_workspace, "sample.png");
        await File.WriteAllBytesAsync(imagePath, pngBytes);

        var stepIndex = 0;
        var toolOutputs = new List<string>();
        int? capturedBashPid = null;

        await using var mockServer = new MockAnthropicSseServer((requestJson, _) =>
        {
            var idx = Interlocked.Increment(ref stepIndex) - 1;
            var messages = requestJson.GetProperty("messages");
            var lastMsg = messages[messages.GetArrayLength() - 1];
            var lastText = lastMsg.GetRawText();
            if (idx > 0)
                toolOutputs.Add(lastText);

            return idx switch
            {
                0 => BuildToolUseSse(
                    "call_bash_1",
                    "bash",
                    new JsonObject { ["command"] = "export DSH_TEST_VAR=hello && mkdir -p sub && cd sub && echo \"PID=$$\" && pwd" }),
                1 => BuildToolUseSse(
                    "call_wd_get_1",
                    "get_working_directory",
                    new JsonObject()),
                2 => BuildToolUseSse(
                    "call_bash_2",
                    "bash",
                    new JsonObject { ["command"] = "printf '%s|%s' \"$DSH_TEST_VAR\" \"$(pwd)\"" }),
                3 => BuildToolUseSse(
                    "call_wd_set_1",
                    "change_working_directory",
                    new JsonObject { ["path"] = ".." }),
                4 => BuildToolUseSse(
                    "call_read_img_1",
                    "read_image",
                    new JsonObject { ["path"] = "sample.png" }),
                _ => BuildTextSse("E2E complete: bash, working_directory, and read_image verified.")
            };
        });

        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v)
            {
                if (k.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                env[k] = v;
            }
        }
        env["NO_PROXY"] = "127.0.0.1,localhost";
        env["DSH_HOME"] = _dshHome;
        env["DSH_PROVIDER"] = "deepseek";
        env["DEEPSEEK_API_KEY"] = "test-api-key";
        env["DEEPSEEK_BASE_URL"] = $"{mockServer.BaseUrl}/anthropic";
        env["DSH_SYSTEM_PROMPT"] = "You are running in an E2E test.";

        var (exe, launchArgs) = ResolveDshCommand(["--profile", "sdk-minimal"]);
        var clientOpts = new HarnessClientOptions(
            ExecutablePath: exe,
            LaunchArguments: launchArgs,
            DshHome: _dshHome,
            ProcessCwd: _workspace,
            Environment: env,
            InitializeTimeoutMs: 15_000,
            RequestTimeoutMs: 30_000);

        await using var harness = new DeepSeekHarness(new DeepSeekHarnessOptions(
            Cwd: _workspace,
            Provider: "deepseek-official",
            Model: "deepseek-v4-flash",
            ClientOptions: clientOpts));

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await harness.StartAsync(testCts.Token);

        var sessionId = $"e2e-{Guid.NewGuid():N}";
        var session = harness.Session(sessionId);
        var result = await session.RunAsync("Run bash, working directory tools, and read_image.", testCts.Token);

        Assert.NotNull(result.TurnEndReason);
        Assert.True(
            result.TurnEndReason!.Kind == "completed",
            $"Expected TurnEndReason='completed', got '{result.TurnEndReason.Kind}' (code={result.TurnEndReason.Code}, msg={result.TurnEndReason.Message}, serverRequests={mockServer.Requests.Count}).");
        Assert.Equal("E2E complete: bash, working_directory, and read_image verified.", result.FinalText);

        // Verify tool outputs observed by mock LLM across steps
        Assert.True(toolOutputs.Count >= 5);
        Assert.Contains("PID=", toolOutputs[0]);
        var pidMatch = BashPidRegex().Match(toolOutputs[0]);
        Assert.True(pidMatch.Success, $"Expected PID in bash output: {toolOutputs[0]}");
        capturedBashPid = int.Parse(pidMatch.Groups[1].Value, CultureInfo.InvariantCulture);

        // Step 1 tool_result was get_working_directory -> synced to sub!
        Assert.Contains(Path.Combine(_workspace, "sub"), toolOutputs[1]);
        // Step 2 tool_result was bash -> persisted DSH_TEST_VAR=hello and pwd in sub!
        Assert.Contains($"hello|{Path.Combine(_workspace, "sub")}", toolOutputs[2]);
        // Step 3 tool_result was change_working_directory .. -> back to _workspace
        Assert.Contains(_workspace, toolOutputs[3]);
        // Step 4 tool_result was read_image relative "sample.png" from _workspace!
        Assert.Contains("image/png", toolOutputs[4]);

        // Verify advertised tool roster on first request
        Assert.NotEmpty(mockServer.Requests);
        var toolsProp = mockServer.Requests[0].GetProperty("tools");
        var advertisedTools = Enumerable.Range(0, toolsProp.GetArrayLength())
            .Select(i => toolsProp[i].GetProperty("name").GetString()!)
            .OrderBy(n => n)
            .ToArray();
        var expectedShell = OperatingSystem.IsWindows() ? "pwsh" : "bash";
        Assert.Equal(
            new[] { expectedShell, "change_working_directory", "get_working_directory", "read_image" }.OrderBy(n => n).ToArray(),
            advertisedTools);

        // Verify clean shutdown
        await harness.CloseAsync();

        // Give OS a brief moment to reap child processes if needed and verify zero leaked shell process
        if (capturedBashPid is { } pid)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            var exited = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.HasExited)
                    {
                        exited = true;
                        break;
                    }
                }
                catch (ArgumentException)
                {
                    exited = true;
                    break;
                }
                await Task.Delay(50);
            }
            Assert.True(exited, $"Persistent bash process {pid} leaked after dsh shutdown.");
        }

        // Verify persisted .jsonl.zst file under $DSH_HOME/sessions
        var sessionsDir = Path.Combine(_dshHome, "sessions");
        var zstFiles = Directory.GetFiles(sessionsDir, "*.jsonl.zst", SearchOption.AllDirectories);
        Assert.NotEmpty(zstFiles);

        var verifyRoot = new HarnessContext();
        await verifyRoot.Plugin(new SessionStorePlugin()).AwaitAsync();
        await verifyRoot.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(sessionsDir)).AwaitAsync();
        var persistence = verifyRoot.Get(PersistenceKeys.SessionPersistence);
        await using (var readHandle = await persistence.OpenAsync(sessionId, SessionAccess.Read, testCts.Token))
        {
            var snapshot = await readHandle.ReadAsync(ct: testCts.Token);
            Assert.Contains(snapshot.Events, e => e.Type == SessionEventTypes.UserMessage);
            Assert.Contains(snapshot.Events, e => e.Type == SessionEventTypes.ToolResult);
            Assert.Contains(snapshot.Events, e => e.Type == SessionEventTypes.AssistantMessage);
            Assert.Contains(snapshot.Events, e => e.Type == SessionEventTypes.TurnEnd);
            Assert.Contains(snapshot.Events, e => e.Type == "working-directory/changed");
        }
        await verifyRoot.Fiber.DisposeAsync();

        // Verify stored image attachment under $DSH_HOME/attachments/v1
        var attachmentsDir = Path.Combine(_dshHome, "attachments", "v1");
        Assert.True(Directory.Exists(attachmentsDir));
        var attachments = Directory.GetFiles(attachmentsDir, "att_*.png");
        Assert.Single(attachments);
        var storedBytes = await File.ReadAllBytesAsync(attachments[0]);
        Assert.Equal(pngBytes, storedBytes);
        Assert.Empty(mockServer.Errors);
    }

    [Fact]
    public async Task Subprocess_CliOverrides_ModelMaxTokensAndReasoningEffort_FlowIntoLlmRequests()
    {
        // Case 1: --model + --max-tokens + --reasoning-effort when client omits model/provider/maxTokens/reasoningEffort
        await using (var mockServer = new MockAnthropicSseServer((_, _) => BuildTextSse("override-ok-1")))
        {
            var env = BuildE2eEnvironment(mockServer.BaseUrl);
            var (exe, launchArgs) = ResolveDshCommand([
                "--profile", "sdk-minimal",
                "--", "--model", "deepseek-reasoner", "--max-tokens", "2048", "--reasoning-effort", "high"
            ]);
            var clientOpts = new HarnessClientOptions(
                ExecutablePath: exe,
                LaunchArguments: launchArgs,
                DshHome: _dshHome,
                ProcessCwd: _workspace,
                Environment: env,
                InitializeTimeoutMs: 15_000,
                RequestTimeoutMs: 30_000);

            await using var client = new HarnessClient(clientOpts);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            await client.InitializeAsync(new InitializeParams(
                Cwd: _workspace,
                Provider: "deepseek-official",
                Model: ""), cts.Token);

            var sessionId = $"e2e-cli-all-{Guid.NewGuid():N}";
            await using var sub = client.SubscribeSessionTree(sessionId);
            await client.PromptAsync(new SessionPromptParams(
                sessionId,
                [LosslessJson.SerializeToElement<ContentBlock>(new TextBlock("hello"))]), cts.Token);

            await foreach (var note in sub.ReadAllAsync(cts.Token))
            {
                if (note.Method == SdkMethods.SessionStatus && note.Params is { } statusEl)
                {
                    var status = LosslessJson.Deserialize<SessionStatusNotification>(statusEl);
                    if (status.SessionId == sessionId && status.Status == "idle")
                        break;
                }
            }

            Assert.Single(mockServer.Requests);
            var req = mockServer.Requests[0];
            Assert.Equal("deepseek-reasoner", req.GetProperty("model").GetString());
            Assert.Equal(2048, req.GetProperty("max_tokens").GetInt32());
            Assert.Equal("enabled", req.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("high", req.GetProperty("output_config").GetProperty("effort").GetString());
            Assert.Empty(mockServer.Errors);

            await client.CloseAsync();
        }

        // Case 2: standalone --max-tokens + --reasoning-effort (no --model) with DeepSeekHarness default client options
        await using (var mockServer = new MockAnthropicSseServer((_, _) => BuildTextSse("override-ok-2")))
        {
            var env = BuildE2eEnvironment(mockServer.BaseUrl);
            var (exe, launchArgs) = ResolveDshCommand([
                "--profile", "sdk-minimal",
                "--", "--max-tokens", "1024", "--reasoning-effort", "low"
            ]);
            var clientOpts = new HarnessClientOptions(
                ExecutablePath: exe,
                LaunchArguments: launchArgs,
                DshHome: _dshHome,
                ProcessCwd: _workspace,
                Environment: env,
                InitializeTimeoutMs: 15_000,
                RequestTimeoutMs: 30_000);

            await using var harness = new DeepSeekHarness(new DeepSeekHarnessOptions(
                Cwd: _workspace,
                Provider: "deepseek-official",
                Model: "deepseek-v4-flash",
                ClientOptions: clientOpts));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await harness.StartAsync(cts.Token);
            var res = await harness.Session($"e2e-cli-standalone-{Guid.NewGuid():N}").RunAsync("hi", cts.Token);

            Assert.Equal("override-ok-2", res.FinalText);
            Assert.Single(mockServer.Requests);
            var req = mockServer.Requests[0];
            Assert.Equal("deepseek-v4-flash", req.GetProperty("model").GetString());
            Assert.Equal(1024, req.GetProperty("max_tokens").GetInt32());
            Assert.Equal("enabled", req.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("low", req.GetProperty("output_config").GetProperty("effort").GetString());
            Assert.Empty(mockServer.Errors);

            await harness.CloseAsync();
        }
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
                {
                    continue;
                }
                env[k] = v;
            }
        }
        env["NO_PROXY"] = "127.0.0.1,localhost";
        env["DSH_HOME"] = _dshHome;
        env["DSH_PROVIDER"] = "deepseek";
        env["DEEPSEEK_API_KEY"] = "test-api-key";
        env["DEEPSEEK_BASE_URL"] = $"{mockBaseUrl}/anthropic";
        env["DSH_SYSTEM_PROMPT"] = "You are running in an E2E test.";
        return env;
    }

    private static (string Executable, IReadOnlyList<string>? LaunchArgs) ResolveDshCommand(IReadOnlyList<string> dshArgs)
    {
        var exeName = OperatingSystem.IsWindows() ? "dsh.exe" : "dsh";
        var exePath = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(exePath))
            return (exePath, dshArgs);

        var dllPath = Path.Combine(AppContext.BaseDirectory, "dsh.dll");
        return ("dotnet", ["exec", dllPath, .. dshArgs]);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDshCliAsync(
        IReadOnlyList<string> args,
        string dshHome,
        string workingDirectory)
    {
        var (exe, launchArgs) = ResolveDshCommand(args);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (launchArgs is not null)
        {
            foreach (var a in launchArgs)
                psi.ArgumentList.Add(a);
        }
        psi.Environment["DSH_HOME"] = dshHome;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exe}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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

    [GeneratedRegex(@"PID=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex BashPidRegex();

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
                if (chunkSize == 0)
                    break;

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
