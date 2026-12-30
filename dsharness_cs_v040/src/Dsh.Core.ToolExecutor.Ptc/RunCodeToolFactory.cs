using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Sandbox.Policy;
using Dsh.Sdk.Server;

namespace Dsh.Core.ToolExecutor.Ptc;

internal static class RunCodeToolFactory
{
    private static readonly HashSet<string> SupportedLanguages = new(StringComparer.Ordinal)
    {
        "typescript",
        "python"
    };

    public static IPtcRuntime RequireRuntime(HarnessContext ctx)
    {
        if (!ctx.TryGet(PtcRuntimeKeys.PtcRuntime, out var runtime))
        {
            throw new HarnessException(
                "PTC mode requires a PTC runtime — load a ctx.ptcRuntime implementation " +
                "(e.g. @dsh/ptc-runtime-node) or load @dsh/tool-executor-native.",
                PtcErrorCodes.CodeRunFailed);
        }

        if (!SupportedLanguages.Contains(runtime.Language))
        {
            throw new HarnessException(
                $"No SDK renderer registered for runtime language \"{runtime.Language}\" (known: \"typescript\", \"python\").",
                PtcErrorCodes.CodeRunFailed);
        }

        return runtime;
    }

    public static string BuildToolDescription(IPtcRuntime runtime)
    {
        var (langName, programDesc, outputRule) = (runtime.Language, runtime.ProgramFormat) switch
        {
            ("typescript", PtcProgramFormat.FunctionBody) => (
                "TypeScript",
                "the BODY of an async function (erasable syntax only; top-level await and return work)",
                "Only what you print or return is program output — curate it."),
            ("typescript", _) => (
                "TypeScript",
                "the program to execute",
                "Curate the program output."),
            ("python", _) => (
                "Python",
                "the program to execute",
                "Curate the program output."),
            _ => ("program", "the program to execute", "Curate the program output.")
        };

        var sb = new StringBuilder();
        sb.Append(
            $"Execute a {langName} program against the available tools. Takes two required arguments: " +
            $"`code`, {programDesc}, and `description`, a short summary of what the program does. " +
            $"Call tools as `await tools.name(args)` per the declarations in the system prompt. " +
            $"{outputRule} Image-bearing subtool results are attached after the run.");

        if (runtime.Timeout is { } to)
            sb.Append($" Default timeout: {to.DefaultMs} ms (max {to.MaxMs} ms, including nested tool calls and approvals).");

        if (!string.IsNullOrWhiteSpace(runtime.ExecutionInstructions))
        {
            sb.AppendLine();
            sb.Append(runtime.ExecutionInstructions.Trim());
        }

        return sb.ToString();
    }

