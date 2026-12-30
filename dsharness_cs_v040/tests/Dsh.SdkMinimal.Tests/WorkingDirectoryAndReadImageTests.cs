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
using Dsh.Sdk.Server;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.ReadImage;
using Xunit;

namespace Dsh.SdkMinimal.Tests;

public sealed class WorkingDirectoryAndReadImageTests : IDisposable
{
    private readonly string _tempDir;

    public WorkingDirectoryAndReadImageTests()
    {
        _tempDir = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"dsh-m5-t2-{Guid.NewGuid():N}")));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class ScriptedStepAdapter(
        Func<GenerateOptions, int, IEnumerable<StreamChunk>> script) : ILlmAdapter
    {
        private int _calls;
        public List<GenerateOptions> Requests { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref _calls) - 1;
            lock (Requests) { Requests.Add(options); }
            foreach (var chunk in script(options, index))
                yield return chunk;
        }
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    [Fact]
    public async Task WorkingDirectoryService_ParsesTypedAndYamlConfigs_AndValidatesDefault()
    {
        var customDir = Path.Combine(_tempDir, "workspace-a");
        Directory.CreateDirectory(customDir);

        // 1. Null config -> Environment.CurrentDirectory
        var rootNull = new HarnessContext();
        await rootNull.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootNull.Plugin(new WorkingDirectoryServicePlugin(), null).AwaitAsync();
        var svcNull = rootNull.Get(WorkingDirectoryKeys.WorkingDirectory);
        Assert.Equal(Normalize(Environment.CurrentDirectory), svcNull.DefaultWorkingDirectory);
        await rootNull.Fiber.DisposeAsync();

        // 2. Typed config with trailing separator -> normalized
        var rootTyped = new HarnessContext();
        await rootTyped.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootTyped.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(customDir + Path.DirectorySeparatorChar)).AwaitAsync();
        var svcTyped = rootTyped.Get(WorkingDirectoryKeys.WorkingDirectory);
        Assert.Equal(customDir, svcTyped.DefaultWorkingDirectory);
        await rootTyped.Fiber.DisposeAsync();

        // 3. YAML dictionary config ("defaultDirectory" and "defaultWorkingDirectory")
        var customDirB = Path.Combine(_tempDir, "workspace-b");
        Directory.CreateDirectory(customDirB);

        var rootYamlA = new HarnessContext();
        await rootYamlA.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootYamlA.Plugin(new WorkingDirectoryServicePlugin(), new Dictionary<string, object?>
        {
            ["defaultDirectory"] = customDir
        }).AwaitAsync();
        Assert.Equal(customDir, rootYamlA.Get(WorkingDirectoryKeys.WorkingDirectory).DefaultWorkingDirectory);
        await rootYamlA.Fiber.DisposeAsync();

        var rootYamlB = new HarnessContext();
        await rootYamlB.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootYamlB.Plugin(new WorkingDirectoryServicePlugin(), new Dictionary<string, object?>
        {
            ["defaultWorkingDirectory"] = customDirB
        }).AwaitAsync();
        Assert.Equal(customDirB, rootYamlB.Get(WorkingDirectoryKeys.WorkingDirectory).DefaultWorkingDirectory);
        await rootYamlB.Fiber.DisposeAsync();

        // 4. Explicit nonexistent directory fails plugin startup
        var rootMissing = new HarnessContext();
        await rootMissing.Plugin(new SessionStorePlugin()).AwaitAsync();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            rootMissing.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(Path.Combine(_tempDir, "does-not-exist"))).AwaitAsync());
        await rootMissing.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task WorkingDirectoryService_TracksPersistsRestoresAndUntracksSessions()
    {
        var defaultDir = Path.Combine(_tempDir, "default-dir");
        var sessionDir = Path.Combine(_tempDir, "session-dir");
        var subDir = Path.Combine(sessionDir, "sub", "nested");
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(subDir);

        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(defaultDir)).AwaitAsync();

        var sessions = root.Get(SessionKeys.Sessions);
        var wd = root.Get(WorkingDirectoryKeys.WorkingDirectory);

        // Also verifies compatibility with SdkServerSeamKeys.WorkingDirectory ("workingDirectory")
        Assert.True(root.TryGet(SdkServerSeamKeys.WorkingDirectory, out var seamWd));
        Assert.Same(wd, seamWd);

        var flushCount = 0;
        var changedEvents = new List<(string SessionId, string Path)>();
        root.On<Dsh.Core.Session.Session>(SessionKeys.Flush, _ =>
        {
            Interlocked.Increment(ref flushCount);
            return ValueTask.CompletedTask;
        }, new EventOptions(Global: true));
        root.On<(Dsh.Core.Session.Session Session, string Path)>(WorkingDirectoryKeys.Changed, pair =>
        {
            changedEvents.Add((pair.Session.Id, pair.Path));
        }, new EventOptions(Global: true));

        // Session with Cwd = "/" falls back to DefaultWorkingDirectory
        var rootCwdSession = sessions.Create("sess-root-cwd", new CreateSessionOptions(Cwd: "/"));
        Assert.Equal(defaultDir, wd.Get(rootCwdSession));

        // Session with explicit existing Cwd starts there
        var sess = sessions.Create("sess-1", new CreateSessionOptions(Cwd: sessionDir));
        Assert.Equal(sessionDir, wd.Get(sess));

        // Relative SetAsync resolves, logs event, flushes, and emits WorkingDirectoryKeys.Changed
        var resolved = await wd.SetAsync(sess, Path.Combine("sub", "nested"), "user");
        Assert.Equal(subDir, resolved);
        Assert.Equal(subDir, wd.Get(sess));
        Assert.Equal(1, flushCount);
        Assert.Equal([("sess-1", subDir)], changedEvents);

        var logged = wd.ResolveLoggedDirectory(sess);
        Assert.Equal(subDir, logged);

        // Nonexistent target throws without mutating state
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => wd.SetAsync(sess, "missing-child", "user"));
        Assert.Equal(subDir, wd.Get(sess));
        Assert.Equal(1, flushCount);

        // Fork / resume from SnapshotEvents restores latest logged directory
        var seed = sess.SnapshotEvents().ToArray();
        var resumed = sessions.Create("sess-resumed", new CreateSessionOptions(Cwd: sessionDir, Seed: seed, IsSeeded: true));
        Assert.Equal(subDir, wd.ResolveLoggedDirectory(resumed));
        Assert.Equal(subDir, wd.Get(resumed));

        // Disposing session untracks it
        Assert.True(sessions.DisposeSession("sess-1"));
        Assert.Equal(subDir, await seamWd.GetAsync("sess-resumed"));
        Assert.Equal(defaultDir, await seamWd.GetAsync("nonexistent-session"));

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task WorkingDirectoryToolPlugin_ExposesToolsAndUpdatesRequiredContextSectionAcrossTurns()
    {
        var initialDir = Path.Combine(_tempDir, "proj");
        var nextDir = Path.Combine(initialDir, "packages", "core");
        var shellDir = Path.Combine(initialDir, "packages", "cli");
        Directory.CreateDirectory(nextDir);
        Directory.CreateDirectory(shellDir);

        var adapter = new ScriptedStepAdapter((opts, stepIdx) =>
        {
            if (stepIdx == 0)
            {
                return
                [
                    new ToolCallDeltaChunk(0, "call-1", "change_working_directory", new JsonObject { ["path"] = "packages/core" }.ToJsonString()),
                    new FinishChunk(new ToolCallsFinish())
                ];
            }

            return
            [
                new TextDeltaChunk(0, "all done"),
                new FinishChunk(new StopFinish())
            ];
        });

        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        // Disable runtime context so only Required: true sections appear!
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(IncludeRuntimeContext: false)).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(initialDir)).AwaitAsync();
        await root.Plugin(new WorkingDirectoryToolPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);

        var agents = root.Get(AgentKeys.Agents);
        var tools = root.Get(ToolsKeys.Tools);
        var sp = root.Get(SystemPromptKeys.SystemPrompt);
        var wd = root.Get(WorkingDirectoryKeys.WorkingDirectory);

        // Missing agent fails get_working_directory cleanly via ToolPipeline
        var noAgentBatch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-noagent", "get_working_directory", "{}")]));
        Assert.True(noAgentBatch.Results[0].IsError);
        Assert.Equal(ToolErrorCodes.ExecutionFailed, noAgentBatch.Results[0].Error?.Code);

        // Verify concurrency safety metadata
        var resolved = await tools.ResolveAsync();
        var getTool = resolved.Get("get_working_directory");
        var changeTool = resolved.Get("change_working_directory");
        Assert.NotNull(getTool);
        Assert.NotNull(changeTool);
        Assert.True(getTool!.IsConcurrencySafe(JsonDocument.Parse("{}").RootElement));
        Assert.False(changeTool!.IsConcurrencySafe(JsonDocument.Parse("""{"path":"."}""").RootElement));

        await using (var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "agent-wd-1",
            Cwd: initialDir,
            AgentOptions: new AgentOptions(Provider: "mock", Model: "mock-v1"))))
        {
            var agent = handle.Agent;

            // Initial Required: true context section is present even with IncludeRuntimeContext = false
            var initialAssembly = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent, Agent: agent));
            var wdSection = Assert.Single(initialAssembly.ContextSections);
            Assert.Equal("working-directory", wdSection.Id);
            Assert.True(wdSection.Required);
            Assert.Equal($"Current working directory: {initialDir}", wdSection.Content);

            // get_working_directory returns initialDir
            var getRes = await tools.ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock("c-get", "get_working_directory", "{}")],
                ScopeKey: agent,
                Agent: agent));
            Assert.False(getRes.Results[0].IsError);
            Assert.Equal(initialDir, getRes.Results[0].CanonicalOutput!.Value.GetProperty("workingDirectory").GetString());

            // Run a multi-step turn where LLM invokes change_working_directory
            agent.Followup(new UserMessage("u1", [new TextBlock("Switch folder")], new UserMessageSource("user")));
            await agent.WhenIdleAsync();

            Assert.Equal(nextDir, wd.Get(agent.Session));
            Assert.Equal(2, adapter.Requests.Count);

            // Step 1 request contains initial runtime context; Step 2 contains updated runtime context
            var step1Texts = adapter.Requests[0].Messages.OfType<UserMessage>()
                .SelectMany(m => m.Content.OfType<TextBlock>()).Select(b => b.Text).ToList();
            var step2Texts = adapter.Requests[1].Messages.OfType<UserMessage>()
                .SelectMany(m => m.Content.OfType<TextBlock>()).Select(b => b.Text).ToList();

            Assert.Contains(step1Texts, t => t.Contains($"Current working directory: {initialDir}", StringComparison.Ordinal));
            Assert.Contains(step2Texts, t => t.Contains($"Current working directory: {nextDir}", StringComparison.Ordinal));

            // External WorkingDirectoryService.SetAsync (e.g. from shell cd) also updates the agent's context section
            await wd.SetAsync(agent.Session, shellDir, "shell");
            var updatedAssembly = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent, Agent: agent));
            var updatedSection = Assert.Single(updatedAssembly.ContextSections);
            Assert.Equal($"Current working directory: {shellDir}", updatedSection.Content);

            // Changing to nonexistent path returns tool error cleanly
            var badChange = await tools.ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock("c-bad", "change_working_directory", """{"path":"no-such-dir"}""")],
                ScopeKey: agent,
                Agent: agent));
            Assert.True(badChange.Results[0].IsError);
            Assert.Equal(shellDir, wd.Get(agent.Session));
        }

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReadImageToolPlugin_ValidatesMagicBytes_ResolvesRelativePaths_AndWritesAttachments()
    {
        var workDir = Path.Combine(_tempDir, "work");
        var attachDir = Path.Combine(_tempDir, "attachments");
        Directory.CreateDirectory(workDir);

        // Create valid image payloads with misleading extensions to prove magic-byte detection
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
        byte[] gif87Bytes = [.."GIF87a"u8, 0x01, 0x00, 0x01, 0x00];
        byte[] gif89Bytes = [.."GIF89a"u8, 0x01, 0x00, 0x01, 0x00];
        byte[] webpBytes = [.."RIFF"u8, 0x24, 0x00, 0x00, 0x00, .."WEBP"u8, 0x56, 0x50, 0x38, 0x20];
        byte[] fakePngBytes = Encoding.UTF8.GetBytes("not actually a png file");
        byte[] oversizedPng = [.. pngBytes, .. new byte[300]];

        await File.WriteAllBytesAsync(Path.Combine(workDir, "photo.bin"), pngBytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "pic.txt"), jpegBytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "anim87.dat"), gif87Bytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "anim89.dat"), gif89Bytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "modern.img"), webpBytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "spoofed.png"), fakePngBytes);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "huge.png"), oversizedPng);

        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(workDir)).AwaitAsync();
        await root.Plugin(new ReadImageToolPlugin(), new Dictionary<string, object?>
        {
            ["attachmentsDirectory"] = attachDir,
            ["maxBytes"] = "128"
        }).AwaitAsync();

        var tools = root.Get(ToolsKeys.Tools);
        var agents = root.Get(AgentKeys.Agents);
        var resolved = await tools.ResolveAsync();
        var readTool = resolved.Get("read_image");
        Assert.NotNull(readTool);
        Assert.True(readTool!.IsConcurrencySafe(JsonDocument.Parse("""{"path":"photo.bin"}""").RootElement));

        await using var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "agent-img-1",
            Cwd: workDir));
        var agent = handle.Agent;

        var cases = new (string File, string ExpectedMime, string ExpectedExt, byte[] ExpectedBytes)[]
        {
            ("photo.bin", "image/png", ".png", pngBytes),
            ("pic.txt", "image/jpeg", ".jpg", jpegBytes),
            ("anim87.dat", "image/gif", ".gif", gif87Bytes),
            ("anim89.dat", "image/gif", ".gif", gif89Bytes),
            ("modern.img", "image/webp", ".webp", webpBytes),
        };

        foreach (var (file, expectedMime, expectedExt, expectedBytes) in cases)
        {
            var batch = await tools.ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock($"call-{file}", "read_image", new JsonObject { ["path"] = file }.ToJsonString())],
                ScopeKey: agent,
                Agent: agent));

            var res = Assert.Single(batch.Results);
            Assert.False(res.IsError);
            Assert.NotNull(res.CanonicalOutput);

            var attId = res.CanonicalOutput!.Value.GetProperty("attachmentId").GetString()!;
            Assert.StartsWith("att_", attId, StringComparison.Ordinal);
            Assert.EndsWith(expectedExt, attId, StringComparison.Ordinal);
            Assert.Equal(expectedMime, res.CanonicalOutput.Value.GetProperty("mediaType").GetString());
            Assert.Equal(expectedBytes.Length, res.CanonicalOutput.Value.GetProperty("byteLength").GetInt64());
            Assert.Equal(Path.Combine(workDir, file), res.CanonicalOutput.Value.GetProperty("path").GetString());

            Assert.Equal(2, res.Content.Count);
            var imgBlock = Assert.IsType<ImageBlock>(res.Content[0]);
            Assert.Equal(attId, imgBlock.AttachmentId);
            Assert.Equal(expectedMime, imgBlock.MediaType);
            var txtBlock = Assert.IsType<TextBlock>(res.Content[1]);
            Assert.Contains(attId, txtBlock.Text, StringComparison.Ordinal);

            var storedPath = Path.Combine(attachDir, attId);
            Assert.True(File.Exists(storedPath));
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(storedPath));
        }

        // Spoofed PNG extension fails magic byte validation
        var badMagic = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-spoof", "read_image", """{"path":"spoofed.png"}""")],
            ScopeKey: agent,
            Agent: agent));
        Assert.True(badMagic.Results[0].IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, badMagic.Results[0].Error?.Code);

        // Oversized file exceeds maxBytes (128)
        var tooBig = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-big", "read_image", """{"path":"huge.png"}""")],
            ScopeKey: agent,
            Agent: agent));
        Assert.True(tooBig.Results[0].IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, tooBig.Results[0].Error?.Code);

        // Nonexistent file returns error
        var missing = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-missing", "read_image", """{"path":"nope.png"}""")],
            ScopeKey: agent,
            Agent: agent));
        Assert.True(missing.Results[0].IsError);

        // Relative read_image tracks dynamic WorkingDirectoryService changes
        var subImgDir = Path.Combine(workDir, "nested-imgs");
        Directory.CreateDirectory(subImgDir);
        await File.WriteAllBytesAsync(Path.Combine(subImgDir, "inside.png"), pngBytes);
        await root.Get(WorkingDirectoryKeys.WorkingDirectory).SetAsync(agent.Session, subImgDir, "test");

        var afterCwdRes = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-sub-img", "read_image", """{"path":"inside.png"}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.False(afterCwdRes.IsError);
        Assert.Equal(Path.Combine(subImgDir, "inside.png"), afterCwdRes.CanonicalOutput!.Value.GetProperty("path").GetString());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ReadImageToolPlugin_DefaultsToDshHomeAttachmentsV1_AndWorksStandalone()
    {
        var fakeDshHome = Path.Combine(_tempDir, "dsh-home");
        var imgPath = Path.Combine(_tempDir, "standalone.png");
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
        await File.WriteAllBytesAsync(imgPath, pngBytes);

        var prevDshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        Environment.SetEnvironmentVariable("DSH_HOME", fakeDshHome);
        try
        {
            var root = new HarnessContext();
            await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
            await root.Plugin(new ToolsPlugin()).AwaitAsync();
            await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
            // Mount without WorkingDirectoryServicePlugin!
            await root.Plugin(new ReadImageToolPlugin(), null).AwaitAsync();

            var res = (await root.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock("c1", "read_image", new JsonObject { ["path"] = imgPath }.ToJsonString())]))).Results[0];

            Assert.False(res.IsError);
            var attId = res.CanonicalOutput!.Value.GetProperty("attachmentId").GetString()!;
            var expectedPath = Path.Combine(fakeDshHome, "attachments", "v1", attId);
            Assert.True(File.Exists(expectedPath));
            Assert.Equal(pngBytes, await File.ReadAllBytesAsync(expectedPath));

            await root.Fiber.DisposeAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("DSH_HOME", prevDshHome);
        }
    }

    [Fact]
    public async Task WorkingDirectoryService_PreCreationRpcSetAsync_PersistsAcrossSessionResumeWithoutToolCd()
    {
        var defaultDir = Path.Combine(_tempDir, "default-dir");
        var preCreatedDir = Path.Combine(_tempDir, "pre-created-rpc-dir");
        var sessionsDir = Path.Combine(_tempDir, "sessions");
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(preCreatedDir);
        Directory.CreateDirectory(sessionsDir);

        const string sessionId = "sess-pre-rpc-resume";

        // 1. Set working directory via IWorkingDirectoryService BEFORE creating session, then persist to JSONL.
        var root1 = new HarnessContext();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(sessionsDir)).AwaitAsync();
        await root1.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(defaultDir)).AwaitAsync();

        var seamWd1 = root1.Get(SdkServerSeamKeys.WorkingDirectory);
        var wd1 = root1.Get(WorkingDirectoryKeys.WorkingDirectory);
        var sessions1 = root1.Get(SessionKeys.Sessions);
        var persistence1 = root1.Get(PersistenceKeys.SessionPersistence);

        var setPath = await seamWd1.SetAsync(sessionId, preCreatedDir);
        Assert.Equal(preCreatedDir, setPath);

        // Session is created with defaultDir in Header.Cwd (simulating initialize.cwd) and gets a normal prompt without tool cd.
        var sess1 = sessions1.Create(sessionId, new CreateSessionOptions(Cwd: defaultDir));
        Assert.Equal(preCreatedDir, wd1.Get(sess1));
        sess1.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("m1", [new TextBlock("hello")], new UserMessageSource("sdk"))),
            new SurfaceIntent(SurfaceOp.Append));

        await using (var writeHandle = await persistence1.CreateAsync(new SessionHeader(sessionId, defaultDir)))
        {
            var events = sess1.SnapshotEvents();
            await writeHandle.AppendAsync(events);
            await writeHandle.FlushAsync();
        }
        await root1.Fiber.DisposeAsync();

        // 2. Resume in a fresh HarnessContext from JSONL without any intermediate tool cd.
        var root2 = new HarnessContext();
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(sessionsDir)).AwaitAsync();
        await root2.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(defaultDir)).AwaitAsync();

        var persistence2 = root2.Get(PersistenceKeys.SessionPersistence);
        var sessions2 = root2.Get(SessionKeys.Sessions);
        var wd2 = root2.Get(WorkingDirectoryKeys.WorkingDirectory);

        IReadOnlyList<SessionEvent> loadedEvents;
        SessionHeader header;
        await using (var readHandle = await persistence2.OpenAsync(sessionId, SessionAccess.Read))
        {
            var snap = await readHandle.ReadAsync();
            header = readHandle.Header;
            loadedEvents = snap.Events;
        }

        var resumed = sessions2.Create(sessionId, new CreateSessionOptions(Cwd: header.Cwd, Seed: loadedEvents, IsSeeded: true));
        Assert.Equal(preCreatedDir, wd2.ResolveLoggedDirectory(resumed));
        Assert.Equal(preCreatedDir, wd2.Get(resumed));

        await root2.Fiber.DisposeAsync();
    }
}
