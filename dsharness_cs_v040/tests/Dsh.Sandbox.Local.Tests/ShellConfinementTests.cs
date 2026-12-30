using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;
using Dsh.Tool.ShellPersistent;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Sandbox.Local.Tests;

internal sealed class RecordingSandboxProvider : ISandboxProvider
{
    public List<IReadOnlyList<string>> RawArgvCalls { get; } = [];
    public List<SandboxWrapContext> Contexts { get; } = [];
    public ConfinedArgv? Wrapped { get; set; }

    public ValueTask<ConfinedArgv> ConfineAsync(
        IReadOnlyList<string> argv,
        SandboxWrapContext context,
        CancellationToken cancellationToken = default)
    {
        RawArgvCalls.Add(argv);
        Contexts.Add(context);
        return ValueTask.FromResult(Wrapped ?? new ConfinedArgv([.. argv], SandboxEnforcement.Full, [], []));
    }

    public ValueTask ReleaseSessionAsync(string sessionId) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class ShellConfinementTests
{
    internal sealed class TestAgent(HarnessContext ctx, SessionModel session) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Running;
        public IAgentInbox Inbox { get; } = new EmptyInbox();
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

    [Fact]
    public async Task ConfinedShellRunner_ClassifiesDenialAndRunnerFailure()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/bash"))
            return;

        var policy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, Directory.GetCurrentDirectory(), []);
        var provider = new RecordingSandboxProvider
        {
            Wrapped = new ConfinedArgv(
                ["/bin/bash", "-c", "echo 'touch: cannot touch: Permission denied' >&2; exit 1"],
                SandboxEnforcement.Full,
                ["permission denied"],
                [])
        };

        var result = await ConfinedShellRunner.RunEphemeralAsync(
            ShellKind.Bash, "echo ignored", Directory.GetCurrentDirectory(), 5_000, policy,
            provider, "s-deny", null, CancellationToken.None);

        Assert.True(result.SandboxDenied);
        Assert.Equal("workspace-write", result.SandboxMode);
        Assert.Equal("full", result.SandboxEnforcement);

        provider.Wrapped = new ConfinedArgv(
            ["/bin/bash", "-c", "echo 'sandbox-run: backend failed' >&2; exit 127"],
            SandboxEnforcement.Partial,
            ["permission denied"],
            [new RunnerFailureRule(["sandbox-run: "], [127])]);

        var ex = await Assert.ThrowsAsync<HarnessException>(() =>
            ConfinedShellRunner.RunEphemeralAsync(
                ShellKind.Bash, "echo ignored", Directory.GetCurrentDirectory(), 5_000, policy,
                provider, "s-fail", null, CancellationToken.None));
        Assert.Equal(SandboxErrorCodes.Unavailable, ex.Code);
        Assert.Contains("backend failed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StandingShell_ConfinesSpawnAndRecyclesOnModeChange()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/bash"))
            return;

        var root = new HarnessContext();
        await using var fiber = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.ReadOnly, Directory.GetCurrentDirectory())).AwaitAsync();

        var sandbox = new RecordingSandboxProvider();
        root.Provide(SandboxKeys.Sandbox, sandbox);
        await root.Plugin(new BashToolPlugin()).AwaitAsync();

        var session = root.Get(SessionKeys.Sessions)
            .Create("s-shell", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        var agent = new TestAgent(root, session);
        var tools = root.Get(ToolsKeys.Tools);

        var first = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c1", "bash", """{"command":"echo first"}""")],
            Agent: agent));
        Assert.False(first.Results[0].IsError, first.Results[0].Error?.Message);
        Assert.Single(sandbox.RawArgvCalls);
        Assert.Contains("--norc", sandbox.RawArgvCalls[0]);
        Assert.Equal(SandboxMode.ReadOnly, sandbox.Contexts[0].Policy.Mode);

        // Changing the standing mode must re-confine and recycle the persistent shell.
        root.Get(SandboxPolicyKeys.SandboxPolicy).SetMode(session, SandboxMode.WorkspaceWrite);
        var second = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c2", "bash", """{"command":"echo second"}""")],
            Agent: agent));
        Assert.False(second.Results[0].IsError, second.Results[0].Error?.Message);
        Assert.Equal(2, sandbox.RawArgvCalls.Count);
        Assert.Equal(SandboxMode.WorkspaceWrite, sandbox.Contexts[1].Policy.Mode);
    }
}
