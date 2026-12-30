using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Headless;
using Dsh.Interaction.Approval;
using Dsh.Sandbox.Policy;
using Dsh.Session.Persistence;
using Dsh.Subagent.Core;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Cli;

internal sealed class HeadlessWorkspacePathResolver : IWorkspacePathResolver
{
    public Task<string> ResolveCurrentDirectoryAsync(CancellationToken ct = default) =>
        Task.FromResult(Environment.CurrentDirectory);
}

internal sealed class HeadlessSubagentTreeBarrier(HarnessContext ctx) : ISubagentTreeBarrier
{
    public async Task<bool> WaitForTreeWorkAsync(IAgent parent, CancellationToken ct = default)
    {
        if (!ctx.TryGet(SubagentKeys.Subagents, out var runtime))
            return false;
        return await runtime.WaitForTreeWorkAsync(parent).ConfigureAwait(false);
    }
}

internal sealed class HeadlessSandboxPolicyInspector(HarnessContext ctx) : ISandboxPolicyInspector
{
    public IReadOnlyList<string> AdditionalWritableRoots
    {
        get
        {
            var mounted = ctx.TryGet(SandboxPolicyKeys.SandboxPolicy, out var service)
                ? service.Resolve().AdditionalWritableRoots
                : [];
            var requested = ctx.TryGet(HeadlessKeys.Startup, out var startup)
                ? startup.AdditionalWritableRoots ?? []
                : [];
            return mounted.Concat(requested).Distinct(StringComparer.Ordinal).ToArray();
        }
    }
}

internal sealed class HeadlessSessionQueryService(HarnessContext ctx) : ISessionQueryService
{
    public async Task<SessionObservation> ObserveSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (!ctx.TryGet(PersistenceKeys.SessionPersistence, out var persistence))
            throw new SessionQueryException(
                SessionQueryException.SessionNotFound,
                $"session '{sessionId}' has no persisted store");

        try
        {
            await using var handle = await persistence.OpenAsync(sessionId, SessionAccess.Read, ct).ConfigureAwait(false);
            var read = await handle.ReadAsync(ct: ct).ConfigureAwait(false);
            return new SessionObservation(handle.Header, read.Events);
        }
        catch (SessionNotFoundException)
        {
            throw new SessionQueryException(
                SessionQueryException.SessionNotFound,
                $"session '{sessionId}' was not found");
        }
    }
}

internal sealed class HeadlessPermissionPresetService : IPermissionPresetService
{
    private static readonly HashSet<string> KnownPresets = new(StringComparer.Ordinal)
    {
        "read-only", "workspace-write", "danger-full-access"
    };

    public bool Exists(string preset) => KnownPresets.Contains(preset);

    public void Set(SessionModel session, string preset)
    {
        var doc = new JsonObject { ["preset"] = JsonValue.Create(preset) };
        session.Append(
            "permission-mode/selected",
            System.Text.Json.JsonDocument.Parse(doc.ToJsonString()).RootElement.Clone());
    }
}

internal sealed class HeadlessApprovalPolicyService(HarnessContext ctx) : IApprovalPolicyService
{
    public string? OverrideOf(SessionModel session) =>
        ctx.TryGet(ApprovalKeys.Approval, out var service)
            && service is ApprovalService concrete
            && concrete.GetPolicy(session) == ApprovalPolicyMode.Never
            ? "never"
            : "on-request";

    public void Set(SessionModel session, string policy)
    {
        if (!ctx.TryGet(ApprovalKeys.Approval, out var service) || service is not ApprovalService concrete)
            return;

        concrete.SetPolicy(
            session,
            string.Equals(policy, "never", StringComparison.OrdinalIgnoreCase)
                ? ApprovalPolicyMode.Never
                : ApprovalPolicyMode.Ask);
    }
}
