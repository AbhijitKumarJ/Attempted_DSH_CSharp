using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Llm.Core;

namespace Dsh.Core.Session;

public static class SessionEventTypes
{
    public const int CurrentFormatVersion = 1;

    // 5 Surface (message-producing) event types
    public const string SystemMessage = "system/message";
    public const string DeveloperMessage = "developer/message";
    public const string UserMessage = "user/message";
    public const string AssistantMessage = "assistant/message";
    public const string ToolResult = "tool/result";

    // Core log-only event types
    public const string TurnStart = "turn/start";
    public const string TurnEnd = "turn/end";
    public const string StepStart = "step/start";
    public const string StepEnd = "step/end";
    public const string AssistantAttempt = "assistant/attempt";
    public const string ToolCall = "tool/call";
    public const string RequestHeader = "request/header";
    public const string RequestContext = "request/context";
    public const string EndSeed = "session/end-seed";

    private static readonly HashSet<string> SurfaceTypes = new(StringComparer.Ordinal)
    {
        SystemMessage, DeveloperMessage, UserMessage, AssistantMessage, ToolResult
    };

    public static bool IsSurfaceEligible(string eventType) => SurfaceTypes.Contains(eventType);
}

public sealed record SessionHeader(
    string SessionId,
    string Cwd,
    int FormatVersion = SessionEventTypes.CurrentFormatVersion,
    bool IsSeeded = false,
    string? Origin = null,
    string? ParentSession = null,
    int DelegationDepth = 0,
    int? InheritedEventCount = null,
    string? AgentPreset = null);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(AppendSurfaceOp), "append")]
[JsonDerivedType(typeof(ReplaceSurfaceOp), "replace")]
public abstract record SurfaceOp
{
    public static readonly AppendSurfaceOp Append = new();
    public static ReplaceSurfaceOp Replace(int startSeq, int endSeq) => new(startSeq, endSeq);
}

public sealed record AppendSurfaceOp : SurfaceOp;
public sealed record ReplaceSurfaceOp(int StartSeq, int EndSeq) : SurfaceOp;

public sealed record SurfaceIntent(SurfaceOp SurfaceOp, IReadOnlyList<int>? SourceEventSeqs = null);

public sealed record SessionEvent(
    int Seq,
    long Time,
    string Type,
    JsonElement Data,
    SurfaceOp? SurfaceOp = null,
    IReadOnlyList<int>? SourceEventSeqs = null)
{
    public bool IsSurfaceEvent => SurfaceOp is not null;
    public bool IsAppendSurfaceEvent => SurfaceOp is AppendSurfaceOp;
    public bool IsReplacementSurfaceEvent => SurfaceOp is ReplaceSurfaceOp;
}

public sealed record SessionEventInput(string Type, object Data, SurfaceIntent? Intent = null);

// --- Core Typed Payloads ---

public sealed record TurnEndReason(string Kind, string? Message = null, string? Code = null);

public sealed record TurnStartData(int Turn);
public sealed record TurnEndData(int Turn, TurnEndReason Reason);
public sealed record StepStartData(int Turn, int Step);
public sealed record StepEndData(int Turn, int Step, string? Reason = null);
public sealed record EndSeedData(bool? Inherited = null);

public sealed record SystemMessageEventData(SystemMessage Message);
public sealed record DeveloperMessageEventData(DeveloperMessage Message, int? HeaderSeq = null);
public sealed record UserMessageEventData(UserMessage Message);
public sealed record AssistantMessageEventData(AssistantMessage Message, int Turn, int Step);
public sealed record ToolCallEventData(string CallId, string Name, string ArgumentsJson, int Turn, int Step);
public sealed record ToolResultEventData(ToolResultMessage Message, int Turn, int Step);
public sealed record RequestHeaderEventData(CallConfig Config, IReadOnlyList<ToolSchema> Tools);
