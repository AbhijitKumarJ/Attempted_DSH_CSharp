using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Sdk.Protocol;

public static class SdkProtocolConstants
{
    public const string ServerName = "deepseek-harness-sdk-runtime";
    public const string ServerVersion = "0.0.1";
}

public static class SdkMethods
{
    // Client -> Server requests
    public const string Initialize = "initialize";
    public const string SessionPrompt = "session/prompt";
    public const string SessionQuery = "session/query";
    public const string SessionResume = "session/resume";
    public const string SessionWait = "session/wait";
    public const string WorkingDirectoryGet = "session/working-directory/get";
    public const string WorkingDirectorySet = "session/working-directory/set";
    public const string Shutdown = "shutdown";

    // Server -> Client requests (opt-in)
    public const string ApprovalRequest = "approval/request";
    public const string UserQuestionAsk = "user-question/ask";

    // Server -> Client notifications
    public const string UserQuestionCancelled = "user-question.cancelled";
    public const string SessionEvent = "session.event";
    public const string SessionStatus = "session.status";
    public const string SessionQueryCompleted = "session.query.completed";
    public const string SubagentStarted = "subagent.started";
    public const string SubagentFinished = "subagent.finished";
}

public sealed class JsonRpcResponseError(int code, string message, JsonElement? data = null)
    : Exception($"JSON-RPC error {code}: {message}")
{
    public int Code { get; } = code;
    public string RpcMessage { get; } = message;
    public JsonElement? ErrorData { get; } = data;
}

// --- Handshake ---

public sealed record SdkHostCapabilities(bool? UserQuestions = null);

public sealed record InitializeParams(
    string Cwd,
    string Provider,
    string Model,
    bool? ApprovalRequests = null,
    string? ReasoningEffort = null,
    int? MaxTokens = null,
    SdkHostCapabilities? Capabilities = null);

public sealed record ServerInfo(string Name, string Version);
public sealed record InitializeResult(ServerInfo ServerInfo);

// --- Prompt / Query / Resume / Wait / CWD ---

/// <summary>
/// Accepts ordinary ContentBlock shapes plus inline base64 encoded images ({ type: "image", data, mimeType }).
/// </summary>
public sealed record SdkEncodedImageBlock(string Data, string MimeType);

public sealed record SessionPromptParams(string SessionId, IReadOnlyList<JsonElement> ContentBlocks);
public sealed record SessionPromptResult(string MessageId);

public sealed record CommandResultPayload(string Kind, string Text); // "success" | "error"

public sealed record CommandExecution(string CommandId, string Name, CommandResultPayload Result);

public sealed record SessionQueryParams(
    string SessionId,
    string? Input = null,
    IReadOnlyList<JsonElement>? ContentBlocks = null);

public sealed record SessionQueryResult(
    string Kind, // "prompt" | "command"
    string? MessageId = null,
    CommandExecution? Execution = null);

public sealed record SessionResumeParams(string SessionId);
public sealed record SessionWaitParams(string SessionId);

public sealed record SessionWorkingDirectoryParams(string SessionId);
public sealed record SessionWorkingDirectorySetParams(string SessionId, string Directory);
public sealed record SessionWorkingDirectoryResult(string Directory);

// --- Bidirectional Approval & User Question Bridges ---

public sealed record ApprovalRequestParams(
    string SessionId,
    string ToolName,
    string? CallId,
    string Reason,
    JsonElement? Detail = null);

public sealed record ApprovalRequestResult(string Outcome); // "allowed-once" | "rejected" | "cancelled"

public sealed record SdkUserQuestionOption(string Label, string? Description = null);

/// <summary>Presentation intent for plan review or approval questions.</summary>
public sealed record SdkUserQuestionIntent(
    string Kind, // "plan-review" | "approval"
    string Approve,
    string? CallId = null,
    string? Reject = null,
    string? Always = null);

public sealed record SdkUserQuestionItem(
    string Id,
    string Question,
    string? Detail = null,
    string? Header = null,
    IReadOnlyList<SdkUserQuestionOption>? Options = null,
    bool? MultiSelect = null,
    SdkUserQuestionIntent? Intent = null);

public sealed record SdkUserQuestionRequest(
    string RequestId,
    string SessionId,
    IReadOnlyList<SdkUserQuestionItem> Questions);

public sealed record SdkUserQuestionAnswerItem(
    string Id,
    IReadOnlyList<string> Selected,
    string? Custom = null);

/// <summary>Host reply: either <c>{ answers: [...] }</c> or <c>{ cancelled: true }</c>.</summary>
public sealed record SdkUserQuestionResult(
    IReadOnlyList<SdkUserQuestionAnswerItem>? Answers = null,
    bool? Cancelled = null);

public sealed record SdkUserQuestionCancelled(string RequestId, string SessionId);

// --- Server -> Client Notifications ---

public sealed record SessionEventNotification(string SessionId, SessionEvent Event);
public sealed record SessionStatusNotification(string SessionId, string Status); // "idle" | "running"

public sealed record SessionQueryCompletedNotification(
    string SessionId,
    string CommandId,
    string FinalResponse,
    string FinishReason);

public sealed record SubagentRunEndInfo(
    string Provider,
    string Id,
    string ParentSessionId,
    bool Local,
    string StopReason,
    IReadOnlyList<Dsh.Llm.Core.ContentBlock>? LastAssistantMessage = null,
    string? Diagnostic = null);

public sealed record SubagentStartedNotification(
    string SessionId,
    string ParentSessionId,
    string? Name = null);

public sealed record SubagentFinishedNotification(
    string SessionId,
    string ParentSessionId,
    string Status, // "ok" | "error"
    string StopReason,
    string? LastAssistantMessage = null);

// --- JSON-RPC 2.0 Wire Envelopes ---

public sealed record JsonRpcErrorObject(
    int Code,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Data = null);

public sealed record JsonRpcRequestFrame(
    string Jsonrpc,
    string Id,
    string Method,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Params = null);

public sealed record JsonRpcNotificationFrame(
    string Jsonrpc,
    string Method,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Params = null);

public sealed record JsonRpcResponseFrame(
    string Jsonrpc,
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Result = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonRpcErrorObject? Error = null);
