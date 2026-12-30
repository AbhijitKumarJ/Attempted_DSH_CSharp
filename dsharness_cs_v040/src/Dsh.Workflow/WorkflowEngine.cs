using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;

namespace Dsh.Workflow;

public static class WorkflowKeys
{
    public static readonly ServiceKey<WorkflowEngine> Engine = new("workflowEngine");

    public static readonly EventKey<WorkflowStartEvent> Start = new("workflow/start");
    public static readonly EventKey<WorkflowPhaseEvent> Phase = new("workflow/phase");
    public static readonly EventKey<WorkflowLogEvent> Log = new("workflow/log");
    public static readonly EventKey<WorkflowAgentStartEvent> AgentStart = new("workflow/agent-start");
    public static readonly EventKey<WorkflowAgentEndEvent> AgentEnd = new("workflow/agent-end");
    public static readonly EventKey<WorkflowEndEvent> End = new("workflow/end");
}

public sealed record WorkflowStartRequest(
    string Script,
    WorkflowMeta Meta,
    IAgent Parent,
    JsonElement? Args = null,
    string? SubagentProvider = null,
    int? MaxTotalAgents = null,
    CancellationToken CancellationToken = default);

public interface IWorkflowRun : IAsyncDisposable
{
    string Id { get; }
    WorkflowMeta Meta { get; }

    /// <summary>Resolves when the workflow settles; failures and cancellations settle normally.</summary>
    Task<WorkflowResult> Result { get; }

    /// <summary>Request cancellation of the script and every spawned child.</summary>
    void Cancel(string? reason = null);
}

public abstract class WorkflowEngine(HarnessContext defContext) : HarnessService(defContext)
{
    /// <summary>Validate and start a workflow script. Invalid requests throw before publication.</summary>
    public abstract IWorkflowRun Start(WorkflowStartRequest request);

    protected void EmitStart(WorkflowRunInfo info) =>
        SafeEmit(WorkflowKeys.Start, () => new WorkflowStartEvent(CloneInfo(info)));

    protected void EmitPhase(WorkflowRunInfo info, string title) =>
        SafeEmit(WorkflowKeys.Phase, () => new WorkflowPhaseEvent(CloneInfo(info), title));

    protected void EmitLog(WorkflowRunInfo info, string message) =>
        SafeEmit(WorkflowKeys.Log, () => new WorkflowLogEvent(CloneInfo(info), message));

    protected void EmitAgentStart(WorkflowRunInfo info, WorkflowAgentInfo agent) =>
        SafeEmit(WorkflowKeys.AgentStart, () => new WorkflowAgentStartEvent(CloneInfo(info), agent with { }));

    protected void EmitAgentEnd(WorkflowRunInfo info, WorkflowAgentEndInfo agent) =>
        SafeEmit(WorkflowKeys.AgentEnd, () => new WorkflowAgentEndEvent(CloneInfo(info), agent with { }));

    protected void EmitEnd(WorkflowRunInfo info, WorkflowResultInfo result) =>
        SafeEmit(WorkflowKeys.End, () => new WorkflowEndEvent(CloneInfo(info), result with { }));

    private void SafeEmit<TPayload>(EventKey<TPayload> key, Func<TPayload> buildClone)
    {
        try
        {
            DefContext.Root.Events.Emit(key, buildClone());
        }
        catch
        {
            // Lifecycle listener failures are strictly contained.
        }
    }

    protected static WorkflowRunInfo CloneInfo(WorkflowRunInfo info) =>
        new(info.Id, WorkflowValidation.ValidateAndCloneMeta(info.Meta));

    protected static JsonElement SnapshotArgs(JsonElement? rawArgs) =>
        rawArgs is { } el
            ? LosslessJson.Snapshot(el, "workflow:args")
            : WorkflowValidation.JsonNull();
}
