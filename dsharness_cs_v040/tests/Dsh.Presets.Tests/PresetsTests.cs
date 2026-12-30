using Cordis.Net;
using Dsh.Cli;
using Dsh.Compaction.Basic;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Llm.Core;
using Dsh.Presets;
using Dsh.Session.WorkingDirectory;
using Xunit;

namespace Dsh.Presets.Tests;

public sealed class PresetsTests : IDisposable
{
    private readonly string _tempDir;

    public PresetsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-presets-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void AgentInstructions_DiscoversProjectAndLocalChain_DedupsSameDir_AndRespectsBudget()
    {
        var repo = Path.Combine(_tempDir, "repo");
        var sub = Path.Combine(repo, "src", "app");
        var dshHome = Path.Combine(_tempDir, "dsh-home");
        var agentsHome = Path.Combine(_tempDir, "agents-home");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(dshHome);
        Directory.CreateDirectory(agentsHome);

        File.WriteAllText(Path.Combine(dshHome, "AGENTS.md"), "Global DSH rule.");
        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "Root rule.");
        File.WriteAllText(Path.Combine(repo, "CLAUDE.md"), "Root rule."); // duplicate trimmed content -> collapsed
        File.WriteAllText(Path.Combine(repo, "AGENTS.local.md"), "Root local overlay.");
        File.WriteAllText(Path.Combine(sub, "AGENTS.md"), "Subdir rule.");

        var config = new AgentInstructionsConfig(
            MaxBytes: 4096,
            DshHome: dshHome,
            AgentsHome: agentsHome);

        var loaded = AgentInstructionsLoader.Load(sub, config);

        Assert.Equal(4, loaded.Files.Count);
        Assert.Contains("Global DSH rule.", loaded.RenderedText);
        Assert.Contains("Root rule.", loaded.RenderedText);
        Assert.DoesNotContain("CLAUDE.md", loaded.RenderedText);
        Assert.Contains("Root local overlay.", loaded.RenderedText);
        Assert.Contains("Subdir rule.", loaded.RenderedText);
        Assert.True(loaded.RenderedText.IndexOf("Global DSH rule.", StringComparison.Ordinal)
                    < loaded.RenderedText.IndexOf("Root rule.", StringComparison.Ordinal));
        Assert.True(loaded.RenderedText.IndexOf("Root rule.", StringComparison.Ordinal)
                    < loaded.RenderedText.IndexOf("Subdir rule.", StringComparison.Ordinal));
        Assert.Empty(loaded.OmittedPaths);

        // Tiny budget disables loading when <= 0
        var disabled = AgentInstructionsLoader.Load(sub, config with { MaxBytes = 0 });
        Assert.Empty(disabled.Files);
        Assert.Equal(string.Empty, disabled.RenderedText);

