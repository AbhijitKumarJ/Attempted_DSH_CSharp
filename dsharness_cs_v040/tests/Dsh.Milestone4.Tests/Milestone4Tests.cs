using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.Milestone4.Tests;

public sealed class Milestone4Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-m4-{Guid.NewGuid():N}");

    public Milestone4Tests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task SdkWire_InitializeGate_AndFullPromptRunOverPipelines()
    {
        // Phase 1: Raw HarnessClient verifies fail-closed initialize gate, ServerInfo identity,
        // streamed assistant events + idle status transition, and clean shutdown exit(0).
        var (serverCtx, clientPipeIn, clientPipeOut, exitedTcs) = await BootInMemorySdkServerAsync(
            new ScriptedAdapter("Hello from .NET 10 DSH SDK!"));

        await using (var client = new HarnessClient(new HarnessClientOptions(
            CustomPipeReader: clientPipeIn,
            CustomPipeWriter: clientPipeOut)))
        {
            // Prompt BEFORE initialize must be rejected fail-closed.
            var preInitErr = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.PromptAsync(new SessionPromptParams("s1", [])));
            Assert.Equal(-32002, preInitErr.Code);

            var init = await client.InitializeAsync(new InitializeParams(_tempDir, "mock", "mock-v1"));
            Assert.Equal(SdkProtocolConstants.ServerName, init.ServerInfo.Name);
            Assert.Equal(SdkProtocolConstants.ServerVersion, init.ServerInfo.Version);

            await using var sub = client.SubscribeSessionTree("s1");
            var receipt = await client.PromptAsync(new SessionPromptParams(
                "s1",
                [LosslessJson.SerializeToElement<ContentBlock>(new TextBlock("hi"))]));

            Assert.StartsWith("msg_", receipt.MessageId);

            var sawIdle = false;
            var sawAssistant = false;
            using var cts = new CancellationTokenSource(5_000);
            await foreach (var note in sub.ReadAllAsync(cts.Token))
            {
                if (note.Method == SdkMethods.SessionEvent)
                {
                    var ev = LosslessJson.Deserialize<SessionEventNotification>(note.Params!.Value);
                    if (ev.Event.Type == SessionEventTypes.AssistantMessage)
                        sawAssistant = true;
                }
                else if (note.Method == SdkMethods.SessionStatus)
                {
                    var st = LosslessJson.Deserialize<SessionStatusNotification>(note.Params!.Value);
                    if (st.Status == "idle" && sawAssistant)
                    {
                        sawIdle = true;
                        break;
                    }
                }
            }

            Assert.True(sawAssistant && sawIdle);

            // Shutdown flushes response, disposes root context, and invokes Exit(0).
            await client.CloseAsync();
            var exitCode = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, exitCode);
        }
        await serverCtx.Fiber.DisposeAsync();

        // Phase 2: Exercise DeepSeekHarness + HarnessSession end-to-end (CWD get/set, RunAsync, DisposeAsync).
        var (harnessServerCtx, hClientIn, hClientOut, hExitedTcs) = await BootInMemorySdkServerAsync(
            new ScriptedAdapter("Hello from DeepSeekHarness!"));

        await using (var harness = new DeepSeekHarness(
            new DeepSeekHarnessOptions(Cwd: _tempDir, Provider: "mock", Model: "mock-v1"),
            clientFactory: () => new HarnessClient(new HarnessClientOptions(
                CustomPipeReader: hClientIn,
                CustomPipeWriter: hClientOut))))
        {
            var session = harness.Session("s-harness");

            Assert.Equal(Path.GetFullPath(_tempDir), await session.GetWorkingDirectoryAsync());

            var run = await session.RunAsync("Say hello");
            Assert.Equal("s-harness", run.SessionId);
            Assert.StartsWith("msg_", run.MessageId);
            Assert.Equal("Hello from DeepSeekHarness!", run.FinalText);
            Assert.Equal("completed", run.TurnEndReason?.Kind);
            Assert.Contains(run.Events, e => e.Type == SessionEventTypes.AssistantMessage);
            Assert.Contains(run.Events, e => e.Type == SessionEventTypes.TurnEnd);

            var nestedDir = Path.Combine(_tempDir, "workspace");
            Directory.CreateDirectory(nestedDir);
            Assert.Equal(Path.GetFullPath(nestedDir), await session.SetWorkingDirectoryAsync(nestedDir));
            Assert.Equal(Path.GetFullPath(nestedDir), await session.GetWorkingDirectoryAsync());

            await harness.DisposeAsync();
            var hExitCode = await hExitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, hExitCode);
        }
        await harnessServerCtx.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SdkWire_BidirectionalApprovalAndUserQuestionCancellation()
    {
        var questionStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var questionCancelledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvalSeen = false;

        var (serverCtx, clientPipeIn, clientPipeOut, exitedTcs) = await BootInMemorySdkServerAsync(new ScriptedAdapter("ok"));

        await using var client = new HarnessClient(new HarnessClientOptions(
            CustomPipeReader: clientPipeIn,
            CustomPipeWriter: clientPipeOut,
            OnApprovalRequest: (req, _) =>
            {
                approvalSeen = req.ToolName == "bash";
                return Task.FromResult("allowed-once");
            },
            OnUserQuestion: async (_, ct) =>
            {
                questionStartedTcs.TrySetResult();
                // Hold until server cancels the question via user-question.cancelled.
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { questionCancelledTcs.TrySetResult(); throw; }
                return new SdkUserQuestionResult(Cancelled: true);
            }));

        await client.InitializeAsync(new InitializeParams(_tempDir, "mock", "mock-v1", ApprovalRequests: true));
        await client.PromptAsync(new SessionPromptParams("s-bridge", []));
        await client.WaitAsync("s-bridge");

        var agent = serverCtx.Get(AgentKeys.Agents).Get("s-bridge")!;

        // 1. Trigger server->client approval/request waterfall.
        var decision = await serverCtx.Root.Events.WaterfallAsync(
            SdkServerSeamKeys.ApprovalRequest,
            new ApprovalWaterfallPayload(agent, "bash", "c1", "Run shell", null, CancellationToken.None),
            () => ValueTask.FromResult<string?>("unavailable"));

        Assert.True(approvalSeen);
        Assert.Equal("allowed-once", decision);

        // 2. Trigger server->client user-question/ask and abort caller -> client observes user-question.cancelled.
        using var askCts = new CancellationTokenSource();
        var askTask = serverCtx.Root.Events.WaterfallAsync(
            SdkServerSeamKeys.UserQuestionRequest,
            new UserQuestionWaterfallPayload(agent, [new SdkUserQuestionItem("q1", "Continue?")], askCts.Token),
            () => ValueTask.FromResult<SdkUserQuestionResult?>(null));

        await questionStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await askCts.CancelAsync();
        await Assert.ThrowsAsync<HarnessException>(async () => await askTask);

        await questionCancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await client.CloseAsync();
        Assert.Equal(0, await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await serverCtx.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SdkWire_PersistedResume_RepairsCrashedSessionAndContinues()
    {
        // Seed a crashed session on disk (open turn/start with no turn/end).
        var seedCtx = new HarnessContext();
        await seedCtx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await seedCtx.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir)).AwaitAsync();
        var persist = seedCtx.Get(PersistenceKeys.SessionPersistence);
        await using (var h = await persist.CreateAsync(new SessionHeader("sess-resume-1", _tempDir)))
        {
            var s = Dsh.Core.Session.Session.CreateDetached("sess-resume-1", _tempDir);
            await h.AppendAsync([s.Append(SessionEventTypes.TurnStart, new TurnStartData(1))]);
            await h.FlushAsync();
        }
        await seedCtx.Fiber.DisposeAsync();

        // Boot SDK server with persistence mounted and call session/resume.
        var (serverCtx, clientPipeIn, clientPipeOut, exitedTcs) = await BootInMemorySdkServerAsync(
            new ScriptedAdapter("Resumed cleanly!"),
            persistenceDir: _tempDir);

        await using var client = new HarnessClient(new HarnessClientOptions(
            CustomPipeReader: clientPipeIn,
            CustomPipeWriter: clientPipeOut));

        await client.InitializeAsync(new InitializeParams(_tempDir, "mock", "mock-v1"));
        await client.ResumeAsync("sess-resume-1");

        var live = serverCtx.Get(SessionKeys.Sessions).Get("sess-resume-1")!;
        var repairedTypes = live.SnapshotEvents().Select(e => e.Type).ToArray();
        Assert.Equal([SessionEventTypes.TurnStart, SessionEventTypes.TurnEnd, SessionEventTypes.EndSeed], repairedTypes);

        // Continue running a new turn on the repaired session.
        await client.PromptAsync(new SessionPromptParams(
            "sess-resume-1",
            [LosslessJson.SerializeToElement<ContentBlock>(new TextBlock("Continue"))]));
        await client.WaitAsync("sess-resume-1");

        var postTurnEvents = live.SnapshotEvents();
        Assert.Contains(postTurnEvents, e =>
            e.Type == SessionEventTypes.AssistantMessage
            && LosslessJson.Deserialize<AssistantMessageEventData>(e.Data).Message.Content
                .OfType<TextBlock>()
                .Any(b => b.Text == "Resumed cleanly!"));

        await client.CloseAsync();
        Assert.Equal(0, await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await serverCtx.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ProcessTeardownLadder_EscalatesAndReapsStubbornChild()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"");
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;

        using var child = Process.Start(psi)!;
        await ProcessTeardownLadder.DisposeProcessAsync(child, eofGraceMs: 100, graceMs: 1_000);
        Assert.True(child.HasExited);
    }

    private static async Task<(HarnessContext Ctx, PipeReader ClientIn, PipeWriter ClientOut, TaskCompletionSource<int> Exited)>
        BootInMemorySdkServerAsync(ILlmAdapter adapter, string? persistenceDir = null)
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();

        if (persistenceDir is not null)
            await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(persistenceDir)).AwaitAsync();

        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();

        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], adapter);

        await root.Plugin(new SdkJsonRpcServerPlugin(), new SdkJsonRpcServerConfig(
            PipeReader: c2s.Reader,
            PipeWriter: s2c.Writer,
            Exit: code => exitedTcs.TrySetResult(code))).AwaitAsync();

        return (root, s2c.Reader, c2s.Writer, exitedTcs);
    }

    private sealed class ScriptedAdapter(string text) : ILlmAdapter
    {
        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            ValueTask.FromResult(new ResolvedModelInfo(model, ContextWindow: 32_000, DefaultMaxTokens: 2048));

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new BlockStartChunk(0, "text");
            yield return new TextDeltaChunk(0, text);
            yield return new BlockEndChunk(0, new TextBlock(text));
            yield return new UsageChunk(new TokenUsage(10, text.Length));
            yield return new FinishChunk(new StopFinish());
        }
    }
}
