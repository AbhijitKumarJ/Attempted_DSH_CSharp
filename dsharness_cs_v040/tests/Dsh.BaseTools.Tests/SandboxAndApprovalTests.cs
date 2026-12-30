using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Interaction.Approval;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;
using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.BaseTools.Tests;

public sealed class SandboxAndApprovalTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix = "dsh-sbx")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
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

    private static async Task<HarnessContext> BootBaseAsync(
        SandboxPolicyConfig? sandboxConfig = null,
        object? rawSandboxConfig = null,
        ApprovalPolicyMode? approvalMode = null,
        object? rawApprovalConfig = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), rawSandboxConfig ?? sandboxConfig).AwaitAsync();
        await root.Plugin(new UserApprovalPlugin(), rawApprovalConfig ?? approvalMode).AwaitAsync();
        return root;
    }

    private sealed class FakeAgent(Dsh.Core.Session.Session session, HarnessContext context) : IAgent
    {
        public Dsh.Core.Session.Session Session { get; } = session;
        public string Id => Session.Id;
        public HarnessContext Context { get; } = context;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox => throw new NotSupportedException();
        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => throw new NotSupportedException();
        public Task WhenIdleAsync() => Task.CompletedTask;
    }

    // --- WritableRoots ---

    [Theory]
    [InlineData(SandboxMode.ReadOnly)]
    [InlineData(SandboxMode.DangerFullAccess)]
    public void WritableRoots_Resolve_NonWorkspaceWrite_ReturnsEmpty(SandboxMode mode)
    {
        var ws = CreateTempDir();
        var roots = WritableRoots.Resolve(new SandboxExecutionPolicy(mode, ws, []));
        Assert.Empty(roots);
    }

    [Fact]
    public void WritableRoots_Resolve_RejectsRelativeAndMissingRoots()
    {
        var ws = CreateTempDir();
        var missing = Path.Combine(ws, "does-not-exist");

        var exRelWs = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, "relative/ws", [])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exRelWs.Code);

        var exMissingWs = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, missing, [])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exMissingWs.Code);

        var exRelExtra = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, ["relative/extra"])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exRelExtra.Code);

        var exMissingExtra = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, [missing])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exMissingExtra.Code);
    }

    [Fact]
    public void WritableRoots_Resolve_RejectsFileAsRoot_AndRejectsSymlinkedAdditionalRoot()
    {
        var ws = CreateTempDir();
        var extraTarget = CreateTempDir();
        var fileRoot = Path.Combine(ws, "not-a-dir.txt");
        File.WriteAllText(fileRoot, "hi");

        var exFile = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, [fileRoot])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exFile.Code);

        var symExtra = Path.Combine(ws, "sym-extra");
        Directory.CreateSymbolicLink(symExtra, extraTarget);

        var exSym = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, [symExtra])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exSym.Code);

        // Trailing separator, '.', and 'sub/..' must not bypass symlink rejection.
        var exSymSlash = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(
                SandboxMode.WorkspaceWrite,
                ws,
                [symExtra + Path.DirectorySeparatorChar])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exSymSlash.Code);

        var exSymDot = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(
                SandboxMode.WorkspaceWrite,
                ws,
                [Path.Combine(symExtra, ".")])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exSymDot.Code);

        Directory.CreateDirectory(Path.Combine(extraTarget, "sub"));
        var exSymSubDotDot = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(
                SandboxMode.WorkspaceWrite,
                ws,
                [Path.Combine(symExtra, "sub", "..")])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exSymSubDotDot.Code);

        // Symlink reached after '..' traversal through an ancestor symlink must also be rejected.
        var holder = CreateTempDir("dsh-holder");
        var realBase = Path.Combine(holder, "real");
        Directory.CreateDirectory(realBase);
        var symAfterDotDot = Path.Combine(holder, "sym-after-dotdot");
        Directory.CreateSymbolicLink(symAfterDotDot, extraTarget);
        var ancestorLink = Path.Combine(ws, "ancestor-link");
        Directory.CreateSymbolicLink(ancestorLink, realBase);
        var exTraversalSym = Assert.Throws<HarnessException>(() =>
            WritableRoots.Resolve(new SandboxExecutionPolicy(
                SandboxMode.WorkspaceWrite,
                ws,
                [Path.Combine(ancestorLink, "..", "sym-after-dotdot")])));
        Assert.Equal(SandboxErrorCodes.InvalidRoot, exTraversalSym.Code);
    }

    [Fact]
    public void WritableRoots_Resolve_IncludesWorkspaceAdditionalRootsAndTempDir_AndAllowsWorkspaceRootSymlink()
    {
        var realWs = CreateTempDir("dsh-realws");
        var symWs = Path.Combine(CreateTempDir("dsh-symholder"), "ws-link");
        Directory.CreateSymbolicLink(symWs, realWs);
        var extra = CreateTempDir("dsh-extra");

        var roots = WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, symWs, [extra]));
        var canonicalWs = WritableRoots.CanonicalizeTargetPath(realWs);
        var canonicalExtra = WritableRoots.CanonicalizeTargetPath(extra);
        var canonicalTemp = WritableRoots.CanonicalizeTargetPath(Path.GetTempPath());

        Assert.Contains(canonicalWs, roots);
        Assert.Contains(canonicalExtra, roots);
        Assert.Contains(canonicalTemp, roots);
    }

    [Fact]
    public void WritableRoots_IsWithinRoots_EnforcesPrefixBoundaries_AndAllowsTempDir()
    {
        var rootContainer = CreateTempDir("dsh-prefix");
        var ws = Path.Combine(rootContainer, "ws");
        var sibling = Path.Combine(rootContainer, "ws-sibling");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(sibling);

        var canonicalWs = WritableRoots.CanonicalizeTargetPath(ws);
        IReadOnlyList<string> explicitRoots = [canonicalWs];

        Assert.True(WritableRoots.IsWithinRoots(ws, explicitRoots));
        Assert.True(WritableRoots.IsWithinRoots(Path.Combine(ws, "nested", "new-file.txt"), explicitRoots));
        Assert.False(WritableRoots.IsWithinRoots(sibling, explicitRoots));
        Assert.False(WritableRoots.IsWithinRoots(Path.Combine(sibling, "file.txt"), explicitRoots));

        // Resolved roots include platform temp directory.
        var resolved = WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []));
        Assert.True(WritableRoots.IsWithinRoots(Path.Combine(Path.GetTempPath(), "scratch-ok.txt"), resolved));

        // Path outside both workspace and temp dir is denied.
        var outside = Path.Combine(AppContext.BaseDirectory, "outside-check.txt");
        Assert.False(WritableRoots.IsWithinRoots(outside, resolved));
    }

    [Fact]
    public void WritableRoots_IsWithinRoots_DeniesExistingFileAndDirectorySymlinkEscapes()
    {
        var ws = CreateTempDir("dsh-esc-ws");
        var resolved = WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []));

        // Existing directory outside workspace and outside /tmp (AppContext.BaseDirectory).
        var outsideDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var outsideExistingFile = Directory.EnumerateFiles(outsideDir).First();

        // 1. Direct file symlink inside workspace -> existing file outside workspace.
        var fileLink = Path.Combine(ws, "escape-file.txt");
        File.CreateSymbolicLink(fileLink, outsideExistingFile);
        Assert.False(WritableRoots.IsWithinRoots(fileLink, resolved));

        // 2. Directory symlink inside workspace -> existing dir outside workspace.
        var dirLink = Path.Combine(ws, "escape-dir");
        Directory.CreateSymbolicLink(dirLink, outsideDir);

        // Existing child traversed through dirLink must be rejected!
        var existingViaDirLink = Path.Combine(dirLink, Path.GetFileName(outsideExistingFile));
        Assert.False(WritableRoots.IsWithinRoots(existingViaDirLink, resolved));

        // Non-existent child traversed through dirLink must also be rejected!
        var nonExistentViaDirLink = Path.Combine(dirLink, "uncreated-subdir", "evil.txt");
        Assert.False(WritableRoots.IsWithinRoots(nonExistentViaDirLink, resolved));

        // 3. Symlink inside workspace pointing inside workspace is allowed.
        var internalTarget = Path.Combine(ws, "internal.txt");
        File.WriteAllText(internalTarget, "ok");
        var internalLink = Path.Combine(ws, "internal-link.txt");
        File.CreateSymbolicLink(internalLink, internalTarget);
        Assert.True(WritableRoots.IsWithinRoots(internalLink, resolved));
    }

    [Fact]
    public void WritableRoots_IsWithinRoots_DeniesDanglingSymlinkAndChainedDanglingSymlinkEscapes()
    {
        var ws = CreateTempDir("dsh-dang-ws");
        var resolved = WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []));

        var outsideMissingDir = Path.Combine(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            "nonexistent-escape-" + Guid.NewGuid().ToString("N"));
        var outsideMissingFile = Path.Combine(outsideMissingDir, "payload.txt");

        // 1. Single-hop dangling symlink pointing outside workspace to unmaterialized file.
        var danglingFileLink = Path.Combine(ws, "dangling-file");
        File.CreateSymbolicLink(danglingFileLink, outsideMissingFile);
        Assert.False(WritableRoots.IsWithinRoots(danglingFileLink, resolved));

        // 2. Multi-hop relative dangling symlink chain escaping workspace.
        var hop2 = Path.Combine(ws, "hop2");
        var relEscape = Path.GetRelativePath(ws, outsideMissingFile);
        File.CreateSymbolicLink(hop2, relEscape);
        var hop1 = Path.Combine(ws, "hop1");
        File.CreateSymbolicLink(hop1, "hop2");
        Assert.False(WritableRoots.IsWithinRoots(hop1, resolved));

        // 3. Dangling directory symlink with additional non-existent child segments.
        var danglingDirLink = Path.Combine(ws, "dangling-dir");
        Directory.CreateSymbolicLink(danglingDirLink, outsideMissingDir);
        Assert.False(WritableRoots.IsWithinRoots(Path.Combine(danglingDirLink, "nested", "new.txt"), resolved));

        // 4. Dangling symlink pointing to an unmaterialized file INSIDE workspace is still allowed.
        var insideDangling = Path.Combine(ws, "inside-dangling");
        File.CreateSymbolicLink(insideDangling, Path.Combine("sub", "future.txt"));
        Assert.True(WritableRoots.IsWithinRoots(insideDangling, resolved));
    }

    [Fact]
    public void WritableRoots_IsWithinRoots_DeniesDotDotTraversalAfterDirectorySymlink_AndInRelativeLinkTarget()
    {
        var ws = CreateTempDir("dsh-dotdot-ws");
        var resolved = WritableRoots.Resolve(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []));

        // Existing directory outside workspace and outside /tmp (AppContext.BaseDirectory)
        var outsideRealDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var outsideParent = Path.GetDirectoryName(outsideRealDir)!;

        // 1. /ws/dirlink -> /outside/realdir; /ws/dirlink/../escape.txt MUST resolve to /outside/escape.txt (DENIED)
        var dirLink = Path.Combine(ws, "dirlink");
        Directory.CreateSymbolicLink(dirLink, outsideRealDir);

        var dotDotEscape = dirLink + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "escape.txt";
        Assert.Equal(
            WritableRoots.CanonicalizeTargetPath(Path.Combine(outsideParent, "escape.txt")),
            WritableRoots.CanonicalizeTargetPath(dotDotEscape));
        Assert.False(WritableRoots.IsWithinRoots(dotDotEscape, resolved));

        // 2. Multi-hop symlink where link1 has relative target "sublink/../secret.txt" and sublink -> /outside/realdir
        var sublink = Path.Combine(ws, "sublink");
        Directory.CreateSymbolicLink(sublink, outsideRealDir);
        var link1 = Path.Combine(ws, "link1");
        File.CreateSymbolicLink(link1, "sublink" + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "secret.txt");

        Assert.Equal(
            WritableRoots.CanonicalizeTargetPath(Path.Combine(outsideParent, "secret.txt")),
            WritableRoots.CanonicalizeTargetPath(link1));
        Assert.False(WritableRoots.IsWithinRoots(link1, resolved));
    }

    [Fact]
    public void WritableRoots_CanonicalizeTargetPath_RejectsSymlinkLoop()
    {
        var ws = CreateTempDir("dsh-loop");
        var loopA = Path.Combine(ws, "loop-a");
        var loopB = Path.Combine(ws, "loop-b");
        File.CreateSymbolicLink(loopA, "loop-b");
        File.CreateSymbolicLink(loopB, "loop-a");

        Assert.Throws<IOException>(() => WritableRoots.CanonicalizeTargetPath(loopA));
    }

    [Theory]
    [InlineData("/", '/', '/', "/")]
    [InlineData("C:/", '\\', '/', "C:\\")]
    [InlineData("C:\\", '\\', '/', "C:\\")]
    [InlineData("C:", '\\', '/', "C:\\")]
    [InlineData("//server/share", '\\', '/', "\\\\server\\share\\")]
    [InlineData("\\\\server\\share\\", '\\', '/', "\\\\server\\share\\")]
    public void WritableRoots_NormalizeRoot_NormalizesForwardSlashesAndRootSeparators(
        string rawRoot,
        char dirSep,
        char altSep,
        string expected)
    {
        Assert.Equal(expected, WritableRoots.NormalizeRoot(rawRoot, dirSep, altSep));
    }

    // --- SandboxPolicyPlugin & SandboxPolicyService ---

    [Fact]
    public async Task SandboxPolicyPlugin_ParsesTypedAndMapConfig_AndRejectsInvalidMode()
    {
        var ws = CreateTempDir();

        await using var defaultCtx = (await BootBaseAsync()).Fiber;
        var defaultSvc = defaultCtx.Context.Get(SandboxPolicyKeys.SandboxPolicy);
        Assert.Equal(SandboxMode.ReadOnly, defaultSvc.Resolve().Mode);

        var mapConfig = new Dictionary<string, object?>
        {
            ["mode"] = "workspace-write",
            ["workspaceRoot"] = ws,
            ["additionalWritableRoots"] = new object?[] { ws }
        };
        await using var mapCtx = (await BootBaseAsync(rawSandboxConfig: mapConfig)).Fiber;
        var mapPolicy = mapCtx.Context.Get(SandboxPolicyKeys.SandboxPolicy).Resolve();
        Assert.Equal(SandboxMode.WorkspaceWrite, mapPolicy.Mode);
        Assert.Equal(Path.GetFullPath(ws), mapPolicy.WorkspaceRoot);
        Assert.Single(mapPolicy.AdditionalWritableRoots);

        var badRoot = new HarnessContext();
        await badRoot.Plugin(new SessionStorePlugin()).AwaitAsync();
        await badRoot.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        var badFiber = badRoot.Plugin(
            new SandboxPolicyPlugin(),
            new Dictionary<string, object?> { ["mode"] = "invalid-mode" });

        var ex = await Assert.ThrowsAsync<HarnessException>(() => badFiber.AwaitAsync());
        Assert.Equal(SandboxErrorCodes.EscalationInvalid, ex.Code);
    }

    [Fact]
    public async Task SandboxPolicyService_SetMode_PersistsToLog_ReplaysOnResume_AndSwapsContextSectionCleanly()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(new SandboxPolicyConfig(SandboxMode.ReadOnly, ws))).Fiber;
        var root = rootFiber.Context;
        var policySvc = root.Get(SandboxPolicyKeys.SandboxPolicy);
        var agents = root.Get(AgentKeys.Agents);
        var systemPrompt = root.Get(SystemPromptKeys.SystemPrompt);

        await using var handle = await agents.CreateAsync(new CreateAgentOptions("sbx-s1", Cwd: ws));
        var agent = handle.Agent;

        var initialAssembly = await systemPrompt.AssembleAsync(new AssembleRequest(ScopeKey: agent));
        var initialSection = Assert.Single(initialAssembly.ContextSections, s => s.Id == "sandbox-policy");
        Assert.Contains("read-only", initialSection.Content);

        // Update standing mode -> appends durable event and replaces context section cleanly.
        policySvc.SetMode(agent.Session, SandboxMode.WorkspaceWrite);
        policySvc.SetMode(agent.Session, SandboxMode.WorkspaceWrite); // idempotent no-op
        policySvc.SetMode(agent.Session, SandboxMode.DangerFullAccess);

        var modeEvents = agent.Session.SnapshotEvents()
            .Where(e => e.Type == SandboxEventTypes.ModeChanged)
            .ToList();
        Assert.Equal(2, modeEvents.Count);
        Assert.Equal("workspace-write", LosslessJson.Deserialize<SandboxModeEventData>(modeEvents[0].Data).Mode);
        Assert.Equal("danger-full-access", LosslessJson.Deserialize<SandboxModeEventData>(modeEvents[1].Data).Mode);

        var updatedAssembly = await systemPrompt.AssembleAsync(new AssembleRequest(ScopeKey: agent));
        var updatedSections = updatedAssembly.ContextSections.Where(s => s.Id == "sandbox-policy").ToList();
        Assert.Single(updatedSections);
        Assert.Contains("danger-full-access", updatedSections[0].Content);

        // Seed a resumed session in a fresh runtime to verify log replay.
        var snapshot = agent.Session.SnapshotEvents();
        await using var resumedRootFiber = (await BootBaseAsync(new SandboxPolicyConfig(SandboxMode.ReadOnly, ws))).Fiber;
        var resumedRoot = resumedRootFiber.Context;
        await using var resumedHandle = await resumedRoot.Get(AgentKeys.Agents)
            .CreateAsync(new CreateAgentOptions("sbx-s1-resumed", Cwd: ws, Seed: snapshot));

        var resumedPolicy = resumedRoot.Get(SandboxPolicyKeys.SandboxPolicy).Resolve(resumedHandle.Agent.Session);
        Assert.Equal(SandboxMode.DangerFullAccess, resumedPolicy.Mode);
        var resumedAssembly = await resumedRoot.Get(SystemPromptKeys.SystemPrompt)
            .AssembleAsync(new AssembleRequest(ScopeKey: resumedHandle.Agent));
        Assert.Contains("danger-full-access",
            Assert.Single(resumedAssembly.ContextSections, s => s.Id == "sandbox-policy").Content);
    }

    [Fact]
    public async Task SandboxPolicyService_PublishContext_SkipsInactiveAgentFiber()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(new SandboxPolicyConfig(SandboxMode.ReadOnly, ws))).Fiber;
        var root = rootFiber.Context;
        var policySvc = root.Get(SandboxPolicyKeys.SandboxPolicy);
        var sessions = root.Get(SessionKeys.Sessions);
        var session = sessions.Create("inactive-sbx-1", new CreateSessionOptions(Cwd: ws));

        await using var scope = ScopeRuntime.CreateScope(root, new object());
        var fakeAgent = new FakeAgent(session, scope.Context);
        await scope.DisposeAsync(); // Fiber is now Disposed.

        // Must not throw InactiveEffect when fiber is inactive.
        await root.Events.SerialAsync(AgentKeys.Created, fakeAgent);
    }

    // --- EscalationHelper ---

    [Fact]
    public async Task EscalationHelper_ValidatesLadderAndJustification_AndFailsClosedWhenUnavailable()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(new SandboxPolicyConfig(SandboxMode.WorkspaceWrite, ws))).Fiber;
        var root = rootFiber.Context;
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("esc-1", Cwd: ws));
        var runCtx = new ToolRunContext("c1", "write", handle.Agent, handle.Agent, CancellationToken.None);

        // 1. No requested permissions -> returns base policy.
        var basePolicy = await EscalationHelper.ResolveAndApproveAsync(root, runCtx, null, null);
        Assert.Equal(SandboxMode.WorkspaceWrite, basePolicy.Mode);

        // 2. Justification without requestedPermissions -> SANDBOX_ESCALATION_INVALID.
        var exJustOnly = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, null, "need write"));
        Assert.Equal(SandboxErrorCodes.EscalationInvalid, exJustOnly.Code);

        // 3. Equal or narrower target mode -> SANDBOX_ESCALATION_INVALID.
        var exEqual = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "workspace-write", "same level"));
        Assert.Equal(SandboxErrorCodes.EscalationInvalid, exEqual.Code);

        var exNarrower = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "read-only", "downgrade"));
        Assert.Equal(SandboxErrorCodes.EscalationInvalid, exNarrower.Code);

        // 4. Missing justification -> SANDBOX_ESCALATION_INVALID.
        var exNoJust = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "danger-full-access", "   "));
        Assert.Equal(SandboxErrorCodes.EscalationInvalid, exNoJust.Code);

        // 5. Missing agent -> APPROVAL_UNAVAILABLE.
        var noAgentCtx = new ToolRunContext("c2", "write", null, null, CancellationToken.None);
        var exNoAgent = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, noAgentCtx, "danger-full-access", "need outside write"));
        Assert.Equal(ToolErrorCodes.ApprovalUnavailable, exNoAgent.Code);

        // 6. Missing approval service in root -> APPROVAL_UNAVAILABLE.
        var noApprovalRoot = new HarnessContext();
        await noApprovalRoot.Plugin(new SessionStorePlugin()).AwaitAsync();
        await noApprovalRoot.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await noApprovalRoot.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await noApprovalRoot.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.ReadOnly, ws)).AwaitAsync();
        var s = noApprovalRoot.Get(SessionKeys.Sessions).Create("no-app-s1", new CreateSessionOptions(Cwd: ws));
        var fakeAgent = new FakeAgent(s, noApprovalRoot);
        var noAppRunCtx = new ToolRunContext("c3", "write", fakeAgent, fakeAgent, CancellationToken.None);

        var exNoSvc = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(noApprovalRoot, noAppRunCtx, "workspace-write", "need ws write"));
        Assert.Equal(ToolErrorCodes.ApprovalUnavailable, exNoSvc.Code);
    }

    [Fact]
    public async Task EscalationHelper_MapsAllApprovalOutcomes_AndDoesNotMutateStandingSessionMode()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(
            new SandboxPolicyConfig(SandboxMode.ReadOnly, ws),
            approvalMode: ApprovalPolicyMode.Ask)).Fiber;
        var root = rootFiber.Context;
        var policySvc = root.Get(SandboxPolicyKeys.SandboxPolicy);
        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("esc-2", Cwd: ws));
        var agent = handle.Agent;
        var runCtx = new ToolRunContext("c1", "write", agent, agent, CancellationToken.None);

        string? nextDecision = "allowed-once";
        string expectedModeText = "workspace-write";
        string expectedJustText = "create README";
        root.On(SdkServerSeamKeys.ApprovalRequest, (payload, _) =>
        {
            Assert.Equal("write", payload.ToolName);
            Assert.Equal("c1", payload.CallId);
            Assert.Contains(expectedModeText, payload.Reason);
            Assert.Contains(expectedJustText, payload.Reason);
            return ValueTask.FromResult<string?>(nextDecision);
        }, new EventOptions(Global: true));

        // AllowedOnce escalates this call without mutating standing mode.
        var escalated = await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "workspace-write", "create README");
        Assert.Equal(SandboxMode.WorkspaceWrite, escalated.Mode);
        Assert.Equal(SandboxMode.ReadOnly, policySvc.Resolve(agent.Session).Mode);

        // Rejected -> APPROVAL_REJECTED.
        nextDecision = "rejected";
        expectedModeText = "danger-full-access";
        expectedJustText = "write outside";
        var exRejected = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "danger-full-access", "write outside"));
        Assert.Equal(ToolErrorCodes.ApprovalRejected, exRejected.Code);

        // Cancelled -> APPROVAL_CANCELLED.
        nextDecision = "cancelled";
        expectedModeText = "workspace-write";
        expectedJustText = "write file";
        var exCancelled = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "workspace-write", "write file"));
        Assert.Equal(ToolErrorCodes.ApprovalCancelled, exCancelled.Code);

        // Null / unknown -> APPROVAL_UNAVAILABLE.
        nextDecision = null;
        expectedModeText = "workspace-write";
        expectedJustText = "write file";
        var exUnavailable = await Assert.ThrowsAsync<HarnessException>(async () =>
            await EscalationHelper.ResolveAndApproveAsync(root, runCtx, "workspace-write", "write file"));
        Assert.Equal(ToolErrorCodes.ApprovalUnavailable, exUnavailable.Code);
    }

    // --- UserApprovalPlugin & ApprovalService ---

    [Fact]
    public async Task ApprovalService_NeverPolicy_SkipsWaterfall_RecordsAuditEvents_AndPersistsAcrossReplay()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(
            rawApprovalConfig: new Dictionary<string, object?> { ["policy"] = "never" })).Fiber;
        var root = rootFiber.Context;
        var approval = Assert.IsType<ApprovalService>(root.Get(ApprovalKeys.Approval));
        var systemPrompt = root.Get(SystemPromptKeys.SystemPrompt);

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("app-1", Cwd: ws));
        var agent = handle.Agent;

        var waterfallCalled = false;
        root.On(SdkServerSeamKeys.ApprovalRequest, (_, _) =>
        {
            waterfallCalled = true;
            return ValueTask.FromResult<string?>("allowed-once");
        }, new EventOptions(Global: true));

        var outcome = await approval.RequestAsync(new ApprovalRequest(agent, "write", "call-1", "Need write"));
        Assert.Equal(ApprovalOutcome.Unavailable, outcome);
        Assert.False(waterfallCalled);

        var requested = Assert.Single(agent.Session.SnapshotEvents(), e => e.Type == ApprovalEventTypes.Requested);
        var reqData = LosslessJson.Deserialize<ApprovalRequestedEventData>(requested.Data);
        Assert.Equal("write", reqData.ToolName);
        Assert.Equal("call-1", reqData.CallId);
        Assert.Equal("Need write", reqData.Reason);

        var decided = Assert.Single(agent.Session.SnapshotEvents(), e => e.Type == ApprovalEventTypes.Decided);
        var decData = LosslessJson.Deserialize<ApprovalDecidedEventData>(decided.Data);
        Assert.Equal("unavailable", decData.Outcome);

        var assembly1 = await systemPrompt.AssembleAsync(new AssembleRequest(ScopeKey: agent));
        Assert.Contains("never", Assert.Single(assembly1.ContextSections, s => s.Id == "approval-policy").Content);

        // Switch policy to Ask -> persists and replaces context section cleanly.
        approval.SetPolicy(agent.Session, ApprovalPolicyMode.Ask);
        Assert.Equal(ApprovalPolicyMode.Ask, approval.GetPolicy(agent.Session));
        var assembly2 = await systemPrompt.AssembleAsync(new AssembleRequest(ScopeKey: agent));
        var sections2 = assembly2.ContextSections.Where(s => s.Id == "approval-policy").ToList();
        Assert.Single(sections2);
        Assert.Contains("ask", sections2[0].Content);

        // Replay in fresh runtime.
        var snapshot = agent.Session.SnapshotEvents();
        await using var resumedRootFiber = (await BootBaseAsync(approvalMode: ApprovalPolicyMode.Never)).Fiber;
        var resumedApproval = Assert.IsType<ApprovalService>(resumedRootFiber.Context.Get(ApprovalKeys.Approval));
        await using var resumedHandle = await resumedRootFiber.Context.Get(AgentKeys.Agents)
            .CreateAsync(new CreateAgentOptions("app-1-resumed", Cwd: ws, Seed: snapshot));
        Assert.Equal(ApprovalPolicyMode.Ask, resumedApproval.GetPolicy(resumedHandle.Agent.Session));
    }

    [Fact]
    public async Task ApprovalService_AskPolicy_RoutesThroughScopedWaterfall_HandlesCancellationAndErrors()
    {
        var ws = CreateTempDir();
        await using var rootFiber = (await BootBaseAsync(approvalMode: ApprovalPolicyMode.Ask)).Fiber;
        var root = rootFiber.Context;
        var approval = root.Get(ApprovalKeys.Approval);

        await using var handle = await root.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions("app-2", Cwd: ws));
        var agent = handle.Agent;

        // Non-IAgent fails closed as Unavailable.
        Assert.Equal(ApprovalOutcome.Unavailable, await approval.RequestAsync(new ApprovalRequest(new object(), "write", "c0")));

        // Scoped listener on agent.Context receives the waterfall via ScopeRuntime.ScopeOf(agent.Context)!
        string? mode = "allow";
        agent.Context.On(SdkServerSeamKeys.ApprovalRequest, (payload, _) =>
        {
            if (mode == "throw")
                throw new InvalidOperationException("transport failed");
            if (mode == "cancel")
                throw new OperationCanceledException();
            return ValueTask.FromResult<string?>(mode == "allow" ? "allowed-once" : "rejected");
        });

        Assert.Equal(ApprovalOutcome.AllowedOnce, await approval.RequestAsync(new ApprovalRequest(agent, "write", "c1", "Allow?")));
        mode = "reject";
        Assert.Equal(ApprovalOutcome.Rejected, await approval.RequestAsync(new ApprovalRequest(agent, "write", "c2", "Reject?")));
        mode = "cancel";
        Assert.Equal(ApprovalOutcome.Cancelled, await approval.RequestAsync(new ApprovalRequest(agent, "write", "c3", "Cancel?")));
        mode = "throw";
        Assert.Equal(ApprovalOutcome.Unavailable, await approval.RequestAsync(new ApprovalRequest(agent, "write", "c4", "Error?")));

        // Pre-cancelled CancellationToken returns Cancelled without invoking listener.
        mode = "allow";
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(
            ApprovalOutcome.Cancelled,
            await approval.RequestAsync(new ApprovalRequest(agent, "write", "c5", "Pre-cancelled", CancellationToken: cts.Token)));

        var decidedOutcomes = agent.Session.SnapshotEvents()
            .Where(e => e.Type == ApprovalEventTypes.Decided)
            .Select(e => LosslessJson.Deserialize<ApprovalDecidedEventData>(e.Data).Outcome)
            .ToList();
        Assert.Equal(["allowed-once", "rejected", "cancelled", "unavailable", "cancelled"], decidedOutcomes);
    }
}