        // Oversized file > MaxSourceBytes is ignored
        var capped = AgentInstructionsLoader.Load(sub, config with { MaxSourceBytes = 8 });
        Assert.Empty(capped.Files);
    }

    [Fact]
    public async Task AgentInstructionsPlugin_RegistersPerSessionContextWithoutRootBleed()
    {
        var repoA = Path.Combine(_tempDir, "repo-a");
        var repoB = Path.Combine(_tempDir, "repo-b");
        Directory.CreateDirectory(Path.Combine(repoA, ".git"));
        Directory.CreateDirectory(Path.Combine(repoB, ".git"));
        File.WriteAllText(Path.Combine(repoA, "AGENTS.md"), "Repo A secret rule");

        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentInstructionsPlugin(), new AgentInstructionsConfig(
            MaxBytes: 4096,
            DshHome: Path.Combine(_tempDir, "empty-dsh"),
            AgentsHome: Path.Combine(_tempDir, "empty-agents"))).AwaitAsync();

        var sessions = root.Get(SessionKeys.Sessions);
        var prompt = root.Get(SystemPromptKeys.SystemPrompt);
        var scopeA = ScopeRuntime.CreateScope(root, "sess-a");
        var scopeB = ScopeRuntime.CreateScope(root, "sess-b");

        var agentA = new FakeAgent("sess-a", scopeA.Context, sessions.Create("sess-a", new CreateSessionOptions(Cwd: repoA)));
        var agentB = new FakeAgent("sess-b", scopeB.Context, sessions.Create("sess-b", new CreateSessionOptions(Cwd: repoB)));

        await root.Events.SerialAsync(AgentKeys.Created, agentA);
        await root.Events.SerialAsync(AgentKeys.Created, agentB);

        var rootAsm = await prompt.AssembleAsync(new AssembleRequest());
        var asmA = await prompt.AssembleAsync(new AssembleRequest(ScopeKey: "sess-a"));
        var asmB = await prompt.AssembleAsync(new AssembleRequest(ScopeKey: "sess-b"));

        Assert.DoesNotContain(rootAsm.ContextSections, s => s.Id == AgentInstructionsPlugin.SectionId);
        Assert.Contains(asmA.ContextSections, s => s.Id == AgentInstructionsPlugin.SectionId && s.Content.Contains("Repo A secret rule", StringComparison.Ordinal));
        Assert.DoesNotContain(asmB.ContextSections, s => s.Id == AgentInstructionsPlugin.SectionId);

        root.Events.Emit(AgentKeys.Disposed, new AgentDisposedPayload(agentA));
        var asmAAfter = await prompt.AssembleAsync(new AssembleRequest(ScopeKey: "sess-a"));
        Assert.DoesNotContain(asmAAfter.ContextSections, s => s.Id == AgentInstructionsPlugin.SectionId);
    }

    [Fact]
    public async Task CompactCommandPlugin_HandlesUsageEmptySuccessAndErrors()
    {
        var root = new HarnessContext();
        var engine = new FakeCompactionEngine();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new CommandsPlugin()).AwaitAsync();
        root.Provide(CompactionKeys.Compaction, engine);
        await root.Plugin(new CompactCommandPlugin()).AwaitAsync();

        var commands = root.Get(CommandKeys.Commands);
        var agent = new FakeAgent("sess-c", root, root.Get(SessionKeys.Sessions).Create("sess-c", new CreateSessionOptions(Cwd: _tempDir)));
        var def = commands.Resolve(agent, "compact");
        Assert.NotNull(def);

        // Non-empty args rejected
        var (badArgs, _) = await commands.ExecuteAsync(agent, def!, "extra");
        Assert.Equal("error", badArgs.Result.Kind);
        Assert.Contains("Usage: /compact", badArgs.Result.Text);

        // Null result -> no compactable history
        engine.NextResult = null;
        var (empty, _) = await commands.ExecuteAsync(agent, def!, "");
        Assert.Equal("success", empty.Result.Kind);
        Assert.Contains("No compactable history", empty.Result.Text);

        // Success result
        engine.NextResult = new CompactionResult("cmp-1", 1, 2, 3, 4, new ShadowedRange(1, 5), [1, 2, 3], 420, 60);
        var (ok, _) = await commands.ExecuteAsync(agent, def!, "");
        Assert.Equal("success", ok.Result.Kind);
        Assert.Contains("3 history items", ok.Result.Text);
        Assert.Contains("420", ok.Result.Text);

        // ManualCompactionException mapped cleanly
        engine.NextError = new ManualCompactionException("busy", "raw busy");
        var (busy, _) = await commands.ExecuteAsync(agent, def!, "");
        Assert.Equal("error", busy.Result.Kind);
        Assert.Contains("active compaction", busy.Result.Text);
    }

    [Fact]
    public async Task PersonaPlugin_ScopedOverrideAndCompleteMode_RestoresOnDispose()
    {
        var root = new HarnessContext();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(
            IncludeHarnessIdentity: true,
            IncludeRuntimeContext: true,
            PersonaPrefix: "Base prefix.",
            PersonaSuffix: "Base suffix.")).AwaitAsync();

        var prompt = root.Get(SystemPromptKeys.SystemPrompt);
        prompt.RegisterSection(new PromptSection("extra", "Extra section.", Priority: 10));
        prompt.RegisterContextSection(new ContextSection("ctx", "Runtime note.", Priority: 10, Required: false));

        var scope = ScopeRuntime.CreateScope(root, "sess-p");
        var fork = await scope.Context.Plugin(new PersonaPlugin(), new PersonaConfig(
            Prefix: "Minimal {{role}}.",
            Suffix: "",
            Complete: true,
            IncludeRuntimeContext: false)).AwaitAsync();

        var varPlugin = await scope.Context.Plugin("vars", ["systemPrompt"], inner =>
            inner.Get(SystemPromptKeys.SystemPrompt).SetVariable("role", "assistant")).AwaitAsync();
        Assert.NotNull(varPlugin);

        var completeAsm = await prompt.AssembleAsync(new AssembleRequest(ScopeKey: "sess-p"));
        var rendered = SystemPromptService.RenderPrompt(completeAsm);
        Assert.Equal("Minimal assistant.", rendered);
        Assert.Empty(completeAsm.ContextSections);

        // Root unaffected
        var rootAsm = await prompt.AssembleAsync(new AssembleRequest());
        Assert.Contains("Extra section.", SystemPromptService.RenderPrompt(rootAsm));
        Assert.NotEmpty(rootAsm.ContextSections);

        // Disposing restores inherited persona
        await fork.DisposeAsync();
        var restoredAsm = await prompt.AssembleAsync(new AssembleRequest(ScopeKey: "sess-p"));
        var restoredRendered = SystemPromptService.RenderPrompt(restoredAsm);
        Assert.Contains("Base prefix.", restoredRendered);
        Assert.Contains("Extra section.", restoredRendered);
    }

    [Fact]
    public async Task SkillFilesystemPlugin_RanksRoots_SkipsSystem_LoadsOnDemand_AndBlocksSymlinkEscape()
    {
        var repo = Path.Combine(_tempDir, "repo");
        var dshHome = Path.Combine(_tempDir, "dsh-home");
        var agentsHome = Path.Combine(_tempDir, "agents-home");
        var customDir = Path.Combine(_tempDir, "custom-skills");
        var outsideDir = Path.Combine(_tempDir, "outside-secret");

        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "SKILL.md"), "---\nname: secret\ndescription: leaked\n---\nSECRET");

        WriteSkill(Path.Combine(repo, ".dsh", "skills", "deploy"), "deploy", "Project DSH deploy", "PROJECT_DSH_BODY");
        WriteSkill(Path.Combine(repo, ".agents", "skills", "deploy"), "deploy", "Project agents deploy", "PROJECT_AGENTS_BODY");
        WriteSkill(Path.Combine(customDir, "review"), "review", "Custom review", "CUSTOM_REVIEW_BODY");
        WriteSkill(Path.Combine(dshHome, "skills", ".system", "hidden"), "hidden", "System hidden", "SHOULD_SKIP");
        WriteSkill(Path.Combine(dshHome, "skills", "notes"), "notes", "User DSH notes", "USER_DSH_BODY");
        WriteSkill(Path.Combine(agentsHome, "skills", "notes"), "notes", "User agents notes", "USER_AGENTS_BODY");

        var escapeLink = Path.Combine(customDir, "escape");
        try
        {
            Directory.CreateSymbolicLink(escapeLink, outsideDir);
        }
        catch (Exception)
        {
            // Skip symlink creation assertion if OS forbids symlinks
        }

        var root = new HarnessContext();
        await root.Plugin(new SkillFilesystemPlugin(), new SkillFilesystemConfig(
            DshHome: dshHome,
            AgentsHome: agentsHome,
            CustomSkillDirs: [customDir])).AwaitAsync();

        var skills = root.Get(SkillKeys.Skills);
        var candidates = skills.ListCandidates(repo);

        Assert.Contains(candidates, c => c.Name == "deploy" && c.Source == "project-dsh" && c.Rank == 100);
        Assert.Contains(candidates, c => c.Name == "review" && c.Source == "custom" && c.Rank == 300);
        Assert.Contains(candidates, c => c.Name == "notes" && c.Source == "user-dsh" && c.Rank == 400);
        Assert.DoesNotContain(candidates, c => c.Name == "hidden");
        Assert.DoesNotContain(candidates, c => c.Name == "secret");

        var deploy = skills.LoadSkill("deploy", repo);
        Assert.NotNull(deploy);
        Assert.Equal("project-dsh", deploy!.Source);
        Assert.Contains("PROJECT_DSH_BODY", deploy.Body);
        Assert.Null(skills.LoadSkill("hidden", repo));
        Assert.Null(skills.LoadSkill("secret", repo));
    }

    [Fact]
    public async Task SdkPresetPlugin_ExposesVendorNeutralPresets_AndRegistersInCatalog()
    {
        var root = new HarnessContext();
        await root.Plugin(new SdkPresetPlugin()).AwaitAsync();

        var presets = root.Get(PresetKeys.Presets);
        var list = presets.List();

        Assert.Contains(list, p => p.Id == "minimal");
        Assert.Contains(list, p => p.Id == "standard");
        foreach (var preset in list)
        {
            Assert.DoesNotContain(preset.Plugins, p => p.Contains("telemetry", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(preset.Plugins, p => p.Contains("deepseek-account", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(preset.Plugins, p => p.Contains("feishu", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(preset.Plugins, p => p.Contains("dingtalk", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(preset.Plugins, p => p.Contains("wecom", StringComparison.OrdinalIgnoreCase));
        }

        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-agent-instructions"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-command-compact"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-persona"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-skill-filesystem"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-sdk-preset"));
    }

    private static void WriteSkill(string dir, string name, string description, string body)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"""
            ---
            name: {name}
            description: {description}
            ---
            {body}
            """);
    }

    private sealed class FakeInbox : IAgentInbox
    {
        public IReadOnlyList<UserMessage> NextTurn => [];
        public IReadOnlyList<UserMessage> NextStep => [];
    }

    private sealed class FakeAgent(string id, HarnessContext ctx, Dsh.Core.Session.Session session) : IAgent
    {
        public string Id => id;
        public Dsh.Core.Session.Session Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new FakeInbox();
        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
    }

    private sealed class FakeCompactionEngine : ICompactionEngine
    {
        public CompactionResult? NextResult { get; set; }
        public Exception? NextError { get; set; }

        public Task<CompactionResult?> CompactIfNeededAsync(IAgent agent, CompactionTrigger trigger, CancellationToken ct = default) =>
            Task.FromResult<CompactionResult?>(null);

        public Task<CompactionResult?> CompactNowAsync(IAgent agent, string? sourceCommandId = null, CancellationToken ct = default)
        {
            if (NextError is not null)
            {
                var err = NextError;
                NextError = null;
                return Task.FromException<CompactionResult?>(err);
            }
            return Task.FromResult(NextResult);
        }

        public Task<CompactionResult> CompactRegionAsync(int startSeq, int endSeq, IAgent agent, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
