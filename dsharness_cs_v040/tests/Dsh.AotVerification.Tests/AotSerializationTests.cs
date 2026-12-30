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
using Cordis.Net.Loader;
using Dsh.Cli;
using Dsh.Compaction.Basic;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Core.ToolExecutor.Ptc;
using Dsh.Core.Commands;
using Dsh.Interaction.UserQuestions;
using Dsh.Plan.Mode;
using Dsh.Subagent.Core;
using Dsh.Tool.Subagent;
using Dsh.Subagent.External;
using Dsh.Acp.Server;
using Dsh.Acp.Server.Mcp;
using Dsh.Workflow;
using Dsh.Goal;
using Dsh.Headless;
using Dsh.Fs;
using Dsh.Interaction.Approval;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Ptc.Runtime.Node;
using Dsh.Sandbox.Policy;
using Dsh.Sdk.App;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.Projection;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.Fs;
using Dsh.Tool.FsSearch;
using Dsh.Tool.ReadImage;
using Dsh.Tool.ShellPersistent;
using Xunit;

namespace Dsh.AotVerification.Tests;

public sealed partial class AotSerializationTests : IDisposable
{
    private readonly string _tempRoot;

    static AotSerializationTests()
    {
        LosslessJson.RegisterResolver(AgentJsonContext.Default);
        LosslessJson.RegisterResolver(AgentLoopJsonContext.Default);
        LosslessJson.RegisterResolver(JsonlPersistenceJsonContext.Default);
        LosslessJson.RegisterResolver(ProjectionJsonContext.Default);
        LosslessJson.RegisterResolver(CompactionJsonContext.Default);
        LosslessJson.RegisterResolver(SdkProtocolJsonContext.Default);
        LosslessJson.RegisterResolver(WorkingDirectoryJsonContext.Default);
        LosslessJson.RegisterResolver(PersistentShellJsonContext.Default);
        LosslessJson.RegisterResolver(ReadImageJsonContext.Default);
        LosslessJson.RegisterResolver(CliJsonContext.Default);
        LosslessJson.RegisterResolver(SandboxPolicyJsonContext.Default);
        LosslessJson.RegisterResolver(ApprovalJsonContext.Default);
        LosslessJson.RegisterResolver(ToolFsJsonContext.Default);
        LosslessJson.RegisterResolver(FsSearchJsonContext.Default);
        LosslessJson.RegisterResolver(PtcRuntimeJsonContext.Default);
        LosslessJson.RegisterResolver(PtcExecutorJsonContext.Default);
        LosslessJson.RegisterResolver(CommandsJsonContext.Default);
        LosslessJson.RegisterResolver(UserQuestionsJsonContext.Default);
        LosslessJson.RegisterResolver(PlanModeJsonContext.Default);
        LosslessJson.RegisterResolver(SubagentJsonContext.Default);
        LosslessJson.RegisterResolver(SubagentToolsJsonContext.Default);
        LosslessJson.RegisterResolver(AcpJsonContext.Default);
        LosslessJson.RegisterResolver(AcpServerJsonContext.Default);
        LosslessJson.RegisterResolver(McpJsonContext.Default);
        LosslessJson.RegisterResolver(WorkflowJsonContext.Default);
        LosslessJson.RegisterResolver(GoalJsonContext.Default);
        LosslessJson.RegisterResolver(HeadlessJsonContext.Default);
    }

    public AotSerializationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"dsh-aot-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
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

    private sealed record UnregisteredPoco(string Name, int Value);

    private sealed record PlainServicePoco(bool ExitedEarly);

