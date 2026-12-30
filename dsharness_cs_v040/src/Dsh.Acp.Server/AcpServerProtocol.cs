using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;

namespace Dsh.Acp.Server;

public static class AcpMethods
{
    public const string Initialize = "initialize";
    public const string SessionNew = "session/new";
    public const string SessionList = "session/list";
    public const string SessionResume = "session/resume";
    public const string SessionSetConfigOption = "session/set_config_option";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionClose = "session/close";
    public const string SessionUpdate = "session/update";
    public const string SessionRequestPermission = "session/request_permission";
}

public static class AcpStopReasons
{
    public const string EndTurn = "end_turn";
    public const string MaxTokens = "max_tokens";
    public const string Refusal = "refusal";
    public const string Cancelled = "cancelled";
}

public sealed record AcpAppStartupReady(bool Accepted);

public sealed record AcpLauncherHooks(
    IReadOnlyList<string> Args,
    Action<string> WriteHelpOut,
    Action<string> WriteErr,
    Func<int, ValueTask> RequestExitAsync,
    TextReader? InputOverride = null,
    TextWriter? OutputOverride = null);

public interface IAcpMcpBinder
{
    ValueTask<IAsyncDisposable> BindAsync(
        string sessionId,
        HarnessContext agentCtx,
        IReadOnlyList<JsonElement> mcpServers,
        CancellationToken ct);
}

public static class AcpAppKeys
{
    public static readonly ServiceKey<AcpLauncherHooks> LauncherHooks = new("acpLauncherHooks");
    public static readonly ServiceKey<AcpAppStartupReady> StartupReady = new("acpAppStartup");
    public static readonly ServiceKey<IAcpMcpBinder> McpBinder = new("acpMcpBinder");
}

public sealed record AcpJsonRpcError(int Code, string Message);

public sealed record AcpJsonRpcRequest(string Jsonrpc, long Id, string Method, JsonElement? Params = null);

public sealed record AcpJsonRpcNotification(string Jsonrpc, string Method, JsonElement? Params = null);

public sealed record AcpJsonRpcResponse(
    string Jsonrpc,
    JsonElement Id,
    JsonElement? Result = null,
    AcpJsonRpcError? Error = null);

public sealed class AcpRpcException(int code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public int Code { get; } = code;
}

public sealed record AcpPeerInfo(string Name, string Version);

public sealed record AcpInitializeRequest(
    int ProtocolVersion,
    JsonElement? ClientCapabilities = null,
    AcpPeerInfo? ClientInfo = null);

public sealed record AcpSessionCapabilityEntry();

public sealed record AcpSessionCapabilities(
    AcpSessionCapabilityEntry? List = null,
    AcpSessionCapabilityEntry? Resume = null,
    AcpSessionCapabilityEntry? Close = null);

public sealed record AcpPromptCapabilities(
    bool Image = false,
    bool Audio = false,
    bool EmbeddedContext = false);

public sealed record AcpMcpCapabilities(bool Http = true, bool Sse = false);

public sealed record AcpAgentCapabilities(
    bool LoadSession = false,
    AcpPromptCapabilities? PromptCapabilities = null,
    AcpMcpCapabilities? McpCapabilities = null,
    AcpSessionCapabilities? SessionCapabilities = null);

public sealed record AcpInitializeResponse(
    int ProtocolVersion,
    AcpAgentCapabilities AgentCapabilities,
    AcpPeerInfo AgentInfo);

public sealed record AcpConfigOptionValue(string Value, string Name, string? Description = null);

public sealed record AcpSessionConfigOption(
    string Id,
    string Name,
    string Type,
    string CurrentValue,
    IReadOnlyList<AcpConfigOptionValue> Options,
    string? Category = null);

public sealed record AcpNewSessionRequest(
    string Cwd,
    IReadOnlyList<JsonElement>? McpServers = null);

public sealed record AcpNewSessionResponse(
    string SessionId,
    IReadOnlyList<AcpSessionConfigOption>? ConfigOptions = null);

public sealed record AcpListSessionsRequest(string? Cwd = null, string? Cursor = null);

public sealed record AcpSessionSummary(
    string SessionId,
    string Cwd,
    string? Title = null,
    string? UpdatedAt = null);

public sealed record AcpListSessionsResponse(
    IReadOnlyList<AcpSessionSummary> Sessions,
    string? NextCursor = null);

