using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Sandbox.Policy;

public static class EscalationHelper
{
    /// <summary>
    /// Enforces the strictly-wider escalation ladder (read-only -> workspace-write -> danger-full-access),
    /// requires a non-empty justification, and resolves user approval BEFORE any mutation runs.
    /// Applies to the current call only; never alters the session's standing sandbox mode.
    /// </summary>
    public static async ValueTask<SandboxExecutionPolicy> ResolveAndApproveAsync(
        HarnessContext ctx,
        ToolRunContext runCtx,
        string? requestedPermissions,
        string? justification)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(runCtx);

        var agent = runCtx.Agent as IAgent;
        var basePolicy = ctx.Root.TryGet(SandboxPolicyKeys.SandboxPolicy, out var policySvc)
            ? policySvc.Resolve(agent?.Session)
            : new SandboxExecutionPolicy(SandboxMode.DangerFullAccess, Directory.GetCurrentDirectory(), []);

        if (string.IsNullOrWhiteSpace(requestedPermissions))
        {
            if (!string.IsNullOrWhiteSpace(justification))
                throw new HarnessException("'justification' requires 'sandbox_permissions'.", SandboxErrorCodes.EscalationInvalid);
            return basePolicy;
        }

        var targetMode = SandboxModeParser.Parse(requestedPermissions);
        if (targetMode <= basePolicy.Mode)
        {
            throw new HarnessException(
                $"Requested sandbox_permissions '{SandboxModeParser.Format(targetMode)}' is not strictly wider than current mode '{SandboxModeParser.Format(basePolicy.Mode)}'.",
                SandboxErrorCodes.EscalationInvalid);
        }

        if (string.IsNullOrWhiteSpace(justification))
        {
            throw new HarnessException(
                "A non-empty 'justification' is required when requesting wider sandbox_permissions.",
                SandboxErrorCodes.EscalationInvalid);
        }

        if (agent is null || !ctx.Root.TryGet(ApprovalKeys.Approval, out var approval))
        {
            throw new HarnessException(
                $"Escalating '{runCtx.ToolName}' to '{SandboxModeParser.Format(targetMode)}' requires user approval, but no approval channel is available.",
                ToolErrorCodes.ApprovalUnavailable);
        }

        var trimmedJustification = justification.Trim();
        var outcome = await approval.RequestAsync(new ApprovalRequest(
            Agent: agent,
            ToolName: runCtx.ToolName,
            CallId: runCtx.CallId,
            Reason: $"Escalation to {SandboxModeParser.Format(targetMode)}: {trimmedJustification}",
            DisplayReason: trimmedJustification,
            CancellationToken: runCtx.CancellationToken)).ConfigureAwait(false);

        return outcome switch
        {
            ApprovalOutcome.AllowedOnce => basePolicy with { Mode = targetMode },
            ApprovalOutcome.Rejected => throw new HarnessException(
                $"User rejected escalation of '{runCtx.ToolName}' to '{SandboxModeParser.Format(targetMode)}'.",
                ToolErrorCodes.ApprovalRejected),
            ApprovalOutcome.Cancelled => throw new HarnessException(
                $"Approval for '{runCtx.ToolName}' escalation was cancelled.",
                ToolErrorCodes.ApprovalCancelled),
            _ => throw new HarnessException(
                $"No approval channel answered escalation for '{runCtx.ToolName}'.",
                ToolErrorCodes.ApprovalUnavailable)
        };
    }
}