    public static IToolDefinition Create(
        HarnessContext ctx,
        ToolPipeline pipeline,
        ResolvedToolSet programTools,
        PtcExecutorConfig config,
        PtcCalls calls)
    {
        var runtime = RequireRuntime(ctx);

        return ToolBuilder.DefineTool<RunCodeArgs, RunCodeOutput>(
            name: PtcConstants.RunCodeToolName,
            description: BuildToolDescription(runtime),
            isConcurrencySafe: _ => false, // Root run_code calls are exclusive barriers.
            execute: async (args, runCtx) =>
            {
                if (string.IsNullOrWhiteSpace(args.Description))
                    throw new HarnessException("invalid description: expected a non-empty string.", ToolErrorCodes.InvalidArguments);

                var activeRuntime = RequireRuntime(ctx);

                if (args.TimeoutMs is not null)
                {
                    if (activeRuntime.Timeout is null)
                        throw new HarnessException("timeoutMs is not available for this PTC runtime.", ToolErrorCodes.InvalidArguments);
                    if (args.TimeoutMs <= 0)
                        throw new HarnessException("invalid timeoutMs: expected a positive finite number.", ToolErrorCodes.InvalidArguments);
                }

                var agent = runCtx.Agent as IAgent;
                var sessionId = agent?.Session.Id;

                SandboxExecutionPolicy? standingPolicy = null;
                SandboxExecutionPolicy? effectivePolicy = null;
                var isEscalated = !string.IsNullOrWhiteSpace(args.SandboxPermissions);

                if (activeRuntime.SandboxModeCapability is not null)
                {
                    if (!ctx.TryGet(SandboxPolicyKeys.SandboxPolicy, out var policySvc))
                        throw new HarnessException("PTC runtime requires sandboxPolicy.", SandboxErrorCodes.Unavailable);

                    standingPolicy = policySvc.Resolve(agent?.Session);
                    effectivePolicy = isEscalated
                        ? await EscalationHelper.ResolveAndApproveAsync(ctx, runCtx, args.SandboxPermissions, args.Justification).ConfigureAwait(false)
                        : standingPolicy;
                }
                else if (isEscalated || !string.IsNullOrWhiteSpace(args.Justification))
                {
                    throw new HarnessException("sandbox_permissions is not available for this PTC runtime.", ToolErrorCodes.InvalidArguments);
                }

                string? cwd = null;
                if (agent is not null)
                {
                    cwd = ctx.TryGet(SdkServerSeamKeys.WorkingDirectory, out var wd)
                        ? await wd.GetAsync(agent.Session.Id, runCtx.CancellationToken).ConfigureAwait(false)
                        : agent.Session.Header.Cwd;
                }

                return await calls.RunTrackedAsync(
                    sessionId,
                    effectivePolicy?.Mode,
                    runCtx.CancellationToken,
                    async callToken =>
                    {
                        callToken.ThrowIfCancellationRequested();

                        // One-time escalated calls omit stateOwner so they execute in an ephemeral environment.
                        object? stateOwner = !isEscalated && agent is not null ? agent.Session : null;

                        var probeSpec = activeRuntime.Resolve(new PtcRunRequest(
                            Program: args.Code,
                            Bindings: [],
                            Cwd: cwd,
                            TimeoutMs: args.TimeoutMs,
                            StateOwner: stateOwner,
                            SandboxPolicy: effectivePolicy,
                            CancellationToken: callToken));

                        ToolCallLimitExceededException? limitError = null;
                        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(callToken);

                        await using var scheduler = new PtcSubCallScheduler(
                            ctx: ctx,
                            pipeline: pipeline,
                            programTools: programTools,
                            outerRunCtx: runCtx,
                            maxParallelSubCalls: config.MaxParallelSubCalls,
                            maxSubCallsPerMinute: config.MaxSubCallsPerMinute,
                            resolvedTimeoutMs: probeSpec.TimeoutMs,
                            onLimitExceeded: err =>
                            {
                                limitError ??= err;
                                try { runCts.Cancel(); } catch (ObjectDisposedException) { }
                            },
                            runToken: runCts.Token);

                        var finalSpec = probeSpec with
                        {
                            Bindings = [scheduler.BuildBindingNamespace()],
                            CancellationToken = runCts.Token
                        };

                        PtcRunResult runResult;
                        try
                        {
                            runResult = await activeRuntime.RunAsync(finalSpec).ConfigureAwait(false);
                        }
                        finally
                        {
                            // Wait for all started nested tools before settling run_code.
                            await scheduler.DrainAsync().ConfigureAwait(false);
                        }

                        foreach (var deferred in scheduler.DrainDeferredContexts())
                            runCtx.AddContext(deferred);
                        if (scheduler.TurnConcluded)
                            runCtx.ConcludeTurn();

                        if (limitError is not null)
                        {
                            var msg = FormatFailureMessage(limitError.Message, runResult.Logs, runResult.Error?.Diagnostic);
                            throw new HarnessException(msg, PtcErrorCodes.CodeRunFailed, limitError);
                        }

                        if (runResult.Error is { Kind: PtcRunFailureKind.Abort } abortErr && callToken.IsCancellationRequested)
                        {
                            var abortMsg = string.IsNullOrWhiteSpace(abortErr.Diagnostic)
                                ? "tool call aborted"
                                : $"tool call aborted\n{abortErr.Diagnostic}";
                            throw new HarnessException(abortMsg, ToolErrorCodes.Aborted);
                        }

                        if (runResult.Error is { } failure)
                        {
                            var msg = FormatFailureMessage(failure.Message, runResult.Logs, failure.Diagnostic);
                            throw new HarnessException(msg, PtcErrorCodes.CodeRunFailed);
                        }

                        return new RunCodeOutput(runResult.Logs, runResult.Value, runResult.Sandbox);
                    }).ConfigureAwait(false);
            },
            render: (_, output) =>
            {
                var parts = new List<string>();
                if (output.Logs.Count > 0)
                {
                    var joinedLogs = string.Join("\n", output.Logs);
                    if (joinedLogs.Length > 0) parts.Add(joinedLogs);
                }

                if (output.Result is { } val && val.ValueKind != JsonValueKind.Undefined)
                {
                    var renderedVal = val.ValueKind == JsonValueKind.String
                        ? val.GetString()!
                        : val.GetRawText();
                    if (renderedVal.Length > 0) parts.Add(renderedVal);
                }

                if (output.Sandbox?.Enforcement == "partial")
                    parts.Add("File sandbox enforcement is partial on this host.");

                if (output.Sandbox is { Denied: true } sb)
                {
                    parts.Add(
                        $"The {sb.Mode} file sandbox denied an operation. " +
                        "A sandbox escalation approves this complete program for one execution only. " +
                        "Nested tools retain their own policies and approvals. Inspect earlier effects before explicitly retrying.");
                }

                var text = parts.Count > 0 ? string.Join("\n", parts) : "(run_code completed with no output)";
                return [new TextBlock(text)];
            });
    }

    private static string FormatFailureMessage(string primary, IReadOnlyList<string> logs, string? diagnostic)
    {
        var sb = new StringBuilder(primary);
        if (!string.IsNullOrWhiteSpace(diagnostic))
        {
            sb.AppendLine();
            sb.Append(diagnostic.Trim());
        }
        if (logs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Captured output:");
            sb.Append(string.Join("\n", logs));
        }
        return sb.ToString();
    }
}
