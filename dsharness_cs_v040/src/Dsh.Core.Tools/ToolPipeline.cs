using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

public sealed class ToolPipeline(
    HarnessContext rootContext,
    Func<object?, IReadOnlyList<ToolGuardDelegate>> resolveGuards)
{
    private readonly HarnessContext _rootContext = rootContext ?? throw new ArgumentNullException(nameof(rootContext));
    private readonly Func<object?, IReadOnlyList<ToolGuardDelegate>> _resolveGuards = resolveGuards ?? throw new ArgumentNullException(nameof(resolveGuards));

    public async ValueTask<ToolExecutionResult> ExecuteSingleAsync(
        ToolCallBlock call,
        ResolvedToolSet resolved,
        object? scopeKey,
        object? agent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(resolved);

        var carrier = ScopeRuntime.Target<object>(scopeKey);

        if (cancellationToken.IsCancellationRequested)
        {
            var aborted = MakeError(call, ToolErrorCodes.AbortedBeforeDispatch, nameof(OperationCanceledException),
                $"Tool call '{call.Name}' was cancelled before dispatch.");
            EmitResult(aborted, carrier);
            return aborted;
        }

        var tool = resolved.Get(call.Name);
        if (tool is null)
        {
            var missing = MakeError(call, ToolErrorCodes.NotFound, "ToolNotFoundException",
                $"Tool '{call.Name}' is not registered or not enabled in this scope.");
            EmitResult(missing, carrier);
            return missing;
        }

        JsonElement argsElement;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            argsElement = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            var badJson = MakeError(call, ToolErrorCodes.InvalidArguments, nameof(JsonException),
                $"Tool '{call.Name}' arguments are not valid JSON: {ex.Message}");
            EmitResult(badJson, carrier);
            return badJson;
        }

        var runContext = new ToolRunContext(call.Id, call.Name, scopeKey, agent, cancellationToken);
        var execReq = new ToolExecutionRequest(call.Id, call.Name, argsElement, tool, runContext);

        // 1. tools/pre-execute waterfall (may allow, deny, or rewrite arguments)
        PreToolDecision preDecision;
        try
        {
            preDecision = await _rootContext.Events.WaterfallAsync<ToolExecutionRequest, PreToolDecision>(
                ToolsKeys.PreExecute,
                execReq,
                () => ValueTask.FromResult<PreToolDecision>(PreToolDecision.Allowed),
                carrier).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var aborted = MakeError(call, ToolErrorCodes.Aborted, nameof(OperationCanceledException), "Tool call cancelled during pre-execute.");
            EmitResult(aborted, carrier);
            return aborted;
        }
        catch (Exception ex)
        {
            var failed = MakeExceptionError(call, ex);
            EmitResult(failed, carrier);
            return failed;
        }

        if (preDecision is PreToolDecision.Deny preDeny)
        {
            var denied = MakeError(call, preDeny.Code, "ToolDenied", preDeny.Reason);
            EmitResult(denied, carrier);
            return denied;
        }

        if (preDecision is PreToolDecision.RewriteArguments rewrite)
            execReq = execReq with { Arguments = rewrite.UpdatedArguments };

        if (preDecision is PreToolDecision.Ask ask)
        {
            var outcome = ApprovalOutcome.Unavailable;
            if (agent is not null && _rootContext.TryGet(ApprovalKeys.Approval, out var approval))
            {
                try
                {
                    outcome = await approval.RequestAsync(new ApprovalRequest(
                        Agent: agent,
                        ToolName: call.Name,
                        CallId: call.Id,
                        Reason: ask.Reason,
                        DisplayReason: ask.DisplayReason,
                        CancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    var aborted = MakeError(call, ToolErrorCodes.Aborted, nameof(OperationCanceledException), "Tool call cancelled during approval.");
                    EmitResult(aborted, carrier);
                    return aborted;
                }
                catch (Exception ex)
                {
                    var failed = MakeExceptionError(call, ex);
                    EmitResult(failed, carrier);
                    return failed;
                }
            }

            if (outcome != ApprovalOutcome.AllowedOnce)
            {
                var (code, msg) = outcome switch
                {
                    ApprovalOutcome.Rejected => (ToolErrorCodes.ApprovalRejected, $"The user rejected tool \"{call.Name}\"."),
                    ApprovalOutcome.Cancelled => (ToolErrorCodes.ApprovalCancelled, $"Approval for tool \"{call.Name}\" was cancelled."),
                    _ => (ToolErrorCodes.ApprovalUnavailable, ask.Reason ?? $"Tool \"{call.Name}\" requires approval, but no approval channel is available.")
                };
                var denied = MakeError(call, code, "ApprovalError", msg);
                EmitResult(denied, carrier);
                return denied;
            }
        }

        // 2. Monotonic guards (every guard runs until one denies; no guard can override another's denial)
        foreach (var guard in _resolveGuards(scopeKey))
        {
            PreToolDecision.Deny? verdict;
            try
            {
                verdict = await guard(execReq).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var aborted = MakeError(call, ToolErrorCodes.Aborted, nameof(OperationCanceledException), "Tool call cancelled during guard evaluation.");
                EmitResult(aborted, carrier);
                return aborted;
            }
            catch (Exception ex)
            {
                var guardErr = MakeExceptionError(call, ex);
                EmitResult(guardErr, carrier);
                return guardErr;
            }

            if (verdict is not null)
            {
                var denied = MakeError(call, verdict.Code, "ToolGuardDenied", verdict.Reason);
                EmitResult(denied, carrier);
                return denied;
            }
        }

        // 3. tools/execute waterfall (allows timeout policy, telemetry, or mock interception)
        ToolExecutionResult result;
        try
        {
            result = await _rootContext.Events.WaterfallAsync(
                ToolsKeys.Execute,
                execReq,
                () => RunToolBodyAsync(execReq),
                carrier).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = MakeError(call, ToolErrorCodes.Aborted, nameof(OperationCanceledException),
                $"Tool call '{call.Name}' was cancelled during execution.");
        }
        catch (Exception ex)
        {
            result = MakeExceptionError(call, ex);
        }

        // 4. tools/post-execute waterfall (may inspect or transform the settled result)
        try
        {
            result = await _rootContext.Events.WaterfallAsync(
                ToolsKeys.PostExecute,
                new PostToolContext(execReq, result),
                () => ValueTask.FromResult(result),
                carrier).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = MakeError(call, ToolErrorCodes.Aborted, nameof(OperationCanceledException),
                $"Tool call '{call.Name}' was cancelled during post-execute.");
        }
        catch (Exception ex)
        {
            result = MakeExceptionError(call, ex);
        }

        EmitResult(result, carrier);
        return result;
    }

    private static async ValueTask<ToolExecutionResult> RunToolBodyAsync(ToolExecutionRequest req)
    {
        ToolInvokeOutcome outcome;
        if (req.Tool.TimeoutMs is { } timeoutMs and > 0)
        {
            var callerCt = req.RunContext.CancellationToken;
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt, timeoutCts.Token);
            using var _ = req.RunContext.ScopeCancellationToken(linked.Token);
            try
            {
                outcome = await req.Tool.InvokeRawAsync(req.Arguments, req.RunContext).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!callerCt.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new HarnessException(
                    $"Tool '{req.Name}' timed out after {timeoutMs}ms.",
                    ToolErrorCodes.ExecutionFailed);
            }
        }
        else
        {
            outcome = await req.Tool.InvokeRawAsync(req.Arguments, req.RunContext).ConfigureAwait(false);
        }

        return new ToolExecutionResult(
            CallId: req.CallId,
            ToolName: req.Name,
            Content: outcome.RenderedContent,
            IsError: false,
            CanonicalOutput: outcome.CanonicalOutput,
            PresentationMeta: outcome.PresentationMeta,
            AdditionalContexts: req.RunContext.AdditionalContexts.Count > 0 ? [.. req.RunContext.AdditionalContexts] : null,
            TurnConcluded: req.RunContext.TurnConcluded);
    }

    private void EmitResult(ToolExecutionResult result, IFilterCarrier carrier) =>
        _rootContext.Events.Emit(ToolsKeys.Result, result, carrier);

    private static ToolExecutionResult MakeExceptionError(ToolCallBlock call, Exception ex) => ex switch
    {
        HarnessException he => MakeError(call, he.Code, he.GetType().Name, he.Message),
        _ => MakeError(call, ToolErrorCodes.ExecutionFailed, ex.GetType().Name, ex.Message)
    };

    private static ToolExecutionResult MakeError(ToolCallBlock call, string code, string errorName, string message) =>
        new(
            CallId: call.Id,
            ToolName: call.Name,
            Content: [new TextBlock($"Error ({code}): {message}")],
            IsError: true,
            Error: new ToolErrorInfo(errorName, code, message));
}
