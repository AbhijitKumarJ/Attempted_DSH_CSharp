using System.ComponentModel;
using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;

namespace Dsh.Tool.ShellPersistent;

public abstract class PersistentShellToolPluginBase(
    ShellKind kind,
    string toolName,
    string description) : IPlugin
{
    public abstract string Name { get; }
    public IReadOnlyList<string> Inject => ["tools", "persistentShell"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ShellPersistentConfigParser.Parse(config);
        var shellService = ctx.Get(ShellKeys.Shell);
        var tools = ctx.Get(ToolsKeys.Tools);

        var tool = ToolBuilder.DefineTool<ShellCommandArgs, ShellExecutionResult>(
            name: toolName,
            description: description,
            timeoutMs: null,
            isConcurrencySafe: _ => false,
            execute: async (args, runContext) =>
            {
                if (runContext.Agent is not IAgent agent)
                    throw new HarnessException($"{toolName} requires an active agent.", ToolErrorCodes.ExecutionFailed);

                if (string.IsNullOrWhiteSpace(args.Command))
                    throw new HarnessException("'command' is required.", ToolErrorCodes.InvalidArguments);

                if (args.TimeoutMs is <= 0 || args.TimeoutMs > cfg.TimeoutMs)
                    throw new HarnessException($"timeoutMs must be between 1 and {cfg.TimeoutMs}.", ToolErrorCodes.InvalidArguments);

                var effectiveTimeout = args.TimeoutMs ?? cfg.TimeoutMs;
                try
                {
                    var policySvc = ctx.Root.TryGet(SandboxPolicyKeys.SandboxPolicy, out var svc) ? svc : null;
                    var sandbox = ctx.Root.TryGet(SandboxKeys.Sandbox, out var sb) ? sb : null;
                    var policy = policySvc?.Resolve(agent.Session);

                    if (args.SandboxPermissions is not null)
                    {
                        if (policy is null)
                            throw new HarnessException("sandbox_permissions requires a mounted sandbox policy.", ToolErrorCodes.InvalidArguments);

                        var effectivePolicy = await EscalationHelper.ResolveAndApproveAsync(
                            ctx, runContext, args.SandboxPermissions, args.Justification).ConfigureAwait(false);

                        return await ConfinedShellRunner.RunEphemeralAsync(
                            kind,
                            args.Command,
                            agent.Session.Header.Cwd ?? Directory.GetCurrentDirectory(),
                            effectiveTimeout,
                            effectivePolicy,
                            sandbox,
                            agent.Session.Id,
                            cfg.ShellExecutable,
                            runContext.CancellationToken).ConfigureAwait(false);
                    }

                    ConfinedArgv? confinement = null;
                    string? confinementKey = null;
                    if (policy is not null && policy.Mode != SandboxMode.DangerFullAccess)
                    {
                        if (sandbox is null)
                        {
                            throw new HarnessException(
                                SandboxOutcomeClassifier.BuildUnavailableMessage(policy.Mode),
                                SandboxErrorCodes.Unavailable);
                        }

                        var rawArgv = ConfinedShellRunner.BuildRawPersistentArgv(kind, cfg.ShellExecutable);
                        confinement = await sandbox.ConfineAsync(
                            rawArgv,
                            new SandboxWrapContext(policy, agent.Session.Id),
                            runContext.CancellationToken).ConfigureAwait(false);
                        confinementKey = $"{SandboxModeParser.Format(policy.Mode)}|{policy.WorkspaceRoot}";
                    }

                    return await shellService.ExecuteAsync(
                        agent.Session,
                        kind,
                        args.Command,
                        effectiveTimeout,
                        cfg,
                        runContext.CancellationToken,
                        confinement,
                        confinementKey,
                        policy).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
                {
                    throw new HarnessException(ex.Message, ToolErrorCodes.ExecutionFailed, ex);
                }
            },
            render: (_, output) => [new TextBlock(FormatRenderedOutput(output))]);

        tools.Register(tool);
        return ValueTask.CompletedTask;
    }

    private static string FormatRenderedOutput(ShellExecutionResult output)
    {
        var sb = new StringBuilder();
        var stdout = output.Stdout.TrimEnd('\r', '\n');
        var stderr = output.Stderr.TrimEnd('\r', '\n');

        if (!string.IsNullOrEmpty(stdout))
            sb.Append(stdout);

        if (!string.IsNullOrEmpty(stderr))
        {
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append("[stderr]\n").Append(stderr);
        }

        if (output.Truncated)
        {
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append("[output truncated]");
        }

        if (output.TimedOut)
        {
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append("[timed out]");
        }

        if (string.Equals(output.SandboxEnforcement, "partial", StringComparison.Ordinal))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[sandbox: file access enforcement is partial on this host]");
        }

        if (output.SandboxDenied)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"[sandbox: file access denied under {output.SandboxMode} mode]");
            sb.Append('\n');
            sb.Append("Retry with sandbox_permissions and a non-empty justification if approval is appropriate.");
        }

        if (sb.Length > 0)
            sb.Append('\n');
        sb.Append($"[exit code: {output.ExitCode}]");
        return sb.ToString();
    }
}

public sealed class BashToolPlugin() : PersistentShellToolPluginBase(
    ShellKind.Bash,
    toolName: "bash",
    description: """
        Run commands in a persistent bash shell
        * When invoking this tool, the contents of the "command" parameter does NOT need to be XML-escaped.
        * State is persistent across command calls and discussions with the user.
        * To inspect a particular line range of a file, e.g. lines 10-25, try 'sed -n 10,25p /path/to/the/file'.
        * Please avoid commands that may produce a very large amount of output.
        * Please run long lived commands in the background, e.g. 'sleep 10 &' or start a server in the background.
        """)
{
    public override string Name => "@dsh/tool-bash";
}

public sealed class PwshToolPlugin() : PersistentShellToolPluginBase(
    ShellKind.Pwsh,
    toolName: "pwsh",
    description: """
        Run commands in a persistent PowerShell shell
        * When invoking this tool, the contents of the "command" parameter does NOT need to be XML-escaped.
        * State is persistent across command calls and discussions with the user.
        * Use native paths and $env:NAME variables; this is PowerShell, not bash.
        * Please avoid commands that may produce a very large amount of output.
        * Please run long lived commands in the background, e.g. 'Start-Job' or start a server with Start-Process.
        """)
{
    public override string Name => "@dsh/tool-pwsh";
}
