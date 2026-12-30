using System.Text.Json;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Acp.Server.Mcp;

public sealed record RegisteredMcpTool(
    string Name,
    string Description,
    JsonElement InputSchema,
    Func<JsonElement, CancellationToken, ValueTask<McpToolExecutionResult>> InvokeAsync);

public sealed record McpToolExecutionResult(
    IReadOnlyList<ContentBlock> Content,
    bool IsError,
    JsonElement? StructuredContent = null);

public interface IMcpToolSink
{
    IAsyncDisposable RegisterTool(RegisteredMcpTool tool);
}

public interface IMcpInstructionSink
{
    IAsyncDisposable PublishInstructions(string serverName, string literalInstructions);
}

public interface IMcpResourceProvider
{
    string ServerName { get; }
    Task<IReadOnlyList<McpResourceDescriptor>> ListResourcesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<McpResourceContents>> ReadResourceAsync(string uri, CancellationToken ct = default);
}

public interface IMcpResourceRegistry
{
    IAsyncDisposable RegisterProvider(IMcpResourceProvider provider);
}

public static class McpSeamKeys
{
    public static readonly ServiceKey<IMcpToolSink> ToolSink = new("mcpToolSink");
    public static readonly ServiceKey<IMcpInstructionSink> InstructionSink = new("mcpInstructionSink");
    public static readonly ServiceKey<IMcpResourceRegistry> ResourceRegistry = new("mcpResources");

    /// <summary>Tag carrying the per-session seam bundle; avoids global service-name collisions.</summary>
    public static readonly object SessionSeams = new();
}

/// <summary>Seams resolved for one ACP session, attached to that session's agent context.</summary>
public sealed record McpSeamBundle(
    IMcpToolSink? ToolSink,
    IMcpInstructionSink? InstructionSink,
    IMcpResourceRegistry? ResourceRegistry);
