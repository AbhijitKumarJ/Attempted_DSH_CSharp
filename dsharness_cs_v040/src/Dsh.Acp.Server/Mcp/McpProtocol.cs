using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Acp.Server.Mcp;

public static class McpMethods
{
    public const string Initialize = "initialize";
    public const string NotificationsInitialized = "notifications/initialized";
    public const string NotificationsCancelled = "notifications/cancelled";
    public const string NotificationsToolsListChanged = "notifications/tools/list_changed";
    public const string ToolsList = "tools/list";
    public const string ToolsCall = "tools/call";
    public const string ResourcesList = "resources/list";
    public const string ResourcesRead = "resources/read";
}

public sealed record McpRpcError(int Code, string Message, JsonElement? Data = null);

public sealed record McpRpcRequest(
    string Jsonrpc,
    long Id,
    string Method,
    JsonElement? Params = null);

public sealed record McpRpcNotification(
    string Jsonrpc,
    string Method,
    JsonElement? Params = null);

public sealed record McpRpcResponse(
    string Jsonrpc,
    JsonElement Id,
    JsonElement? Result = null,
    McpRpcError? Error = null);

public sealed class McpProtocolException(string message, int? rpcCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? RpcCode { get; } = rpcCode;
}

// --- Handshake ---

public sealed record McpImplementation(string Name, string Version);

public sealed record McpClientCapabilities();

public sealed record McpInitializeParams(
    string ProtocolVersion,
    McpClientCapabilities Capabilities,
    McpImplementation ClientInfo);

public sealed record McpServerCapabilities(
    JsonElement? Tools = null,
    JsonElement? Resources = null);

public sealed record McpInitializeResult(
    string ProtocolVersion,
    McpServerCapabilities? Capabilities = null,
    McpImplementation? ServerInfo = null,
    string? Instructions = null);

// --- Tools ---

public sealed record McpListToolsParams(string? Cursor = null);

public sealed record McpToolDefinition(
    string Name,
    string? Description = null,
    JsonElement? InputSchema = null);

public sealed record McpListToolsResult(
    IReadOnlyList<McpToolDefinition> Tools,
    string? NextCursor = null);

public sealed record McpCallToolParams(
    string Name,
    JsonElement? Arguments = null);

public sealed record McpContentItem(
    string Type,
    string? Text = null,
    string? Data = null,
    string? MimeType = null,
    McpResourceContents? Resource = null);

public sealed record McpCallToolResult(
    IReadOnlyList<McpContentItem>? Content = null,
    bool? IsError = null,
    JsonElement? StructuredContent = null);

// --- Resources ---

public sealed record McpListResourcesParams(string? Cursor = null);

public sealed record McpResourceDescriptor(
    string Uri,
    string Name,
    string? Description = null,
    string? MimeType = null);

public sealed record McpListResourcesResult(
    IReadOnlyList<McpResourceDescriptor> Resources,
    string? NextCursor = null);

public sealed record McpReadResourceParams(string Uri);

public sealed record McpResourceContents(
    string Uri,
    string? MimeType = null,
    string? Text = null,
    string? Blob = null);

public sealed record McpReadResourceResult(IReadOnlyList<McpResourceContents> Contents);

// --- Cancellation ---

public sealed record McpCancelledParams(long RequestId, string? Reason = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(McpRpcError))]
[JsonSerializable(typeof(McpRpcRequest))]
[JsonSerializable(typeof(McpRpcNotification))]
[JsonSerializable(typeof(McpRpcResponse))]
[JsonSerializable(typeof(McpImplementation))]
[JsonSerializable(typeof(McpClientCapabilities))]
[JsonSerializable(typeof(McpInitializeParams))]
[JsonSerializable(typeof(McpServerCapabilities))]
[JsonSerializable(typeof(McpInitializeResult))]
[JsonSerializable(typeof(McpListToolsParams))]
[JsonSerializable(typeof(McpToolDefinition))]
[JsonSerializable(typeof(McpListToolsResult))]
[JsonSerializable(typeof(McpCallToolParams))]
[JsonSerializable(typeof(McpContentItem))]
[JsonSerializable(typeof(McpCallToolResult))]
[JsonSerializable(typeof(McpListResourcesParams))]
[JsonSerializable(typeof(McpResourceDescriptor))]
[JsonSerializable(typeof(McpListResourcesResult))]
[JsonSerializable(typeof(McpReadResourceParams))]
[JsonSerializable(typeof(McpResourceContents))]
[JsonSerializable(typeof(McpReadResourceResult))]
[JsonSerializable(typeof(McpCancelledParams))]
[JsonSerializable(typeof(McpToolWireOutput))]
public sealed partial class McpJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
