using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Fs;
using Dsh.Interaction.Approval;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;
using Dsh.Sdk.Server;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.Fs;
using Dsh.Tool.FsSearch;
using Xunit;

namespace Dsh.BaseTools.Tests;

public sealed class BaseToolsAndApprovalTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix = "dsh-base")
    {
        // WritableRoots intentionally includes the platform temp directory; place test fixtures
        // outside it so "outside the workspace" really is outside every writable root.
        var dir = Path.Combine(FindRepoRoot(), "artifacts", "test-tmp", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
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

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    [Fact]
    public async Task WorkspaceWrite_DeniesOutsideWrite_ThenAllowsOneTimeApprovedEscalation()
    {
        var tempRoot = CreateTempDir("dsh-base-esc");
        var workspace = Path.Combine(tempRoot, "workspace");
        var outside = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);

        var root = await BootBaseAsync(workspace, SandboxMode.WorkspaceWrite);
        await using var rootFiber = root.Fiber;

        var approvals = new List<ApprovalWaterfallPayload>();
        var nextDecision = "rejected";
        await using var approvalSub = root.On<ApprovalWaterfallPayload, string?>(
            SdkServerSeamKeys.ApprovalRequest,
            (payload, _) =>
            {
                approvals.Add(payload);
                return ValueTask.FromResult<string?>(nextDecision);
            },
            new EventOptions(Global: true));

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-sandbox", Cwd: workspace));
        var tools = root.Get(ToolsKeys.Tools);
        var outsideFile = Path.Combine(outside, "note.txt");

        // 1. Ordinary write outside the workspace fails closed.
        var res1 = await ExecuteAsync(tools, handle.Agent, "c1", "write",
            $$"""{"path":{{Json(outsideFile)}},"content":"blocked"}""");
        Assert.True(res1.IsError);
        Assert.Equal(FsErrorCodes.SandboxDenied, res1.Error?.Code);
        Assert.False(File.Exists(outsideFile));

        // 2. Rejected escalation returns APPROVAL_REJECTED and never mutates the file.
        var res2 = await ExecuteAsync(tools, handle.Agent, "c2", "write",
            $$"""{"path":{{Json(outsideFile)}},"content":"nope","sandboxPermissions":"danger-full-access","justification":"Need external config"}""");
        Assert.True(res2.IsError);
        Assert.Equal(ToolErrorCodes.ApprovalRejected, res2.Error?.Code);
        Assert.Single(approvals);
        Assert.Contains("Need external config", approvals[0].Reason, StringComparison.Ordinal);
        Assert.False(File.Exists(outsideFile));

        // 3. One-time approval succeeds without changing the standing session mode.
        nextDecision = "allowed-once";
        var res3 = await ExecuteAsync(tools, handle.Agent, "c3", "write",
            $$"""{"path":{{Json(outsideFile)}},"content":"approved\n","sandboxPermissions":"danger-full-access","justification":"Write approved marker"}""");
        Assert.False(res3.IsError);
        Assert.Equal("approved\n", await File.ReadAllTextAsync(outsideFile));
        Assert.Equal(2, approvals.Count);
        Assert.Equal(
            SandboxMode.WorkspaceWrite,
            root.Get(SandboxPolicyKeys.SandboxPolicy).ResolveSessionMode(handle.Agent.Session));
    }

    [Fact]
    public async Task ReadOnlyMode_DeniesAllWrites_WithEscalationHint()
    {
        var workspace = CreateTempDir("dsh-base-ro");
        var root = await BootBaseAsync(workspace, SandboxMode.ReadOnly);
        await using var rootFiber = root.Fiber;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-ro", Cwd: workspace));

        var result = await ExecuteAsync(root.Get(ToolsKeys.Tools), handle.Agent, "c1", "write",
            """{"path":"note.txt","content":"blocked"}""");

        Assert.True(result.IsError);
        Assert.Equal(FsErrorCodes.SandboxDenied, result.Error?.Code);
        Assert.Contains("sandbox_permissions", result.Error?.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(workspace, "note.txt")));
    }

    [Fact]
    public async Task FsObservationPolicy_EnforcesReadBeforeEdit_AndDetectsExternalModification()
    {
        var workspace = CreateTempDir("dsh-base-obs");
        var root = await BootBaseAsync(workspace, SandboxMode.WorkspaceWrite, enableObservationPolicy: true);
        await using var rootFiber = root.Fiber;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-obs", Cwd: workspace));
        var tools = root.Get(ToolsKeys.Tools);

        var target = Path.Combine(workspace, "app.cs");
        await File.WriteAllTextAsync(target, "var x = 1;\nvar y = 2;\n");

        // Edit before read is denied.
        var unobserved = await ExecuteAsync(tools, handle.Agent, "e1", "edit",
            """{"path":"app.cs","oldString":"var x = 1;","newString":"var x = 9;"}""");
        Assert.True(unobserved.IsError);
        Assert.Equal(FsErrorCodes.NotObserved, unobserved.Error?.Code);

        // Read observes the current version.
        var read = await ExecuteAsync(tools, handle.Agent, "r1", "read", """{"path":"app.cs"}""");
        Assert.False(read.IsError);

        // An out-of-band mutation invalidates the observed version.
        await File.WriteAllTextAsync(target, "var x = 1;\nvar y = 999;\n");
        var stale = await ExecuteAsync(tools, handle.Agent, "e2", "edit",
            """{"path":"app.cs","oldString":"var x = 1;","newString":"var x = 9;"}""");
        Assert.True(stale.IsError);
        Assert.Equal(FsErrorCodes.StaleVersion, stale.Error?.Code);

        // Re-reading refreshes the observation and the edit succeeds.
        var reread = await ExecuteAsync(tools, handle.Agent, "r2", "read", """{"path":"app.cs"}""");
        Assert.False(reread.IsError);
        var ok = await ExecuteAsync(tools, handle.Agent, "e3", "edit",
            """{"path":"app.cs","oldString":"var x = 1;","newString":"var x = 42;"}""");
        Assert.False(ok.IsError);

        var search = await tools.ExecuteAsync(new ToolBatchInput(
            Calls:
            [
                new ToolCallBlock("g1", "glob", """{"pattern":"**/*.cs"}"""),
                new ToolCallBlock("g2", "grep", """{"pattern":"x = 42"}""")
            ],
            Agent: handle.Agent));
        Assert.Contains("app.cs", Assert.IsType<TextBlock>(search.Results[0].Content[0]).Text);
        Assert.Contains("app.cs:1: var x = 42;", Assert.IsType<TextBlock>(search.Results[1].Content[0]).Text);
    }

    [Fact]
    public async Task WriteAndEdit_DenySymlinkEscapesOutsideWorkspace()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var tempRoot = CreateTempDir("dsh-base-symlink");
        var workspace = Path.Combine(tempRoot, "workspace");
        var outside = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);

        var root = await BootBaseAsync(workspace, SandboxMode.WorkspaceWrite);
        await using var rootFiber = root.Fiber;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-link", Cwd: workspace));
        var tools = root.Get(ToolsKeys.Tools);

        var outsideFile = Path.Combine(outside, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "secret");
        var liveLink = Path.Combine(workspace, "live.txt");
        File.CreateSymbolicLink(liveLink, outsideFile);

        var writeLive = await ExecuteAsync(tools, handle.Agent, "w1", "write",
            $$"""{"path":{{Json(liveLink)}},"content":"overwritten"}""");
        Assert.True(writeLive.IsError);
        Assert.Equal(FsErrorCodes.SandboxDenied, writeLive.Error?.Code);
        Assert.Equal("secret", await File.ReadAllTextAsync(outsideFile));

        var editLive = await ExecuteAsync(tools, handle.Agent, "e1", "edit",
            $$"""{"path":{{Json(liveLink)}},"oldString":"secret","newString":"changed"}""");
        Assert.True(editLive.IsError);
        Assert.Equal(FsErrorCodes.SandboxDenied, editLive.Error?.Code);

        var danglingLink = Path.Combine(workspace, "dangling.txt");
        File.CreateSymbolicLink(danglingLink, Path.Combine(outside, "not-yet-created.txt"));
        var writeDangling = await ExecuteAsync(tools, handle.Agent, "w2", "write",
            $$"""{"path":{{Json(danglingLink)}},"content":"escape"}""");
        Assert.True(writeDangling.IsError);
        Assert.Equal(FsErrorCodes.SandboxDenied, writeDangling.Error?.Code);
        Assert.False(File.Exists(Path.Combine(outside, "not-yet-created.txt")));
    }

    [Fact]
    public async Task Read_SupportsOffsetLimitAndExactTotalLines()
    {
        var workspace = CreateTempDir("dsh-base-read");
        var root = await BootBaseAsync(workspace, SandboxMode.WorkspaceWrite);
        await using var rootFiber = root.Fiber;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-read", Cwd: workspace));

        var target = Path.Combine(workspace, "lines.txt");
        await File.WriteAllTextAsync(target, "one\ntwo\nthree\nfour\nfive\n");

        var window = await ExecuteAsync(root.Get(ToolsKeys.Tools), handle.Agent, "r1", "read",
            """{"path":"lines.txt","offset":2,"limit":2}""");
        Assert.False(window.IsError);
        var text = Assert.IsType<TextBlock>(window.Content[0]).Text;
        Assert.Contains("2 | two", text);
        Assert.Contains("3 | three", text);
        Assert.DoesNotContain("1 | one", text);
        Assert.Contains("[Showing lines 2-3 of 5]", text);

        var fs = root.Get(FsKeys.FileSystem);
        var capped = await fs.ReadTextWindowAsync(target, maxBytes: 12);
        Assert.Equal(5, capped.TotalLines);
        Assert.True(capped.TruncatedByBytes);
        Assert.True(capped.Lines.Count < 5);
    }

    [Fact]
    public async Task GlobAndGrep_ManagedFallback_SkipBinaryAndIgnoredDirs_AndSupportFilters()
    {
        var workspace = CreateTempDir("dsh-base-search");
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Directory.CreateDirectory(Path.Combine(workspace, "node_modules", "pkg"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "app.cs"), "needle\nNEEDLE\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "notes.txt"), "needle\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, ".git", "config"), "needle\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "node_modules", "pkg", "x.cs"), "needle\n");
        await File.WriteAllBytesAsync(Path.Combine(workspace, "binary.bin"), [110, 101, 101, 100, 108, 101, 0]);

        var root = await BootBaseAsync(workspace, SandboxMode.WorkspaceWrite);
        await using var rootFiber = root.Fiber;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(
            new CreateAgentOptions("s-search", Cwd: workspace));

        var globResult = await ExecuteAsync(root.Get(ToolsKeys.Tools), handle.Agent, "g1", "glob",
            """{"pattern":"**/*.cs"}""");
        Assert.False(globResult.IsError);
        var globText = Assert.IsType<TextBlock>(globResult.Content[0]).Text;
        Assert.Contains("app.cs", globText);
        Assert.DoesNotContain("node_modules", globText);

        var managed = await FsSearchToolsPlugin.RunManagedGrepAsync(
            workspace,
            new GrepArgs("needle", workspace, Glob: "*.cs", IgnoreCase: true, MaxMatches: 10),
            10,
            CancellationToken.None);
        Assert.Equal("managed", managed.Engine);
        Assert.Contains(managed.Matches, m => m.File == "app.cs" && m.Line == 1);
        Assert.Contains(managed.Matches, m => m.File == "app.cs" && m.Line == 2);
        Assert.DoesNotContain(managed.Matches, m => m.File.EndsWith(".txt", StringComparison.Ordinal));
        Assert.DoesNotContain(managed.Matches, m => m.File.EndsWith(".bin", StringComparison.Ordinal));
        Assert.DoesNotContain(managed.Matches, m => m.File.Contains(".git", StringComparison.Ordinal));
        Assert.DoesNotContain(managed.Matches, m => m.File.Contains("node_modules", StringComparison.Ordinal));

        var filesOnly = await FsSearchToolsPlugin.RunManagedGrepAsync(
            workspace,
            new GrepArgs("needle", workspace, Glob: "*.cs", FilesOnly: true, MaxMatches: 10),
            10,
            CancellationToken.None);
        Assert.Empty(filesOnly.Matches);
        Assert.Contains("app.cs", filesOnly.MatchingFiles);

        var invalid = await Assert.ThrowsAsync<HarnessException>(() =>
            FsSearchToolsPlugin.RunManagedGrepAsync(
                workspace, new GrepArgs("[", workspace), 10, CancellationToken.None));
        Assert.Equal(ToolErrorCodes.InvalidArguments, invalid.Code);
    }

    [Fact]
    public async Task Grep_RipgrepEngine_WhenAvailable_StreamsAndSurfacesPatternErrors()
    {
        var rg = FsSearchToolsPlugin.FindRipgrep();
        if (rg is null) return; // Managed fallback is covered by the previous test.

        var workspace = CreateTempDir("dsh-base-rg");
        await File.WriteAllTextAsync(Path.Combine(workspace, "app.cs"), "needle\n");

        var output = await FsSearchToolsPlugin.RunRipgrepAsync(
            rg, workspace, new GrepArgs("needle", workspace), 10, CancellationToken.None);
        Assert.Equal("rg", output.Engine);
        Assert.Contains(output.Matches, m => m.File.Contains("app.cs", StringComparison.Ordinal));

        var invalid = await Assert.ThrowsAsync<HarnessException>(() =>
            FsSearchToolsPlugin.RunRipgrepAsync(
                rg, workspace, new GrepArgs("[", workspace), 10, CancellationToken.None));
        Assert.True(invalid.Code is ToolErrorCodes.InvalidArguments or ToolErrorCodes.ExecutionFailed);
        Assert.Contains("ripgrep failed", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FsToolsPlugin_ConfigFlags_RegisterOnlyEnabledTools()
    {
        var root = new HarnessContext();
        await using var rootFiber = root.Fiber;
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new SandboxedFileSystemPlugin()).AwaitAsync();
        await root.Plugin(new FsToolsPlugin(), new Dictionary<string, object?>
        {
            ["read"] = false,
            ["write"] = false,
            ["edit"] = false,
            ["readImage"] = true
        }).AwaitAsync();

        var names = (await root.Get(ToolsKeys.Tools).ResolveAsync())
            .ToSchemas().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("read_image", names);
        Assert.DoesNotContain("read", names);
        Assert.DoesNotContain("write", names);
        Assert.DoesNotContain("edit", names);
    }

    private static async Task<ToolExecutionResult> ExecuteAsync(
        ToolsService tools,
        IAgent agent,
        string callId,
        string toolName,
        string arguments)
    {
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock(callId, toolName, arguments)],
            Agent: agent));
        return batch.Results[0];
    }

    private static string Json(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    private static async Task<HarnessContext> BootBaseAsync(
        string workspace,
        SandboxMode mode,
        bool enableObservationPolicy = false)
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(mode, workspace)).AwaitAsync();
        await root.Plugin(new UserApprovalPlugin()).AwaitAsync();
        await root.Plugin(new SandboxedFileSystemPlugin()).AwaitAsync();
        if (enableObservationPolicy)
            await root.Plugin(new FsObservationPolicyPlugin()).AwaitAsync();
        await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(workspace)).AwaitAsync();
        await root.Plugin(new FsToolsPlugin()).AwaitAsync();
        await root.Plugin(new FsSearchToolsPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        return root;
    }
}