    [Fact]
    public void ReflectionSerialization_IsDisabledByDefault_AndUnregisteredPocoFailsClosed()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);
        Assert.False(LosslessJson.Options.TryGetTypeInfo(typeof(UnregisteredPoco), out _));

        var exSnapshot = Assert.Throws<InvalidOperationException>(
            () => LosslessJson.Snapshot(new UnregisteredPoco("alpha", 42), "aot-guard"));
        Assert.IsType<NotSupportedException>(exSnapshot.InnerException);

        using var doc = JsonDocument.Parse("""{"name":"alpha","value":42}""");
        var payload = doc.RootElement.Clone();
        Assert.Throws<InvalidOperationException>(
            () => LosslessJson.Deserialize<UnregisteredPoco>(payload));
    }

    [Fact]
    public async Task AllShippedToolSchemas_ExportWithoutReflection_AndPreserveDescriptions()
    {
        var attachmentsDir = Path.Combine(_tempRoot, "attachments");
        var root = new HarnessContext();
        try
        {
            await root.Plugin(new SessionStorePlugin()).AwaitAsync();
            await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
            await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
            await root.Plugin(new ToolsPlugin()).AwaitAsync();
            await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(_tempRoot)).AwaitAsync();
            await root.Plugin(new WorkingDirectoryToolPlugin()).AwaitAsync();
            await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
            await root.Plugin(new BashToolPlugin()).AwaitAsync();
            await root.Plugin(new PwshToolPlugin()).AwaitAsync();
            await root.Plugin(new ReadImageToolPlugin(), new ReadImageConfig(attachmentsDir)).AwaitAsync();
            await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.WorkspaceWrite, _tempRoot)).AwaitAsync();
            await root.Plugin(new UserApprovalPlugin()).AwaitAsync();
            await root.Plugin(new SandboxedFileSystemPlugin()).AwaitAsync();
            await root.Plugin(new FsToolsPlugin()).AwaitAsync();
            await root.Plugin(new FsSearchToolsPlugin()).AwaitAsync();

            var tools = root.Get(ToolsKeys.Tools);
            var resolved = await tools.ResolveAsync();
            var schemas = resolved.ToSchemas().ToDictionary(s => s.Name, StringComparer.Ordinal);

            string[] expectedTools =
            [
                "get_working_directory",
                "change_working_directory",
                "bash",
                "pwsh",
                "read_image",
                "read",
                "write",
                "edit",
                "glob",
                "grep"
            ];

            foreach (var name in expectedTools)
                Assert.True(schemas.ContainsKey(name), $"Missing expected tool schema '{name}'.");

            var changeWdProps = schemas["change_working_directory"].Parameters.GetProperty("properties");
            Assert.Contains("Target directory path", changeWdProps.GetProperty("path").GetProperty("description").GetString());

            var bashProps = schemas["bash"].Parameters.GetProperty("properties");
            Assert.Contains("Shell command to execute", bashProps.GetProperty("command").GetProperty("description").GetString());

            var pwshProps = schemas["pwsh"].Parameters.GetProperty("properties");
            Assert.Contains("Shell command to execute", pwshProps.GetProperty("command").GetProperty("description").GetString());

            var readImgProps = schemas["read_image"].Parameters.GetProperty("properties");
            Assert.Contains("Path to a PNG, JPEG, GIF, or WebP image file", readImgProps.GetProperty("path").GetProperty("description").GetString());

            Assert.Contains("Path to the file to read", schemas["read"].Parameters.GetProperty("properties").GetProperty("path").GetProperty("description").GetString());
            Assert.Contains("Target file path", schemas["write"].Parameters.GetProperty("properties").GetProperty("path").GetProperty("description").GetString());
            Assert.Contains("Exact literal text", schemas["edit"].Parameters.GetProperty("properties").GetProperty("oldString").GetProperty("description").GetString());
            Assert.Contains("Glob pattern", schemas["glob"].Parameters.GetProperty("properties").GetProperty("pattern").GetProperty("description").GetString());
            Assert.Contains("Regular expression pattern", schemas["grep"].Parameters.GetProperty("properties").GetProperty("pattern").GetProperty("description").GetString());
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public async Task PtcRunCodeSchema_ExportsWithoutReflection_AndPreservesDescriptions()
    {
        var root = new HarnessContext();
        try
        {
            await root.Plugin(new SessionStorePlugin()).AwaitAsync();
            await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
            await root.Plugin(new ToolsPlugin()).AwaitAsync();
            await root.Plugin(new NodePtcRuntimePlugin()).AwaitAsync();
            await root.Plugin(new PtcToolExecutorPlugin()).AwaitAsync();

            var assembly = await root.Get(SystemPromptKeys.SystemPrompt).AssembleAsync();
            var schemas = assembly.Tools.ToDictionary(s => s.Name, StringComparer.Ordinal);
            Assert.Contains(PtcConstants.RunCodeToolName, schemas.Keys);

            var props = schemas[PtcConstants.RunCodeToolName].Parameters.GetProperty("properties");
            Assert.Contains("program to execute", props.GetProperty("code").GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains("human-readable summary", props.GetProperty("description").GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains("sandbox escalation", props.GetProperty("sandbox_permissions").GetProperty("description").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            await root.Fiber.DisposeAsync();
        }
    }

    [Fact]
    public void LosslessJson_RoundTripsAllContextsWithoutReflection()
    {
        // 1. LlmJsonContext: ContentBlock, Message, FinishReason, StreamChunk, AssistantStreamRecord
        ContentBlock[] blocks =
        [
            new TextBlock("hello"),
            new ReasoningBlock("thinking", "sig-1"),
            new ToolCallBlock("call_1", "bash", """{"command":"pwd"}"""),
            new ImageBlock("att_1.png", "image/png", Offloaded: false),
            new FileBlock("file_1", "notes.txt", "text/plain")
        ];
        foreach (var block in blocks)
        {
            var snap = LosslessJson.Snapshot(block, "content-block");
            Assert.True(snap.TryGetProperty("type", out _));
            var roundTripped = LosslessJson.Deserialize<ContentBlock>(snap);
            Assert.Equal(block, roundTripped);
        }

        Message msg = new AssistantMessage(
            "msg-1",
            [new TextBlock("done")],
            Interrupted: false,
            Usage: new TokenUsage(10, 5, 2, 1));
        var msgSnap = LosslessJson.Snapshot(msg, "message");
        Assert.Equal("assistant", msgSnap.GetProperty("role").GetString());
        var msgRt = LosslessJson.Deserialize<Message>(msgSnap);
        Assert.IsType<AssistantMessage>(msgRt);
        Assert.Equal("msg-1", msgRt.Id);

        FinishReason finish = new ErrorFinish(new LlmFailure(LlmFailureCodes.RateLimit, "slow down", Retryable: true, HttpStatus: 429));
        var finishSnap = LosslessJson.Snapshot(finish, "finish");
        Assert.Equal("error", finishSnap.GetProperty("kind").GetString());
        Assert.Equal(finish, LosslessJson.Deserialize<FinishReason>(finishSnap));

        StreamChunk chunk = new TextDeltaChunk(0, "abc");
        var chunkSnap = LosslessJson.Snapshot(chunk, "chunk");
        Assert.Equal("text-delta", chunkSnap.GetProperty("type").GetString());
        Assert.Equal(chunk, LosslessJson.Deserialize<StreamChunk>(chunkSnap));

        AssistantStreamRecord streamRec = new TextChunksRecord(100, 0, [0, 5], ["ab", "cd"]);
        var streamSnap = LosslessJson.Snapshot(streamRec, "stream-rec");
        Assert.Equal("text-chunks", streamSnap.GetProperty("type").GetString());
        var streamRt = Assert.IsType<TextChunksRecord>(LosslessJson.Deserialize<AssistantStreamRecord>(streamSnap));
        Assert.Equal(100, streamRt.Time0);
        Assert.Equal(["ab", "cd"], streamRt.Texts);

        // 2. SessionJsonContext: SessionEvent + SurfaceOp.Append + ReplaceSurfaceOp
        var appendSnap = LosslessJson.Snapshot(SurfaceOp.Append, "surface-append");
        Assert.Equal("append", appendSnap.GetProperty("op").GetString());
        Assert.IsType<AppendSurfaceOp>(LosslessJson.Deserialize<SurfaceOp>(appendSnap));

        var replaceOp = SurfaceOp.Replace(1, 3);
        var replaceSnap = LosslessJson.Snapshot(replaceOp, "surface-replace");
        Assert.Equal("replace", replaceSnap.GetProperty("op").GetString());
        Assert.Equal(replaceOp, LosslessJson.Deserialize<SurfaceOp>(replaceSnap));

        var userDataSnap = LosslessJson.Snapshot(new UserMessageEventData(
            new UserMessage("u1", [new TextBlock("hi")], new UserMessageSource("sdk"))), "user-data");
        var sessionEvent = new SessionEvent(1, 123456L, SessionEventTypes.UserMessage, userDataSnap, SurfaceOp.Append, [1]);
        var evSnap = LosslessJson.Snapshot(sessionEvent, "session-event");
        var evRt = LosslessJson.Deserialize<SessionEvent>(evSnap);
        Assert.Equal(1, evRt.Seq);
        Assert.Equal(SessionEventTypes.UserMessage, evRt.Type);
        Assert.IsType<AppendSurfaceOp>(evRt.SurfaceOp);

        // 3. AgentJsonContext: ModelSelection
        var modelSel = new ModelSelection("deepseek-official", "deepseek-chat", "medium");
        Assert.Equal(modelSel, LosslessJson.Deserialize<ModelSelection>(LosslessJson.Snapshot(modelSel, "model-sel")));

        // 4. AgentLoopJsonContext: AssistantAttemptData, InboxSpliceData
        var attempt = new AssistantAttemptData(1, 1, "att-1", [new RawStreamRecord(10, new BlockStartChunk(0, "text"))], new StopFinish(), new TokenUsage(12, 6));
        var attemptRt = LosslessJson.Deserialize<AssistantAttemptData>(LosslessJson.Snapshot(attempt, "attempt"));
        Assert.Equal("att-1", attemptRt.AttemptId);
        Assert.IsType<StopFinish>(attemptRt.Finish);

        var splice = new InboxSpliceData("nextTurn", 0, 1, [new UserMessage("u2", [new TextBlock("queued")], new UserMessageSource("inbox"))]);
        var spliceRt = LosslessJson.Deserialize<InboxSpliceData>(LosslessJson.Snapshot(splice, "splice"));
        Assert.Equal("nextTurn", spliceRt.Target);
        Assert.Single(spliceRt.Insert);

        // 5. JsonlPersistenceJsonContext: JsonlHeaderLine, SessionEvent
        var headerLine = new JsonlHeaderLine("header", new SessionHeader("sess-1", "/tmp/work"), 0);
        var headerLineRt = LosslessJson.Deserialize<JsonlHeaderLine>(LosslessJson.Snapshot(headerLine, "jsonl-header"));
        Assert.Equal("header", headerLineRt.Kind);
        Assert.Equal("sess-1", headerLineRt.Header.SessionId);

        // 6. ProjectionJsonContext: TurnBoundaryState, ProjectionCheckpoint
        var turnBoundary = new TurnBoundaryState(OpenTurn: 2, OpenStep: 1, LastTurn: 2);
        Assert.Equal(turnBoundary, LosslessJson.Deserialize<TurnBoundaryState>(LosslessJson.Snapshot(turnBoundary, "turn-boundary")));

        var rowVal = LosslessJson.Snapshot(turnBoundary, "row-val");
        var checkpoint = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["turnBoundary"] = new ProjectionCheckpointRow(1, 5, rowVal)
        });
        var checkpointRt = LosslessJson.Deserialize<ProjectionCheckpoint>(LosslessJson.Snapshot(checkpoint, "checkpoint"));
        Assert.True(checkpointRt.Rows.ContainsKey("turnBoundary"));
        Assert.Equal(5, checkpointRt.Rows["turnBoundary"].Seq);

        // 7. CompactionJsonContext: CompactionSummaryData, ContextPressureState
        var summaryData = new CompactionSummaryData(
            "cmp-1",
            [new TextBlock("summary")],
            new ShadowedRange(1, 4),
            [1, 2, 3, 4],
            120,
            "deepseek-official",
            "deepseek-chat");
        var summaryRt = LosslessJson.Deserialize<CompactionSummaryData>(LosslessJson.Snapshot(summaryData, "compaction-summary"));
        Assert.Equal("cmp-1", summaryRt.CompactionId);
        Assert.Equal(new ShadowedRange(1, 4), summaryRt.ShadowedRange);

        var pressure = new ContextPressureState(500, 420, new ShadowPriceClaim(1, 3, 200));
        Assert.Equal(pressure, LosslessJson.Deserialize<ContextPressureState>(LosslessJson.Snapshot(pressure, "pressure")));

        // 8. SdkProtocolJsonContext: SessionEventNotification, JsonRpcRequestFrame
        var note = new SessionEventNotification("sess-1", sessionEvent);
        var noteRt = LosslessJson.Deserialize<SessionEventNotification>(LosslessJson.Snapshot(note, "sdk-note"));
        Assert.Equal("sess-1", noteRt.SessionId);
        Assert.Equal(sessionEvent.Seq, noteRt.Event.Seq);

        var rpcReq = new JsonRpcRequestFrame("2.0", "req-1", SdkMethods.Initialize, LosslessJson.Snapshot(EmptyJsonObject.Instance, "empty"));
        var rpcReqRt = LosslessJson.Deserialize<JsonRpcRequestFrame>(LosslessJson.Snapshot(rpcReq, "rpc-req"));
        Assert.Equal("req-1", rpcReqRt.Id);
        Assert.Equal(SdkMethods.Initialize, rpcReqRt.Method);

        // 9. WorkingDirectoryJsonContext
        var wdChanged = new WorkingDirectoryChangedData("/tmp/a", "tool");
        Assert.Equal(wdChanged, LosslessJson.Deserialize<WorkingDirectoryChangedData>(LosslessJson.Snapshot(wdChanged, "wd-changed")));
        var chArgs = new ChangeWorkingDirectoryArgs("../b");
        Assert.Equal(chArgs, LosslessJson.Deserialize<ChangeWorkingDirectoryArgs>(LosslessJson.Snapshot(chArgs, "wd-args")));

        // 10. PersistentShellJsonContext
        var shellArgs = new ShellCommandArgs("echo hi", 5000);
        Assert.Equal(shellArgs, LosslessJson.Deserialize<ShellCommandArgs>(LosslessJson.Snapshot(shellArgs, "shell-args")));
        var shellRes = new ShellExecutionResult(0, "hi\n", "", "/tmp");
        Assert.Equal(shellRes, LosslessJson.Deserialize<ShellExecutionResult>(LosslessJson.Snapshot(shellRes, "shell-res")));

        // 11. ReadImageJsonContext
        var imgArgs = new ReadImageArgs("sample.png");
        Assert.Equal(imgArgs, LosslessJson.Deserialize<ReadImageArgs>(LosslessJson.Snapshot(imgArgs, "img-args")));
        var imgOut = new ReadImageOutput("att_1.png", "image/png", 67, "/tmp/sample.png");
        Assert.Equal(imgOut, LosslessJson.Deserialize<ReadImageOutput>(LosslessJson.Snapshot(imgOut, "img-out")));

        // 12. CliJsonContext: ProfileManifest
        var manifest = new ProfileManifest(["dsh-sdk-minimal"]);
        var manifestRt = LosslessJson.Deserialize<ProfileManifest>(LosslessJson.Snapshot(manifest, "manifest"));
        Assert.Equal(["dsh-sdk-minimal"], manifestRt.Bundles);

        // 13. SandboxPolicyJsonContext
        var modeEvent = new SandboxModeEventData("workspace-write");
        Assert.Equal(modeEvent, LosslessJson.Deserialize<SandboxModeEventData>(LosslessJson.Snapshot(modeEvent, "sandbox-mode")));

        // 14. ApprovalJsonContext
        var approvalRequested = new ApprovalRequestedEventData("write", "c1", "approve it");
        Assert.Equal(approvalRequested, LosslessJson.Deserialize<ApprovalRequestedEventData>(LosslessJson.Snapshot(approvalRequested, "approval-requested")));
        var approvalDecided = new ApprovalDecidedEventData("write", "c1", "allowed-once");
        Assert.Equal(approvalDecided, LosslessJson.Deserialize<ApprovalDecidedEventData>(LosslessJson.Snapshot(approvalDecided, "approval-decided")));

        // 15. ToolFsJsonContext
        var readArgs = new ReadFileArgs("app.cs", 2, 10);
        Assert.Equal(readArgs, LosslessJson.Deserialize<ReadFileArgs>(LosslessJson.Snapshot(readArgs, "read-args")));
        var writeArgs = new WriteFileArgs("app.cs", "content", "danger-full-access", "because");
        Assert.Equal(writeArgs, LosslessJson.Deserialize<WriteFileArgs>(LosslessJson.Snapshot(writeArgs, "write-args")));
        var editArgs = new EditFileArgs("app.cs", "old", "new", true);
        Assert.Equal(editArgs, LosslessJson.Deserialize<EditFileArgs>(LosslessJson.Snapshot(editArgs, "edit-args")));
        var editMeta = new EditPresentationMeta("app.cs", 1, 3, "@@ line 3 @@");
        Assert.Equal(editMeta, LosslessJson.Deserialize<EditPresentationMeta>(LosslessJson.Snapshot(editMeta, "edit-meta")));

        // 16. FsSearchJsonContext
        var globArgs = new GlobArgs("**/*.cs", "src", 50);
        Assert.Equal(globArgs, LosslessJson.Deserialize<GlobArgs>(LosslessJson.Snapshot(globArgs, "glob-args")));
        var grepArgs = new GrepArgs("needle", "src", "*.cs", true, true, 25);
        Assert.Equal(grepArgs, LosslessJson.Deserialize<GrepArgs>(LosslessJson.Snapshot(grepArgs, "grep-args")));
        var grepMatch = new GrepMatch("src/app.cs", 3, "needle");
        Assert.Equal(grepMatch, LosslessJson.Deserialize<GrepMatch>(LosslessJson.Snapshot(grepMatch, "grep-match")));

        // 17. PtcRuntimeJsonContext + PtcExecutorJsonContext
        var runSandbox = new PtcRunSandbox("workspace-write", Denied: true, Enforcement: "partial");
        Assert.Equal(runSandbox, LosslessJson.Deserialize<PtcRunSandbox>(LosslessJson.Snapshot(runSandbox, "ptc-sandbox")));
        var runResult = new PtcRunResult(["hello"], Value: JsonDocument.Parse("{\"ok\":true}").RootElement.Clone(), Sandbox: runSandbox);
        var runResultRt = LosslessJson.Deserialize<PtcRunResult>(LosslessJson.Snapshot(runResult, "ptc-result"));
        Assert.True(runResultRt.Value?.GetProperty("ok").GetBoolean());
        Assert.Equal("partial", runResultRt.Sandbox?.Enforcement);

        var runArgs = new RunCodeArgs("return 1;", "One", 5_000, "workspace-write", "because");
        Assert.Equal(runArgs, LosslessJson.Deserialize<RunCodeArgs>(LosslessJson.Snapshot(runArgs, "run-code-args")));
        var dispatchData = new PtcDispatchEventData("parent", "parent:ptc:1", "echo",
            JsonDocument.Parse("{\"value\":\"x\"}").RootElement.Clone(), false, [new Dsh.Llm.Core.TextBlock("ok")]);
        var dispatchRt = LosslessJson.Deserialize<PtcDispatchEventData>(LosslessJson.Snapshot(dispatchData, "ptc-dispatch"));
        Assert.Equal("parent:ptc:1", dispatchRt.SubCallId);

        // 18. Interactive collaboration contexts
        var runEvent = new CommandRunEventData("cmd_1", "plan", "/plan");
        Assert.Equal(runEvent, LosslessJson.Deserialize<CommandRunEventData>(LosslessJson.Snapshot(runEvent, "cmd-run")));
        var doneEvent = new CommandDoneEventData("cmd_1", "success", "Plan mode entered.");
        Assert.Equal(doneEvent, LosslessJson.Deserialize<CommandDoneEventData>(LosslessJson.Snapshot(doneEvent, "cmd-done")));

        var planEvent = new PlanModeEventData(true);
        Assert.Equal(planEvent, LosslessJson.Deserialize<PlanModeEventData>(LosslessJson.Snapshot(planEvent, "plan-mode")));
        var exitArgs = new ExitPlanModeArgs("# Plan\n\n- Step");
        Assert.Equal(exitArgs, LosslessJson.Deserialize<ExitPlanModeArgs>(LosslessJson.Snapshot(exitArgs, "exit-plan-args")));

        var askArgs = new AskUserQuestionToolArgs(
            [new AskQuestionItemInput("fmt", "Format?", Options: [new AskQuestionOptionInput("JSON")])]);
        var askRt = LosslessJson.Deserialize<AskUserQuestionToolArgs>(LosslessJson.Snapshot(askArgs, "ask-args"));
        Assert.Equal("fmt", askRt.Questions[0].Id);
        Assert.Equal("JSON", askRt.Questions[0].Options![0].Label);
        var intent = new SdkUserQuestionIntent("plan-review", "Approve", "c1");
        Assert.Equal(intent, LosslessJson.Deserialize<SdkUserQuestionIntent>(LosslessJson.Snapshot(intent, "uq-intent")));
        var answer = new SdkUserQuestionAnswerItem("fmt", ["JSON"]);
        var answerRt = LosslessJson.Deserialize<SdkUserQuestionAnswerItem>(LosslessJson.Snapshot(answer, "uq-answer"));
        Assert.Equal("fmt", answerRt.Id);
        Assert.Equal("JSON", Assert.Single(answerRt.Selected));

        // 19. Subagent contexts
        var catalogEntry = new SubagentCatalogEntry("sub_1", "root-1", "spawn", "local", 1, "worker");
        var catalogRt = LosslessJson.Deserialize<SubagentCatalogEntry>(LosslessJson.Snapshot(catalogEntry, "sub-catalog"));
        Assert.Equal("sub_1", catalogRt.ChildId);
        Assert.Equal("worker", catalogRt.Label);
        var delegateArgs = new DelegateSubagentArgs("Do work", "worker", AllowedTools: ["read"]);
        var delegateRt = LosslessJson.Deserialize<DelegateSubagentArgs>(LosslessJson.Snapshot(delegateArgs, "delegate-args"));
        Assert.Equal("Do work", delegateRt.Task);
        Assert.Equal("read", Assert.Single(delegateRt.AllowedTools!));
        var withSchema = new DelegateSubagentArgs(
            "task",
            OutputSchema: JsonDocument.Parse("""{"type":"object"}""").RootElement);
        var withSchemaRt = LosslessJson.Deserialize<DelegateSubagentArgs>(
            LosslessJson.Snapshot(withSchema, "delegate-schema-args"));
        Assert.Equal("object", withSchemaRt.OutputSchema?.GetProperty("type").GetString());

        // 20. ACP wire context
        var acpEnvelope = new AcpRpcRequestEnvelope("2.0", 7, "initialize");
        var acpRt = LosslessJson.Deserialize<AcpRpcRequestEnvelope>(
            LosslessJson.Snapshot(acpEnvelope, "acp-request"));
        Assert.Equal(7, acpRt.Id);
        Assert.Equal("initialize", acpRt.Method);

        // 21. ACP server context
        var acpServerNote = new AcpJsonRpcNotification("2.0", AcpMethods.SessionUpdate);
        var acpServerRt = LosslessJson.Deserialize<AcpJsonRpcNotification>(
            LosslessJson.Snapshot(acpServerNote, "acp-server-note"));
        Assert.Equal(AcpMethods.SessionUpdate, acpServerRt.Method);

        // 22. ACP MCP wire context
        var mcpRequest = new McpRpcRequest("2.0", 9, McpMethods.ToolsList);
        var mcpRt = LosslessJson.Deserialize<McpRpcRequest>(
            LosslessJson.Snapshot(mcpRequest, "mcp-request"));
        Assert.Equal(9, mcpRt.Id);
        Assert.Equal(McpMethods.ToolsList, mcpRt.Method);

        var mcpWire = new McpToolWireOutput(null, [new TextBlock("ok")], false);
        var mcpWireRt = LosslessJson.Deserialize<McpToolWireOutput>(
            LosslessJson.Snapshot(mcpWire, "mcp-wire-output"));
        Assert.Equal("ok", Assert.IsType<TextBlock>(Assert.Single(mcpWireRt.Content)).Text);

        // 23. Workflow context
        var wfMeta = new WorkflowMeta("review-flow", "Review code", Phases: [new WorkflowPhase("analyze")]);
        var wfRt = LosslessJson.Deserialize<WorkflowMeta>(LosslessJson.Snapshot(wfMeta, "workflow-meta"));
        Assert.Equal("review-flow", wfRt.Name);
        Assert.Equal("analyze", Assert.Single(wfRt.Phases!).Title);

        // 24. Goal context
        var goalRef = new GoalRef("goal_test", 3);
        var goalRt = LosslessJson.Deserialize<GoalRef>(LosslessJson.Snapshot(goalRef, "goal-ref"));
        Assert.Equal(3, goalRt.Revision);
    }

    [Fact]
    public void ExpressionEvaluator_UsesIExpressionServiceReaderWithoutReflection_AndRejectsPlainPoco()
    {
        var startupInfo = new SdkAppStartupInfo("deepseek-chat", 4096, "medium", ExitedEarly: true);
        var plainPoco = new PlainServicePoco(ExitedEarly: true);

        var evalCtx = new ExpressionEvalContext(
            DshHome: _tempRoot,
            WorkingDirectory: _tempRoot,
            Environment: new Dictionary<string, string>(StringComparer.Ordinal),
            ResolveService: name => name switch
            {
                "sdkAppStartup" => startupInfo,
                "plainService" => plainPoco,
                _ => null
            });

        var exitedEarly = ExpressionEvaluator.EvaluateExpression(
            new ConfigExpression("!ctx", "sdkAppStartup.exitedEarly"),
            evalCtx);
        Assert.Equal(true, exitedEarly);

        var model = ExpressionEvaluator.EvaluateExpression(
            new ConfigExpression("!expr", "ctx.sdkAppStartup.model ?? 'fallback'"),
            evalCtx);
        Assert.Equal("deepseek-chat", model);

        var ex = Assert.Throws<NotSupportedException>(() =>
            ExpressionEvaluator.EvaluateExpression(
                new ConfigExpression("!ctx", "plainService.exitedEarly"),
                evalCtx));
        Assert.Contains("IExpressionServiceReader", ex.Message);
    }

    [Fact]
    public async Task NativeAotBinary_CliAndLiveStdioJsonRpcTurn_ExecuteWithoutManagedRuntime()
    {
        var aotBinary = await ResolveOrPublishNativeAotBinaryAsync();
        Assert.True(File.Exists(aotBinary), $"NativeAOT binary does not exist at '{aotBinary}'.");

        if (OperatingSystem.IsLinux())
        {
            var magic = new byte[4];
            await using (var fs = File.OpenRead(aotBinary))
            {
                var read = await fs.ReadAsync(magic);
                Assert.Equal(4, read);
            }
            Assert.Equal([(byte)0x7F, (byte)'E', (byte)'L', (byte)'F'], magic);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(aotBinary)!, "dsh.dll")),
                "Expected self-contained NativeAOT binary without managed dsh.dll alongside it.");
        }

        var dshHome = Path.Combine(_tempRoot, "dsh-home");
        var workspace = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(workspace);

        // 1. --version
        var (verCode, verOut, verErr) = await RunBinaryAsync(aotBinary, ["--version"], dshHome, workspace);
        Assert.Equal(0, verCode);
        Assert.Equal(string.Empty, verErr);
        Assert.Equal("dsh 0.1.0", verOut.Trim());

        // 2. --profile sdk-minimal --dump-config
        var (dumpCode, dumpOut, dumpErr) = await RunBinaryAsync(
            aotBinary,
            ["--profile", "sdk-minimal", "--dump-config"],
            dshHome,
            workspace);
        Assert.Equal(0, dumpCode);
        Assert.Equal(string.Empty, dumpErr);
        Assert.Contains("@dsh/sdk-app", dumpOut);
        Assert.DoesNotContain("@dsh/llm-deepseek-api-key", dumpOut);
        Assert.DoesNotContain("providerName: deepseek-official", dumpOut);

        // 2a. Explicit --provider selection mounts generic OpenAI, Anthropic, or opt-in DeepSeek
        var (oaCode, oaOut, oaErr) = await RunBinaryAsync(
            aotBinary,
            ["--profile", "sdk-minimal", "--provider", "openai", "--dump-config"],
            dshHome,
            workspace);
        Assert.Equal(0, oaCode);
        Assert.Equal(string.Empty, oaErr);
        Assert.Contains("@dsh/llm-openai-compatible", oaOut);

        var (anCode, anOut, anErr) = await RunBinaryAsync(
            aotBinary,
            ["--profile", "sdk-minimal", "--provider", "anthropic", "--dump-config"],
            dshHome,
            workspace);
        Assert.Equal(0, anCode);
        Assert.Equal(string.Empty, anErr);
        Assert.Contains("@dsh/llm-anthropic-compatible", anOut);

        var (dsCode, dsOut, dsErr) = await RunBinaryAsync(
            aotBinary,
            ["--profile", "sdk-minimal", "--provider", "deepseek", "--dump-config"],
            dshHome,
            workspace);
        Assert.Equal(0, dsCode);
        Assert.Equal(string.Empty, dsErr);
        Assert.Contains("providerName: deepseek-official", dsOut);

        // 2b. --profile sdk --dump-config (dsh-base + dsh-sdk-app)
        var (sdkDumpCode, sdkDumpOut, sdkDumpErr) = await RunBinaryAsync(
            aotBinary,
            ["--profile", "sdk", "--dump-config"],
            dshHome,
            workspace);
        Assert.Equal(0, sdkDumpCode);
        Assert.Equal(string.Empty, sdkDumpErr);
        Assert.Contains("@dsh/tool-fs", sdkDumpOut);
        Assert.Contains("@dsh/sandbox-policy", sdkDumpOut);
        Assert.Contains("@dsh/tool-fs-search", sdkDumpOut);
        Assert.Contains("@dsh/sandbox-local", sdkDumpOut);
        Assert.Contains("@dsh/commands", sdkDumpOut);
        Assert.Contains("@dsh/user-questions", sdkDumpOut);
        Assert.Contains("@dsh/tool-ask-user", sdkDumpOut);
        Assert.Contains("@dsh/plan-mode", sdkDumpOut);
        Assert.Contains("@dsh/subagent", sdkDumpOut);
        Assert.Contains("@dsh/tool-subagent", sdkDumpOut);
        Assert.Contains("@dsh/tool-subagent-control", sdkDumpOut);
        Assert.Contains("@dsh/subagent-acp", sdkDumpOut);
        Assert.Contains("@dsh/subagent-subprocess", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-workflow-ptc", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-tool-workflow", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-goal", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-goal-round-driver", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-tool-goal", sdkDumpOut);
        Assert.Contains("@deepseek-ai/dsh-command-goal", sdkDumpOut);

        // 3. Live stdio JSON-RPC turn on --profile sdk: exercises the new dsh-base tool DTOs,
        // their source-generated contexts, config expressions and plugin wiring inside the
        // trimmed NativeAOT process (not just in the managed test host).
        await File.WriteAllTextAsync(Path.Combine(workspace, "aot.txt"), "aot-marker\n");
        var stepIndex = 0;
        var toolOutputs = new List<string>();

        await using var mockServer = new MockAnthropicSseServer((requestJson, _) =>
        {
            var idx = Interlocked.Increment(ref stepIndex) - 1;
            var messages = requestJson.GetProperty("messages");
            var lastText = messages[messages.GetArrayLength() - 1].GetRawText();
            if (idx > 0)
                toolOutputs.Add(lastText);

            return idx switch
            {
                0 => BuildToolUseSse("call_aot_read", "read", new JsonObject { ["path"] = "aot.txt" }),
                1 => BuildToolUseSse("call_aot_glob", "glob", new JsonObject { ["pattern"] = "**/*.txt" }),
                2 => BuildToolUseSse("call_aot_grep", "grep", new JsonObject { ["pattern"] = "aot-marker" }),
                _ => BuildTextSse("NativeAOT sdk E2E complete.")
            };
        });

        var env = BuildCleanChildEnvironment(dshHome, mockServer.BaseUrl);
        var clientOpts = new HarnessClientOptions(
            ExecutablePath: aotBinary,
            LaunchArguments: ["--profile", "sdk", "--provider", "deepseek"],
            DshHome: dshHome,
            ProcessCwd: workspace,
            Environment: env,
            InitializeTimeoutMs: 15_000,
            RequestTimeoutMs: 30_000);

        await using var harness = new DeepSeekHarness(new DeepSeekHarnessOptions(
            Cwd: workspace,
            Provider: "deepseek-official",
            Model: "deepseek-v4-flash",
            ClientOptions: clientOpts));

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await harness.StartAsync(testCts.Token);

        var sessionId = $"aot-e2e-{Guid.NewGuid():N}";
        var result = await harness.Session(sessionId)
            .RunAsync("Run read, glob and grep in the sdk profile.", testCts.Token);

        Assert.NotNull(result.TurnEndReason);
        Assert.Equal("completed", result.TurnEndReason!.Kind);
        Assert.Equal("NativeAOT sdk E2E complete.", result.FinalText);
        Assert.True(toolOutputs.Count >= 3, $"Expected 3 tool results, got {toolOutputs.Count}.");
        Assert.Contains("aot-marker", toolOutputs[0], StringComparison.Ordinal);
        Assert.Contains("aot.txt", toolOutputs[1], StringComparison.Ordinal);
        Assert.Contains("aot.txt", toolOutputs[2], StringComparison.Ordinal);

        await harness.CloseAsync();
        Assert.Equal(0, harness.Client.ExitCode);
        Assert.Empty(mockServer.Errors);
    }

    [Fact]
    public async Task WindowsAclTrampoline_FailsClosedOnNonWindows()
    {
        if (OperatingSystem.IsWindows()) return;

        var binary = await ResolveOrPublishNativeAotBinaryAsync();
        var dshHome = Path.Combine(_tempRoot, "trampoline-home");
        Directory.CreateDirectory(dshHome);
        var (code, _, stderr) = await RunBinaryAsync(binary, ["--windows-acl-run", "--", "true"], dshHome, _tempRoot);

        Assert.Equal(127, code);
        Assert.Contains("only supported on Windows", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NativeAot_AcpProfile_DumpConfigContainsAcpPlugins()
    {
        var binary = await ResolveOrPublishNativeAotBinaryAsync();
        var home = Path.Combine(_tempRoot, "acp-home");
        Directory.CreateDirectory(home);
        var (code, stdout, stderr) = await RunBinaryAsync(
            binary, ["--profile", "acp", "--dump-config"], home, _tempRoot);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("@dsh/acp-app-startup", stdout, StringComparison.Ordinal);
        Assert.Contains("@dsh/acp-server", stdout, StringComparison.Ordinal);
        Assert.Contains("@deepseek-ai/dsh-acp-mcp-binder", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NativeAot_HeadlessProfile_DumpConfigContainsHeadlessPlugins()
    {
        var binary = await ResolveOrPublishNativeAotBinaryAsync();
        var home = Path.Combine(_tempRoot, "headless-home");
        Directory.CreateDirectory(home);
        var (code, stdout, stderr) = await RunBinaryAsync(
            binary, ["--profile", "headless", "--dump-config"], home, _tempRoot);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("headless-startup", stdout, StringComparison.Ordinal);
        Assert.Contains("headless-runner", stdout, StringComparison.Ordinal);
    }

    private async Task<string> ResolveOrPublishNativeAotBinaryAsync()
    {
        var exeName = OperatingSystem.IsWindows() ? "dsh.exe" : "dsh";
        var envOverride = Environment.GetEnvironmentVariable("DSH_AOT_BINARY");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
            return Path.GetFullPath(envOverride);

        var repoRoot = FindRepoRoot();
        var prebuilt = Path.Combine(repoRoot, "artifacts", "aot", exeName);
        if (File.Exists(prebuilt))
            return prebuilt;

        if (!OperatingSystem.IsLinux())
            throw new InvalidOperationException($"NativeAOT binary not found at '{prebuilt}' and on-demand publish helper is configured for Linux.");

        var publishDir = Path.Combine(_tempRoot, "aot-publish");
        var libPathDir = Path.Combine(_tempRoot, "lib-symlinks");
        Directory.CreateDirectory(publishDir);
        Directory.CreateDirectory(libPathDir);

        CreateLinuxLinkerSymlinks(libPathDir);

        var cliProject = Path.Combine(repoRoot, "src", "Dsh.Cli", "Dsh.Cli.csproj");
        var rid = File.Exists("/usr/lib/dotnet/library-packs/Microsoft.DotNet.ILCompiler.10.0.15.nupkg")
            ? "ubuntu.24.04-x64"
            : "linux-x64";

        var publishArgs = new List<string>
        {
            "publish",
            cliProject,
            "-c", "Release",
            "-r", rid,
            $"-p:RuntimeIdentifier={rid}",
            "-p:TreatWarningsAsErrors=true",
            "-o", publishDir
        };

        var userCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var sharedNugetHome = Path.Combine(Path.GetTempPath(), "dsh-nuget-home");
        var sharedNugetPkgs = Path.Combine(Path.GetTempPath(), "dsh-nuget-packages");
        var useOfflineSandboxCache = Directory.Exists("/usr/lib/dotnet/library-packs") && Directory.Exists(userCache);
        if (useOfflineSandboxCache)
        {
            Directory.CreateDirectory(sharedNugetHome);
            Directory.CreateDirectory(sharedNugetPkgs);
            var nugetConfigPath = Path.Combine(_tempRoot, "nuget-offline.config");
            var configXml = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="local-cache" value="{userCache}" />
                    <add key="dotnet-packs" value="/usr/lib/dotnet/library-packs" />
                  </packageSources>
                </configuration>
                """;
            await File.WriteAllTextAsync(nugetConfigPath, configXml);
            publishArgs.Add("--configfile");
            publishArgs.Add(nugetConfigPath);
        }

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in publishArgs)
            psi.ArgumentList.Add(arg);

        if (useOfflineSandboxCache)
        {
            psi.Environment["HOME"] = sharedNugetHome;
            psi.Environment["NUGET_PACKAGES"] = sharedNugetPkgs;
        }
        var existingLibPath = Environment.GetEnvironmentVariable("LIBRARY_PATH");
        psi.Environment["LIBRARY_PATH"] = string.IsNullOrEmpty(existingLibPath)
            ? libPathDir
            : $"{libPathDir}:{existingLibPath}";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet publish.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await proc.WaitForExitAsync(cts.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(proc.ExitCode == 0, $"NativeAOT publish failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        return Path.Combine(publishDir, exeName);
    }

    private static void CreateLinuxLinkerSymlinks(string libPathDir)
    {
        const string multiarchDir = "/lib/x86_64-linux-gnu";
        if (!Directory.Exists(multiarchDir))
            return;

        (string Link, string Target)[] links =
        [
            ("libssl.so", Path.Combine(multiarchDir, "libssl.so.3")),
            ("libcrypto.so", Path.Combine(multiarchDir, "libcrypto.so.3")),
            ("libbrotlienc.so", Path.Combine(multiarchDir, "libbrotlienc.so.1")),
            ("libbrotlidec.so", Path.Combine(multiarchDir, "libbrotlidec.so.1")),
            ("libbrotlicommon.so", Path.Combine(multiarchDir, "libbrotlicommon.so.1"))
        ];

        foreach (var (link, target) in links)
        {
            if (File.Exists(target) && !File.Exists(Path.Combine(multiarchDir, link)))
                File.CreateSymbolicLink(Path.Combine(libPathDir, link), target);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dsh.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing Dsh.slnx.");
    }

    private static Dictionary<string, string?> BuildCleanChildEnvironment(string dshHome, string mockBaseUrl)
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
        env["DSH_HOME"] = dshHome;
        env["DEEPSEEK_API_KEY"] = "test-api-key";
        env["DEEPSEEK_BASE_URL"] = $"{mockBaseUrl}/anthropic";
        env["DSH_SYSTEM_PROMPT"] = "You are running in a NativeAOT E2E test.";
        return env;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunBinaryAsync(
        string executablePath,
        IReadOnlyList<string> args,
        string dshHome,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["DSH_HOME"] = dshHome;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{executablePath}'.");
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
