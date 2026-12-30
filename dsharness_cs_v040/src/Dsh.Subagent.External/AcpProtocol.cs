using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Subagent.External;

public enum AcpPermissionPolicy
{
    DenyAll,
    AllowOnce
}

public sealed record AcpClientInfo(string Name, string Version);

public sealed record AcpClientCapabilities(
    bool FsReadTextFile = false,
    bool FsWriteTextFile = false,
    bool Terminal = false);

public sealed record AcpInitializeParams(
    int ProtocolVersion,
    AcpClientCapabilities ClientCapabilities,
    AcpClientInfo ClientInfo);

public sealed record AcpInitializeResult(int ProtocolVersion, JsonElement? AgentCapabilities = null);

public sealed record AcpNewSessionParams(string Cwd, IReadOnlyList<JsonElement> McpServers);

public sealed record AcpNewSessionResult(string SessionId);

public sealed record AcpPromptContentBlock(string Type, string? Text = null);

public sealed record AcpPromptParams(string SessionId, IReadOnlyList<AcpPromptContentBlock> Prompt);

public sealed record AcpPromptResult(string StopReason);

public sealed record AcpCancelNotificationParams(string SessionId);

public sealed record AcpSessionUpdateParams(string SessionId, AcpSessionUpdate Update);

public sealed record AcpSessionUpdate(string SessionUpdate, AcpPromptContentBlock? Content = null);

public sealed record AcpPermissionOption(string OptionId, string Name, string Kind);

public sealed record AcpRequestPermissionParams(
    string SessionId,
    IReadOnlyList<AcpPermissionOption> Options,
    JsonElement? ToolCall = null);

public sealed record AcpPermissionOutcome(string Outcome, string? OptionId = null);

public sealed record AcpRequestPermissionResult(AcpPermissionOutcome Outcome);

public sealed record AcpRpcError(int Code, string Message);

public sealed record AcpRpcRequestEnvelope(
    string Jsonrpc,
    long Id,
    string Method,
    JsonElement? Params = null);

public sealed record AcpRpcNotificationEnvelope(
    string Jsonrpc,
    string Method,
    JsonElement? Params = null);

public sealed record AcpRpcResponseEnvelope(
    string Jsonrpc,
    JsonElement Id,
    JsonElement? Result = null,
    AcpRpcError? Error = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(AcpClientInfo))]
[JsonSerializable(typeof(AcpClientCapabilities))]
[JsonSerializable(typeof(AcpInitializeParams))]
[JsonSerializable(typeof(AcpInitializeResult))]
[JsonSerializable(typeof(AcpNewSessionParams))]
[JsonSerializable(typeof(AcpNewSessionResult))]
[JsonSerializable(typeof(AcpPromptContentBlock))]
[JsonSerializable(typeof(AcpPromptParams))]
[JsonSerializable(typeof(AcpPromptResult))]
[JsonSerializable(typeof(AcpCancelNotificationParams))]
[JsonSerializable(typeof(AcpSessionUpdateParams))]
[JsonSerializable(typeof(AcpSessionUpdate))]
[JsonSerializable(typeof(AcpPermissionOption))]
[JsonSerializable(typeof(AcpRequestPermissionParams))]
[JsonSerializable(typeof(AcpPermissionOutcome))]
[JsonSerializable(typeof(AcpRequestPermissionResult))]
[JsonSerializable(typeof(AcpRpcError))]
[JsonSerializable(typeof(AcpRpcRequestEnvelope))]
[JsonSerializable(typeof(AcpRpcNotificationEnvelope))]
[JsonSerializable(typeof(AcpRpcResponseEnvelope))]
public sealed partial class AcpJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
