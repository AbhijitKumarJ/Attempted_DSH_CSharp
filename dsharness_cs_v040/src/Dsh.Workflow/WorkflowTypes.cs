using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Workflow;

public static class WorkflowStopReasons
{
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Error = "error";
}

public static class WorkflowErrorCodes
{
    public const string InvalidRequest = "WORKFLOW_INVALID_REQUEST";
    public const string BudgetExceeded = "WORKFLOW_AGENT_BUDGET_EXCEEDED";
    public const string ScriptFailed = "WORKFLOW_SCRIPT_FAILED";
    public const string Cancelled = "WORKFLOW_CANCELLED";
}

public static class WorkflowSessionEventTypes
{
    public const string RunStart = "tool-workflow/run-start";
    public const string MemberStart = "tool-workflow/member-start";
    public const string MemberEnd = "tool-workflow/member-end";
    public const string RunEnd = "tool-workflow/run-end";
}

public sealed class WorkflowException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

public sealed record WorkflowPhase(
    string Title,
    string? Description = null);

public sealed record WorkflowMeta(
    string Name,
    string Description,
    string? WhenToUse = null,
    IReadOnlyList<WorkflowPhase>? Phases = null);

public sealed record WorkflowRunInfo(
    string Id,
    WorkflowMeta Meta);

public sealed record WorkflowAgentInfo(
    int Seq,
    string Label,
    string? Phase,
    string ChildId,
    string Provider,
    bool Local);

public sealed record WorkflowAgentEndInfo(
    int Seq,
    string Label,
    string? Phase,
    string ChildId,
    string Outcome,
    string? Diagnostic = null);

/// <summary>Observe-only terminal event payload; deliberately omits the script return value.</summary>
public sealed record WorkflowResultInfo(
    string StopReason,
    int AgentsStarted,
    string? Error = null);

/// <summary>Caller-facing terminal outcome; Value is lossless JSON, null when the script returned nothing.</summary>
public sealed record WorkflowResult(
    JsonElement Value,
    string StopReason,
    int AgentsStarted,
    string? Error = null);

// --- Observe-Only Event Payloads ---

public sealed record WorkflowStartEvent(WorkflowRunInfo Info);
public sealed record WorkflowPhaseEvent(WorkflowRunInfo Info, string Title);
public sealed record WorkflowLogEvent(WorkflowRunInfo Info, string Message);
public sealed record WorkflowAgentStartEvent(WorkflowRunInfo Info, WorkflowAgentInfo Agent);
public sealed record WorkflowAgentEndEvent(WorkflowRunInfo Info, WorkflowAgentEndInfo Agent);
public sealed record WorkflowEndEvent(WorkflowRunInfo Info, WorkflowResultInfo Result);

// --- Durable Chat Projection Session Events (tool-workflow/*) ---

public sealed record ToolWorkflowRunStartData(
    string RunId,
    string ToolCallId,
    WorkflowMeta Meta);

public sealed record ToolWorkflowMemberStartData(
    string RunId,
    int Seq,
    string Label,
    string? Phase,
    string ChildId,
    string Provider,
    bool Local);

public sealed record ToolWorkflowMemberEndData(
    string RunId,
    int Seq,
    string ChildId,
    string Outcome,
    string? Diagnostic = null);

public sealed record ToolWorkflowRunEndData(
    string RunId,
    string StopReason,
    int AgentsStarted,
    string? Error = null);

// --- Script Agent Invocation Vocabulary ---

public sealed record WorkflowAgentCallRequest(
    string Task,
    string? Name = null,
    string? Cwd = null,
    IReadOnlyList<string>? AllowedTools = null,
    JsonElement? OutputSchema = null);

public sealed record WorkflowAgentCallOutcome(
    string ChildId,
    string Text,
    string StopReason,
    JsonElement? Structured = null,
    string? Diagnostic = null);

// --- Node Worker NDJSON Protocol ---

public sealed record WorkerInitCommand(
    string Type,
    string Script,
    JsonElement Args);

public sealed record WorkerAgentReplyCommand(
    string Type,
    long CallId,
    bool Ok,
    WorkflowAgentCallOutcome? Result = null,
    string? Error = null);

// --- Model-Facing Workflow Tool DTOs ---

public sealed record WorkflowToolArgs(
    [property: Description("Plain JavaScript async script body using args, agent({ task, name?, cwd?, allowedTools?, outputSchema? }), phase(title), log(message), ending with return <json-value>.")]
    string Script,
    [property: Description("Workflow identity metadata: kebab-case name, one-line description, optional whenToUse and phases.")]
    WorkflowMeta Meta,
    [property: Description("Optional JSON input value exposed as the script's args global.")]
    JsonElement? Args = null);

public sealed record WorkflowToolOutput(
    string RunId,
    string StopReason,
    int AgentsStarted,
    JsonElement Value);

public static partial class WorkflowValidation
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex KebabNameRegex();

    public static WorkflowMeta ValidateAndCloneMeta(WorkflowMeta? meta)
    {
        if (meta is null)
            throw new WorkflowException("Workflow meta is required.", WorkflowErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(meta.Name) || !KebabNameRegex().IsMatch(meta.Name))
        {
            throw new WorkflowException(
                $"Workflow meta.name '{meta.Name}' must be lowercase kebab-case (1-64 chars, matching ^[a-z0-9][a-z0-9-]*$).",
                WorkflowErrorCodes.InvalidRequest);
        }

        if (string.IsNullOrWhiteSpace(meta.Description))
            throw new WorkflowException("Workflow meta.description must be non-empty.", WorkflowErrorCodes.InvalidRequest);

        List<WorkflowPhase>? phases = null;
        if (meta.Phases is not null)
        {
            phases = new List<WorkflowPhase>(meta.Phases.Count);
            for (var i = 0; i < meta.Phases.Count; i++)
            {
                var p = meta.Phases[i];
                if (p is null || string.IsNullOrWhiteSpace(p.Title))
                    throw new WorkflowException($"Workflow meta.phases[{i}].title must be non-empty.", WorkflowErrorCodes.InvalidRequest);
                phases.Add(new WorkflowPhase(p.Title, p.Description));
            }
        }

        return new WorkflowMeta(meta.Name, meta.Description, meta.WhenToUse, phases);
    }

    public static JsonElement JsonNull()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(WorkflowPhase))]
[JsonSerializable(typeof(WorkflowMeta))]
[JsonSerializable(typeof(WorkflowRunInfo))]
[JsonSerializable(typeof(WorkflowAgentInfo))]
[JsonSerializable(typeof(WorkflowAgentEndInfo))]
[JsonSerializable(typeof(WorkflowResultInfo))]
[JsonSerializable(typeof(WorkflowResult))]
[JsonSerializable(typeof(ToolWorkflowRunStartData))]
[JsonSerializable(typeof(ToolWorkflowMemberStartData))]
[JsonSerializable(typeof(ToolWorkflowMemberEndData))]
[JsonSerializable(typeof(ToolWorkflowRunEndData))]
[JsonSerializable(typeof(WorkflowAgentCallRequest))]
[JsonSerializable(typeof(WorkflowAgentCallOutcome))]
[JsonSerializable(typeof(WorkerInitCommand))]
[JsonSerializable(typeof(WorkerAgentReplyCommand))]
[JsonSerializable(typeof(WorkflowToolArgs))]
[JsonSerializable(typeof(WorkflowToolOutput))]
public sealed partial class WorkflowJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
