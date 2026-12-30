using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.Milestone4.Tests;

public sealed class SdkServerTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-m4-sdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    private sealed class ScriptedAdapter(params Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>>[] turns)
        : ILlmAdapter
    {
        private int _index;
        public List<GenerateOptions> Requests { get; } = [];

        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default)
        {
            Requests.Add(options);
            var idx = Math.Min(Interlocked.Increment(ref _index) - 1, turns.Length - 1);
            return turns[idx](options, ct);
        }

        public static Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> Text(params string[] deltas) =>
            (_, ct) => EmitTextAsync(deltas, ct);

        private static async IAsyncEnumerable<StreamChunk> EmitTextAsync(string[] deltas, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new BlockStartChunk(0, "text");
            foreach (var d in deltas)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new TextDeltaChunk(0, d);
            }
            yield return new BlockEndChunk(0, new TextBlock(string.Concat(deltas)));
            yield return new UsageChunk(new TokenUsage(10, 5));
            yield return new FinishChunk(new StopFinish());
        }
    }

    private sealed class FakeWorkingDirectoryService : IWorkingDirectoryService
    {
        private readonly Dictionary<string, string> _dirs = new(StringComparer.Ordinal);
        public List<(string Op, string SessionId, string? Dir)> Calls { get; } = [];

        public ValueTask<string> GetAsync(string sessionId, CancellationToken ct = default)
        {
            Calls.Add(("get", sessionId, null));
            return ValueTask.FromResult(_dirs.TryGetValue(sessionId, out var d) ? d : "/seam-default");
        }

        public ValueTask<string> SetAsync(string sessionId, string directory, CancellationToken ct = default)
        {
            Calls.Add(("set", sessionId, directory));
            var resolved = $"/seam:{directory}";
            _dirs[sessionId] = resolved;
            return ValueTask.FromResult(resolved);
        }
    }

    private static async Task<HarnessContext> BootSpineAsync(
        ILlmAdapter? mockAdapter = null,
        string? persistenceDir = null,
        IWorkingDirectoryService? workingDirService = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        if (persistenceDir is not null)
        {
            await root.Plugin(
                new JsonlSessionPersistencePlugin(),
                new JsonlPersistenceConfig(persistenceDir, JsonlCompressionMode.None, BatchWindowMs: 10)).AwaitAsync();
        }
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(PersonaPrefix: "You are a test agent.")).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();

        if (mockAdapter is not null)
            root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], mockAdapter);

        if (workingDirService is not null)
            root.Provide(SdkServerSeamKeys.WorkingDirectory, workingDirService);

        return root;
    }

    private static (JsonRpcLineTransport Client, JsonRpcLineTransport Server) CreateDuplexPair()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        return (new JsonRpcLineTransport(s2c.Reader, c2s.Writer), new JsonRpcLineTransport(c2s.Reader, s2c.Writer));
    }

    private static async Task<string?> ReadLineFromPipeAsync(PipeReader reader, CancellationToken ct)
    {
        while (true)
        {
            var result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;
            var pos = buffer.PositionOf((byte)'\n');
            if (pos is not null)
            {
                var line = Encoding.UTF8.GetString(buffer.Slice(0, pos.Value).ToArray()).TrimEnd('\r');
                reader.AdvanceTo(buffer.GetPosition(1, pos.Value));
                return line;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
                return null;
        }
    }

    [Fact]
    public async Task Initialize_GuardsPreInit_ValidatesParams_RejectsDuplicate_AndCleansUpFailedFallback()
    {
        var root = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")));
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));
        client.Start();
        serverTransport.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            // 1. Pre-initialize rejections (-32002)
            var prePrompt = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionPrompt, new SessionPromptParams("s1", []), cts.Token));
            Assert.Equal(-32002, prePrompt.Code);

            var preQuery = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionQuery, new SessionQueryParams("s1", "hi"), cts.Token));
            Assert.Equal(-32002, preQuery.Code);

            var preWait = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("s1"), cts.Token));
            Assert.Equal(-32002, preWait.Code);

            // 2. Invalid initialize params (-32602)
            var badCwd = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.Initialize, new InitializeParams("   ", "mock", "mock-v1"), cts.Token));
            Assert.Equal(-32602, badCwd.Code);

            var badMaxTokens = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp", "mock", "mock-v1", MaxTokens: 0), cts.Token));
            Assert.Equal(-32602, badMaxTokens.Code);

            var badEffort = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp", "mock", "mock-v1", ReasoningEffort: " "), cts.Token));
            Assert.Equal(-32602, badEffort.Code);

            // 3. Unregistered provider fails loudly with actionable message (no silent vendor fallback)
            var unknownProvider = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(
                    SdkMethods.Initialize,
                    new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash", ReasoningEffort: "low"),
                    cts.Token));
            Assert.Equal(-32602, unknownProvider.Code);
            Assert.Contains("--provider", unknownProvider.Message);

            // Repeated initialize with registered mock provider must succeed
            var initJson = await client.RequestAsync(
                SdkMethods.Initialize,
                new InitializeParams("/tmp", "mock", "mock-v1"),
                cts.Token);
            var initResult = LosslessJson.Deserialize<InitializeResult>(initJson!.Value);
            Assert.Equal(SdkProtocolConstants.ServerName, initResult.ServerInfo.Name);

            // 4. Duplicate initialize (-32600)
            var dupErr = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp", "mock", "mock-v1"), cts.Token));
            Assert.Equal(-32600, dupErr.Code);

            // 5. Unknown method (-32601)
            var unknownErr = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync("unknown/method", EmptyJsonObject.Instance, cts.Token));
            Assert.Equal(-32601, unknownErr.Code);
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task PromptQueryWaitAndWorkingDirectory_HandleBlocksValidationEventsAndSeam()
    {
        var adapter = new ScriptedAdapter(
            ScriptedAdapter.Text("First reply"),
            ScriptedAdapter.Text("Second reply"));
        var wdSeam = new FakeWorkingDirectoryService();
        var root = await BootSpineAsync(adapter, workingDirService: wdSeam);
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));

        var notifGate = new Lock();
        var statuses = new List<SessionStatusNotification>();
        var events = new List<SessionEventNotification>();
        var sawSecondAssistantAndIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnNotification((method, parameters) =>
        {
            lock (notifGate)
            {
                if (method == SdkMethods.SessionStatus && parameters is not null)
                    statuses.Add(LosslessJson.Deserialize<SessionStatusNotification>(parameters.Value));
                else if (method == SdkMethods.SessionEvent && parameters is not null)
                    events.Add(LosslessJson.Deserialize<SessionEventNotification>(parameters.Value));

                if (events.Count(e => e.SessionId == "sess-1" && e.Event.Type == SessionEventTypes.AssistantMessage) >= 2 &&
                    statuses.Count(s => s.SessionId == "sess-1" && s.Status == "idle") >= 2)
                {
                    sawSecondAssistantAndIdle.TrySetResult();
                }
            }
        });

        client.Start();
        serverTransport.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp/init-cwd", "mock", "mock-v1"), cts.Token);

            // Malformed content block (-32602) must fail without creating session
            var badTypeBlock = LosslessJson.SerializeToElement(new JsonObject { ["type"] = "bogus_block", ["text"] = "hi" });
            var badBlockErr = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionPrompt, new SessionPromptParams("sess-bad", [badTypeBlock]), cts.Token));
            Assert.Equal(-32602, badBlockErr.Code);
            Assert.Null(root.Get(AgentKeys.Agents).Get("sess-bad"));

            var badImageBlock = LosslessJson.SerializeToElement(new JsonObject { ["type"] = "image", ["data"] = 123, ["mimeType"] = "image/png" });
            var badImageErr = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionPrompt, new SessionPromptParams("sess-bad-img", [badImageBlock]), cts.Token));
            Assert.Equal(-32602, badImageErr.Code);
            Assert.Null(root.Get(AgentKeys.Agents).Get("sess-bad-img"));

            // Blank sessionId validation across wait and working-directory methods
            var blankWait = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams(" "), cts.Token));
            Assert.Equal(-32602, blankWait.Code);

            var blankGetCwd = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.WorkingDirectoryGet, new SessionWorkingDirectoryParams(""), cts.Token));
            Assert.Equal(-32602, blankGetCwd.Code);

            var blankSetCwd = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.WorkingDirectorySet, new SessionWorkingDirectorySetParams("", "/x"), cts.Token));
            Assert.Equal(-32602, blankSetCwd.Code);

            // WorkingDirectory seam delegation
            var seamGet = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await client.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-1"),
                cts.Token))!.Value);
            Assert.Equal("/seam-default", seamGet.Directory);

            var seamSet = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await client.RequestAsync(
                SdkMethods.WorkingDirectorySet,
                new SessionWorkingDirectorySetParams("sess-1", "sub"),
                cts.Token))!.Value);
            Assert.Equal("/seam:sub", seamSet.Directory);

            // Prompt with TextBlock + inline base64 image block
            var textBlock = LosslessJson.SerializeToElement(new JsonObject { ["type"] = "text", ["text"] = "Inspect image" });
            var inlineImg = LosslessJson.SerializeToElement(new JsonObject { ["type"] = "image", ["data"] = "AQID", ["mimeType"] = "image/png" });
            var promptRes = LosslessJson.Deserialize<SessionPromptResult>((await client.RequestAsync(
                SdkMethods.SessionPrompt,
                new SessionPromptParams("sess-1", [textBlock, inlineImg]),
                cts.Token))!.Value);
            Assert.StartsWith("msg_", promptRes.MessageId, StringComparison.Ordinal);

            await client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-1"), cts.Token);

            // Query with input string
            var queryRes = LosslessJson.Deserialize<SessionQueryResult>((await client.RequestAsync(
                SdkMethods.SessionQuery,
                new SessionQueryParams("sess-1", Input: "Follow up"),
                cts.Token))!.Value);
            Assert.Equal("prompt", queryRes.Kind);
            Assert.NotNull(queryRes.MessageId);

            await client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-1"), cts.Token);
            await serverTransport.FlushAsync(cts.Token);
            await sawSecondAssistantAndIdle.Task.WaitAsync(cts.Token);

            // Verify inline image was converted to ImageBlock in session log
            var agent = root.Get(AgentKeys.Agents).Get("sess-1")!;
            var userEvents = agent.Session.SnapshotEvents().Where(e => e.Type == SessionEventTypes.UserMessage).ToList();
            Assert.Equal(2, userEvents.Count);
            var firstMsg = LosslessJson.Deserialize<UserMessageEventData>(userEvents[0].Data).Message;
            var imgBlock = Assert.IsType<ImageBlock>(firstMsg.Content[1]);
            Assert.Equal("image/png", imgBlock.MediaType);
            Assert.StartsWith("att_", imgBlock.AttachmentId, StringComparison.Ordinal);

            lock (notifGate)
            {
                Assert.Contains(statuses, s => s.SessionId == "sess-1" && s.Status == "running");
                Assert.Contains(statuses, s => s.SessionId == "sess-1" && s.Status == "idle");
                Assert.Contains(events, e => e.SessionId == "sess-1" && e.Event.Type == SessionEventTypes.AssistantMessage);
            }
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorkingDirectory_DefaultFallback_ResolvesRelativeAndTracksPerSession()
    {
        var tempCwd = CreateTempDir();
        var root = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")));
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));
        client.Start();
        serverTransport.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(SdkMethods.Initialize, new InitializeParams(tempCwd, "mock", "mock-v1"), cts.Token);

            // Before session exists, returns initialize cwd
            var before = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await client.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-wd"),
                cts.Token))!.Value);
            Assert.Equal(Path.GetFullPath(tempCwd), before.Directory);

            // Create session, then update its working directory with a relative path
            await client.RequestAsync(
                SdkMethods.SessionQuery,
                new SessionQueryParams("sess-wd", Input: "hello"),
                cts.Token);
            await client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-wd"), cts.Token);

            var updated = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await client.RequestAsync(
                SdkMethods.WorkingDirectorySet,
                new SessionWorkingDirectorySetParams("sess-wd", "nested/dir"),
                cts.Token))!.Value);
            Assert.Equal(Path.GetFullPath("nested/dir", Path.GetFullPath(tempCwd)), updated.Directory);

            var after = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await client.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-wd"),
                cts.Token))!.Value);
            Assert.Equal(updated.Directory, after.Directory);
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorkingDirectorySet_BeforeSessionPrompt_PersistsInFallbackModeAndSessionHeader()
    {
        var persistenceDir = CreateTempDir();
        var defaultCwd = Path.Combine(CreateTempDir(), "default-cwd");
        var expectedCwd = Path.GetFullPath("sub/workspace", defaultCwd);

        var root = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")), persistenceDir: persistenceDir);
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));
        client.Start();
        serverTransport.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(SdkMethods.Initialize, new InitializeParams(defaultCwd, "mock", "mock-v1"), cts.Token);

            var setJson = await client.RequestAsync(
                SdkMethods.WorkingDirectorySet,
                new SessionWorkingDirectorySetParams("sess-pre-cwd", "sub/workspace"),
                cts.Token);
            var setResult = LosslessJson.Deserialize<SessionWorkingDirectoryResult>(setJson!.Value);
            Assert.Equal(expectedCwd, setResult.Directory);

            var getBeforeJson = await client.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-pre-cwd"),
                cts.Token);
            var getBefore = LosslessJson.Deserialize<SessionWorkingDirectoryResult>(getBeforeJson!.Value);
            Assert.Equal(expectedCwd, getBefore.Directory);

            await client.RequestAsync(
                SdkMethods.SessionPrompt,
                new SessionPromptParams("sess-pre-cwd", [LosslessJson.SerializeToElement(new JsonObject { ["type"] = "text", ["text"] = "hi" })]),
                cts.Token);
            await client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-pre-cwd"), cts.Token);

            var getAfterJson = await client.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-pre-cwd"),
                cts.Token);
            var getAfter = LosslessJson.Deserialize<SessionWorkingDirectoryResult>(getAfterJson!.Value);
            Assert.Equal(expectedCwd, getAfter.Directory);

            var agent = root.Get(AgentKeys.Agents).Get("sess-pre-cwd");
            Assert.NotNull(agent);
            Assert.Equal(expectedCwd, agent!.Session.Header.Cwd);
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionResume_RequiresPersistence_RepairsOpenTurn_AndReleasesLockOnFailure()
    {
        // 1. Without persistence -> -32004
        var noPersistRoot = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")));
        var (c0, s0) = CreateDuplexPair();
        var srv0 = new HarnessSdkJsonRpcServer(noPersistRoot, s0);
        s0.OnRequest((m, p, ct) => srv0.HandleRequestAsync(m, p, ct));
        c0.Start();
        s0.Start();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await c0.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp", "mock", "mock-v1"), cts.Token);
            var err = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                c0.RequestAsync(SdkMethods.SessionResume, new SessionResumeParams("missing"), cts.Token));
            Assert.Equal(-32004, err.Code);

            // Regression: failed session/resume must not poison _sessionCreations for subsequent session/prompt on same ID
            var textBlock = LosslessJson.SerializeToElement(new JsonObject { ["type"] = "text", ["text"] = "Create fresh after failed resume" });
            var promptAfter = LosslessJson.Deserialize<SessionPromptResult>((await c0.RequestAsync(
                SdkMethods.SessionPrompt,
                new SessionPromptParams("missing", [textBlock]),
                cts.Token))!.Value);
            Assert.StartsWith("msg_", promptAfter.MessageId, StringComparison.Ordinal);
            await c0.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("missing"), cts.Token);
            Assert.NotNull(noPersistRoot.Get(AgentKeys.Agents).Get("missing"));
        }
        finally
        {
            await srv0.ShutdownAsync();
            await c0.CloseAsync();
            await s0.CloseAsync();
            await noPersistRoot.Fiber.DisposeAsync();
        }

        // 2. Write interrupted turn log to JSONL, then resume in fresh runtime
        var persistDir = CreateTempDir();
        var seedRoot = new HarnessContext();
        await seedRoot.Plugin(new SessionStorePlugin()).AwaitAsync();
        await seedRoot.Plugin(
            new JsonlSessionPersistencePlugin(),
            new JsonlPersistenceConfig(persistDir, JsonlCompressionMode.None, BatchWindowMs: 10)).AwaitAsync();

        var seedPersist = seedRoot.Get(PersistenceKeys.SessionPersistence);
        var seedStore = seedRoot.Get(SessionKeys.Sessions);
        var crashedSession = seedStore.Create("sess-resume", new CreateSessionOptions(Cwd: persistDir));
        var wh = await seedPersist.CreateAsync(crashedSession.Header);
        seedPersist.AttachLiveWriter(wh);
        crashedSession.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        crashedSession.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("u1", [new TextBlock("before crash")], new("sdk"))),
            new SurfaceIntent(SurfaceOp.Append));
        await seedStore.FlushAsync(crashedSession);
        await seedRoot.Fiber.DisposeAsync();

        // 3. First test failure cleanup: if agents.CreateAsync fails during resume, writeHandle (.lock) must close!
        var failRoot = new HarnessContext();
        await failRoot.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await failRoot.Plugin(new SessionStorePlugin()).AwaitAsync();
        await failRoot.Plugin(
            new JsonlSessionPersistencePlugin(),
            new JsonlPersistenceConfig(persistDir, JsonlCompressionMode.None, BatchWindowMs: 10)).AwaitAsync();
        await failRoot.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        // Do NOT mount AgentLoopPlugin so agents.CreateAsync throws InvalidOperationException("No AgentFactory is mounted...")
        failRoot.Get(LlmKeys.Llm).RegisterAdapter(["mock"], new ScriptedAdapter(ScriptedAdapter.Text("ok")));

        var (cFail, sFail) = CreateDuplexPair();
        var srvFail = new HarnessSdkJsonRpcServer(failRoot, sFail);
        sFail.OnRequest((m, p, ct) => srvFail.HandleRequestAsync(m, p, ct));
        cFail.Start();
        sFail.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await cFail.RequestAsync(SdkMethods.Initialize, new InitializeParams(persistDir, "mock", "mock-v1"), cts.Token);
            await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                cFail.RequestAsync(SdkMethods.SessionResume, new SessionResumeParams("sess-resume"), cts.Token));

            // Verify writeHandle was closed (no leaked lock): opening Write directly must succeed!
            await using var verifyLockFree = await failRoot.Get(PersistenceKeys.SessionPersistence)
                .OpenAsync("sess-resume", SessionAccess.Write, cts.Token);
            Assert.Equal("sess-resume", verifyLockFree.Id);
        }
        finally
        {
            await srvFail.ShutdownAsync();
            await cFail.CloseAsync();
            await sFail.CloseAsync();
            await failRoot.Fiber.DisposeAsync();
        }

        // 4. Now resume in a healthy full spine: repairs open turn ("interrupted") + EndSeed + continues turn
        var resumeRoot = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("Resumed ok")), persistenceDir: persistDir);
        var (cOk, sOk) = CreateDuplexPair();
        var srvOk = new HarnessSdkJsonRpcServer(resumeRoot, sOk);
        sOk.OnRequest((m, p, ct) => srvOk.HandleRequestAsync(m, p, ct));
        cOk.Start();
        sOk.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await cOk.RequestAsync(SdkMethods.Initialize, new InitializeParams("/ignored-on-resume", "mock", "mock-v1"), cts.Token);
            await cOk.RequestAsync(SdkMethods.SessionResume, new SessionResumeParams("sess-resume"), cts.Token);

            var agent = resumeRoot.Get(AgentKeys.Agents).Get("sess-resume")!;
            var repairedTypes = agent.Session.SnapshotEvents().Select(e => e.Type).ToList();
            Assert.Contains(SessionEventTypes.TurnEnd, repairedTypes);
            Assert.Contains(SessionEventTypes.EndSeed, repairedTypes);

            var turnEnd = agent.Session.SnapshotEvents().First(e => e.Type == SessionEventTypes.TurnEnd);
            var endData = LosslessJson.Deserialize<TurnEndData>(turnEnd.Data);
            Assert.Equal("interrupted", endData.Reason.Kind);

            // CWD comes from restored header
            var cwdRes = LosslessJson.Deserialize<SessionWorkingDirectoryResult>((await cOk.RequestAsync(
                SdkMethods.WorkingDirectoryGet,
                new SessionWorkingDirectoryParams("sess-resume"),
                cts.Token))!.Value);
            Assert.Equal(persistDir, cwdRes.Directory);

            await cOk.RequestAsync(SdkMethods.SessionQuery, new SessionQueryParams("sess-resume", Input: "Continue"), cts.Token);
            await cOk.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-resume"), cts.Token);
        }
        finally
        {
            await srvOk.ShutdownAsync();
            await cOk.CloseAsync();
            await sOk.CloseAsync();
            await resumeRoot.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task ApprovalAndUserQuestionWaterfalls_ForwardOwnedAgents_AndEmitCancelledOnAbort()
    {
        var root = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")));
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));

        var userQuestionStarted = new TaskCompletionSource<SdkUserQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUserQuestion = new TaskCompletionSource<SdkUserQuestionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledNotifications = new List<SdkUserQuestionCancelled>();
        var cancelledSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnNotification((method, parameters) =>
        {
            if (method == SdkMethods.UserQuestionCancelled && parameters is not null)
            {
                cancelledNotifications.Add(LosslessJson.Deserialize<SdkUserQuestionCancelled>(parameters.Value));
                cancelledSignal.TrySetResult();
            }
        });

        client.OnRequest(async (method, parameters, ct) =>
        {
            if (method == SdkMethods.ApprovalRequest)
            {
                var req = LosslessJson.Deserialize<ApprovalRequestParams>(parameters!.Value);
                Assert.Equal("bash", req.ToolName);
                return new ApprovalRequestResult("allowed-once");
            }

            if (method == SdkMethods.UserQuestionAsk)
            {
                var req = LosslessJson.Deserialize<SdkUserQuestionRequest>(parameters!.Value);
                userQuestionStarted.TrySetResult(req);
                return await releaseUserQuestion.Task.WaitAsync(ct);
            }

            throw new JsonRpcResponseError(-32601, $"Unknown client method {method}");
        });

        client.Start();
        serverTransport.Start();

        await using var externalAgent = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("external-1"));

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(
                SdkMethods.Initialize,
                new InitializeParams("/tmp", "mock", "mock-v1", ApprovalRequests: true, Capabilities: new SdkHostCapabilities(UserQuestions: true)),
                cts.Token);

            // Create owned root session
            await client.RequestAsync(SdkMethods.SessionQuery, new SessionQueryParams("root-1", Input: "hi"), cts.Token);
            await client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("root-1"), cts.Token);
            var ownedAgent = root.Get(AgentKeys.Agents).Get("root-1")!;

            // Create subagent child under root-1
            await using var subHandle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("sub-1"));
            server.RecordSubagentStart("sub-1", "root-1", "researcher");

            // 1. Approval waterfall routes owned root AND owned descendant subagent to client, skips external agent
            var ownedApproval = await root.Events.WaterfallAsync(
                SdkServerSeamKeys.ApprovalRequest,
                new ApprovalWaterfallPayload(ownedAgent, "bash", "c1", "needs shell", null, cts.Token),
                () => ValueTask.FromResult<string?>("fallback"));
            Assert.Equal("allowed-once", ownedApproval);

            var subApproval = await root.Events.WaterfallAsync(
                SdkServerSeamKeys.ApprovalRequest,
                new ApprovalWaterfallPayload(subHandle.Agent, "bash", "c2", "needs shell", null, cts.Token),
                () => ValueTask.FromResult<string?>("fallback"));
            Assert.Equal("allowed-once", subApproval);

            var extApproval = await root.Events.WaterfallAsync(
                SdkServerSeamKeys.ApprovalRequest,
                new ApprovalWaterfallPayload(externalAgent.Agent, "bash", "c3", "needs shell", null, cts.Token),
                () => ValueTask.FromResult<string?>("fallback"));
            Assert.Equal("fallback", extApproval);

            // 2. User-question waterfall routes ONLY exact root agent, skips subagent and external agent
            var subQuestion = await root.Events.WaterfallAsync(
                SdkServerSeamKeys.UserQuestionRequest,
                new UserQuestionWaterfallPayload(subHandle.Agent, [new SdkUserQuestionItem("q1", "Pick?")], cts.Token),
                () => ValueTask.FromResult<SdkUserQuestionResult?>(new SdkUserQuestionResult(Cancelled: true)));
            Assert.True(subQuestion!.Cancelled);

            releaseUserQuestion.TrySetResult(new SdkUserQuestionResult(Answers: [new SdkUserQuestionAnswerItem("q1", ["A"])]));

            var rootQuestion = await root.Events.WaterfallAsync(
                SdkServerSeamKeys.UserQuestionRequest,
                new UserQuestionWaterfallPayload(ownedAgent, [new SdkUserQuestionItem("q1", "Pick?")], cts.Token),
                () => ValueTask.FromResult<SdkUserQuestionResult?>(null));
            Assert.NotNull(rootQuestion!.Answers);
            Assert.Equal("A", rootQuestion.Answers![0].Selected[0]);

            // 3. Cancellation emits user-question.cancelled and maps to HarnessException("ASK_ABORTED")
            userQuestionStarted = new TaskCompletionSource<SdkUserQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseUserQuestion = new TaskCompletionSource<SdkUserQuestionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var askCts = new CancellationTokenSource();
            var abortedTask = root.Events.WaterfallAsync(
                SdkServerSeamKeys.UserQuestionRequest,
                new UserQuestionWaterfallPayload(ownedAgent, [new SdkUserQuestionItem("q2", "Wait?")], askCts.Token),
                () => ValueTask.FromResult<SdkUserQuestionResult?>(null)).AsTask();

            var asked = await userQuestionStarted.Task.WaitAsync(cts.Token);
            askCts.Cancel();

            var askEx = await Assert.ThrowsAsync<HarnessException>(() => abortedTask);
            Assert.Equal("ASK_ABORTED", askEx.Code);

            await cancelledSignal.Task.WaitAsync(cts.Token);
            Assert.Single(cancelledNotifications);
            Assert.Equal(asked.RequestId, cancelledNotifications[0].RequestId);
            Assert.Equal("root-1", cancelledNotifications[0].SessionId);
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task SubagentEvents_RespectLocalFlag_AndMaxTokensAsSuccess()
    {
        var root = await BootSpineAsync(new ScriptedAdapter(ScriptedAdapter.Text("ok")));
        var (client, serverTransport) = CreateDuplexPair();
        var server = new HarnessSdkJsonRpcServer(
            root,
            serverTransport,
            new HarnessSdkJsonRpcServerOptions(MaxTokensAsSuccess: false));
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));

        var started = new List<SubagentStartedNotification>();
        var finished = new List<SubagentFinishedNotification>();
        var gate = new Lock();
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnNotification((method, parameters) =>
        {
            if (method == SdkMethods.SubagentStarted && parameters is not null)
            {
                lock (gate)
                    started.Add(LosslessJson.Deserialize<SubagentStartedNotification>(parameters.Value));
            }
            else if (method == SdkMethods.SubagentFinished && parameters is not null)
            {
                lock (gate)
                {
                    finished.Add(LosslessJson.Deserialize<SubagentFinishedNotification>(parameters.Value));
                    if (finished.Count >= 2)
                        twoFinished.TrySetResult();
                }
            }
        });

        client.Start();
        serverTransport.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(SdkMethods.Initialize, new InitializeParams("/tmp", "mock", "mock-v1"), cts.Token);

            server.RecordSubagentStart("child-1", "root-1", "planner");

            // Local: false must NOT emit subagent.finished
            root.Events.Emit(SdkServerSeamKeys.SubagentEnd, new SubagentRunEndInfo(Provider: "mock", Id: "child-remote", ParentSessionId: "root-1", Local: false, StopReason: "completed", LastAssistantMessage: [new TextBlock("done")]));
            // Local: true with MaxTokensAsSuccess=false -> "error" for "max-tokens", "ok" for "completed"
            root.Events.Emit(SdkServerSeamKeys.SubagentEnd, new SubagentRunEndInfo(Provider: "mock", Id: "child-1", ParentSessionId: "root-1", Local: true, StopReason: "max-tokens", LastAssistantMessage: [new TextBlock("partial")]));
            root.Events.Emit(SdkServerSeamKeys.SubagentEnd, new SubagentRunEndInfo(Provider: "mock", Id: "child-2", ParentSessionId: "root-1", Local: true, StopReason: "completed", LastAssistantMessage: [new TextBlock("final")]));

            await serverTransport.FlushAsync(cts.Token);
            await twoFinished.Task.WaitAsync(cts.Token);

            lock (gate)
            {
                Assert.Single(started);
                Assert.Equal("planner", started[0].Name);

                Assert.Equal(2, finished.Count);
                Assert.Equal("child-1", finished[0].SessionId);
                Assert.Equal("error", finished[0].Status);
                Assert.Equal("child-2", finished[1].SessionId);
                Assert.Equal("ok", finished[1].Status);
                Assert.Equal("final", finished[1].LastAssistantMessage);
            }

            // Post-shutdown RPC must reject with -32000
            await server.ShutdownAsync();
            var postShutdown = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync(SdkMethods.SessionQuery, new SessionQueryParams("root-after", "hi"), cts.Token));
            Assert.Equal(-32000, postShutdown.Code);
        }
        finally
        {
            await server.ShutdownAsync();
            await client.CloseAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task Plugin_ShutdownAndEof_FlushResponseBeforeDisposingAndExitExactlyOnce()
    {
        // 1. Explicit shutdown request writes response frame BEFORE Exit(0) fires
        var c2s = new Pipe();
        var s2c = new Pipe();
        var settlementCalled = false;
        var exitCodes = new List<int>();
        var exitCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var root1 = new HarnessContext();
        await root1.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(PersonaPrefix: "test")).AwaitAsync();
        await root1.Plugin(new ToolsPlugin()).AwaitAsync();
        await root1.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root1.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root1.Plugin(new AgentLoopPlugin()).AwaitAsync();
        root1.Get(LlmKeys.Llm).RegisterAdapter(["mock"], new ScriptedAdapter(ScriptedAdapter.Text("ok")));

        await root1.Plugin(new SdkJsonRpcServerPlugin(), new SdkJsonRpcServerConfig(
            PipeReader: c2s.Reader,
            PipeWriter: s2c.Writer,
            WaitForTreeSettlementAsync: () => { settlementCalled = true; return Task.CompletedTask; },
            Exit: code =>
            {
                lock (exitCodes) { exitCodes.Add(code); }
                exitCalled.TrySetResult();
            })).AwaitAsync();

        Assert.True(root1.Get(SdkServerSeamKeys.SdkSessionActivation).Ready);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var initReq = Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"initialize\",\"params\":{\"cwd\":\"/tmp\",\"provider\":\"mock\",\"model\":\"mock-v1\"}}\n");
        await c2s.Writer.WriteAsync(initReq, cts.Token);
        await c2s.Writer.FlushAsync(cts.Token);

        var initLine = await ReadLineFromPipeAsync(s2c.Reader, cts.Token);
        Assert.NotNull(initLine);
        Assert.True(settlementCalled);

        var shutdownReq = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":\"2\",\"method\":\"shutdown\"}\n");
        await c2s.Writer.WriteAsync(shutdownReq, cts.Token);
        await c2s.Writer.FlushAsync(cts.Token);

        // Response line must arrive cleanly before Exit(0) completes / closes pipe
        var shutdownLine = await ReadLineFromPipeAsync(s2c.Reader, cts.Token);
        Assert.NotNull(shutdownLine);
        using (var doc = JsonDocument.Parse(shutdownLine!))
        {
            Assert.Equal("2", doc.RootElement.GetProperty("id").GetString());
            Assert.True(doc.RootElement.TryGetProperty("result", out _));
        }

        await exitCalled.Task.WaitAsync(cts.Token);
        Assert.Equal([0], exitCodes);

        // 2. Client EOF without shutdown triggers OnClosed -> DisposeAndExitAsync once
        var eofIn = new Pipe();
        var eofOut = new Pipe();
        var eofExitCodes = new List<int>();
        var eofExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var root2 = new HarnessContext();
        await root2.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root2.Plugin(new SdkJsonRpcServerPlugin(), new SdkJsonRpcServerConfig(
            PipeReader: eofIn.Reader,
            PipeWriter: eofOut.Writer,
            Exit: code =>
            {
                lock (eofExitCodes) { eofExitCodes.Add(code); }
                eofExit.TrySetResult();
            })).AwaitAsync();

        await eofIn.Writer.CompleteAsync();
        await eofExit.Task.WaitAsync(cts.Token);
        Assert.Equal([0], eofExitCodes);
    }
}