public sealed record AcpResumeSessionRequest(
    string SessionId,
    string? Cwd = null,
    IReadOnlyList<JsonElement>? McpServers = null);

public sealed record AcpResumeSessionResponse(IReadOnlyList<AcpSessionConfigOption>? ConfigOptions = null);

public sealed record AcpSetConfigOptionRequest(string SessionId, string ConfigId, string Value);

public sealed record AcpSetConfigOptionResponse(IReadOnlyList<AcpSessionConfigOption> ConfigOptions);

public sealed record AcpCloseSessionRequest(string SessionId);
public sealed record AcpEmptyResponse();

public sealed record AcpContentBlock(
    string Type,
    string? Text = null,
    string? Data = null,
    string? MimeType = null);

public sealed record AcpPromptRequest(string SessionId, IReadOnlyList<AcpContentBlock> Prompt);
public sealed record AcpPromptResponse(string StopReason);
public sealed record AcpCancelNotification(string SessionId);

public sealed record AcpUpdateBody(
    string SessionUpdate,
    AcpContentBlock? Content = null,
    string? ToolCallId = null,
    string? Title = null,
    string? Status = null,
    JsonElement? RawInput = null,
    JsonElement? RawOutput = null);

public sealed record AcpSessionUpdateNotification(string SessionId, AcpUpdateBody Update);

public sealed record AcpPermissionOption(string OptionId, string Name, string Kind);

public sealed record AcpPermissionToolCall(
    string ToolCallId,
    string Title,
    string? Kind = null,
    JsonElement? RawInput = null);

public sealed record AcpRequestPermissionRequest(
    string SessionId,
    AcpPermissionToolCall ToolCall,
    IReadOnlyList<AcpPermissionOption> Options);

public sealed record AcpPermissionOutcome(string Outcome, string? OptionId = null);
public sealed record AcpRequestPermissionResponse(AcpPermissionOutcome Outcome);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(AcpJsonRpcError))]
[JsonSerializable(typeof(AcpJsonRpcRequest))]
[JsonSerializable(typeof(AcpJsonRpcNotification))]
[JsonSerializable(typeof(AcpJsonRpcResponse))]
[JsonSerializable(typeof(AcpPeerInfo))]
[JsonSerializable(typeof(AcpInitializeRequest))]
[JsonSerializable(typeof(AcpSessionCapabilityEntry))]
[JsonSerializable(typeof(AcpSessionCapabilities))]
[JsonSerializable(typeof(AcpPromptCapabilities))]
[JsonSerializable(typeof(AcpMcpCapabilities))]
[JsonSerializable(typeof(AcpAgentCapabilities))]
[JsonSerializable(typeof(AcpInitializeResponse))]
[JsonSerializable(typeof(AcpConfigOptionValue))]
[JsonSerializable(typeof(AcpSessionConfigOption))]
[JsonSerializable(typeof(AcpNewSessionRequest))]
[JsonSerializable(typeof(AcpNewSessionResponse))]
[JsonSerializable(typeof(AcpListSessionsRequest))]
[JsonSerializable(typeof(AcpSessionSummary))]
[JsonSerializable(typeof(AcpListSessionsResponse))]
[JsonSerializable(typeof(AcpResumeSessionRequest))]
[JsonSerializable(typeof(AcpResumeSessionResponse))]
[JsonSerializable(typeof(AcpSetConfigOptionRequest))]
[JsonSerializable(typeof(AcpSetConfigOptionResponse))]
[JsonSerializable(typeof(AcpCloseSessionRequest))]
[JsonSerializable(typeof(AcpEmptyResponse))]
[JsonSerializable(typeof(AcpContentBlock))]
[JsonSerializable(typeof(AcpPromptRequest))]
[JsonSerializable(typeof(AcpPromptResponse))]
[JsonSerializable(typeof(AcpCancelNotification))]
[JsonSerializable(typeof(AcpUpdateBody))]
[JsonSerializable(typeof(AcpSessionUpdateNotification))]
[JsonSerializable(typeof(AcpPermissionOption))]
[JsonSerializable(typeof(AcpPermissionToolCall))]
[JsonSerializable(typeof(AcpRequestPermissionRequest))]
[JsonSerializable(typeof(AcpPermissionOutcome))]
[JsonSerializable(typeof(AcpRequestPermissionResponse))]
public sealed partial class AcpServerJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
