using System.Collections.Concurrent;
using System.Text.Json;
using Cordis.Net;
using Dsh.Acp.Server;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Acp.Server.Mcp;

/// <summary>Wire representation of an MCP tool call, serialized through the AOT context.</summary>
public sealed record McpToolWireOutput(
    JsonElement? StructuredContent,
    IReadOnlyList<ContentBlock> Content,
    bool IsError);

/// <summary>
/// Production tool sink: registers discovered MCP tools on the agent-scoped
/// <see cref="ToolsService"/> so they are callable by the agent and unregister on disposal.
/// </summary>
public sealed class HarnessMcpToolSink(HarnessContext agentCtx) : IMcpToolSink
{
    public IAsyncDisposable RegisterTool(RegisteredMcpTool tool)
    {
        var tools = agentCtx.TryGet(ToolsKeys.Tools)
            ?? throw new AcpRpcException(-32000, "MCP tools require the @dsh/tools service in the agent scope.");
        return tools.Register(new McpToolDefinitionBridge(tool));
    }

    private sealed class McpToolDefinitionBridge(RegisteredMcpTool tool) : IToolDefinition
    {
        private static readonly JsonElement EmptyOutputSchema = ParseEmptyOutputSchema();

        public string Name => tool.Name;
        public string Description => tool.Description;
        public JsonElement ParameterSchema => tool.InputSchema;
        public JsonElement OutputSchema => EmptyOutputSchema;
        public bool DeferLoading => false;
        public int? TimeoutMs => null;

        public bool IsConcurrencySafe(JsonElement arguments) => false;

        public async ValueTask<ToolInvokeOutcome> InvokeRawAsync(JsonElement arguments, ToolRunContext runContext)
        {
            var result = await tool.InvokeAsync(arguments, runContext.CancellationToken).ConfigureAwait(false);
            var canonical = LosslessJson.SerializeToElement(new McpToolWireOutput(
                result.StructuredContent?.Clone(),
                result.Content,
                result.IsError));
            return new ToolInvokeOutcome(canonical, result.Content);
        }

        private static JsonElement ParseEmptyOutputSchema()
        {
            using var doc = JsonDocument.Parse("""{"type":"object"}""");
            return doc.RootElement.Clone();
        }
    }
}

/// <summary>Publishes literal MCP server instructions as agent-scoped prompt sections.</summary>
public sealed class HarnessMcpInstructionSink(HarnessContext agentCtx) : IMcpInstructionSink
{
    public IAsyncDisposable PublishInstructions(string serverName, string literalInstructions)
    {
        var prompt = agentCtx.TryGet(SystemPromptKeys.SystemPrompt)
            ?? throw new AcpRpcException(-32000, "MCP instructions require the @dsh/system-prompt service in the agent scope.");
        return prompt.RegisterSection(new PromptSection(
            $"mcp-instructions:{serverName}",
            literalInstructions,
            Priority: 10));
    }
}

/// <summary>
/// Scoped registry of resource providers discovered from MCP servers. Providers are removed
/// with their session binding so no resource is reachable after the agent scope unloads.
/// </summary>
public sealed class ScopedMcpResourceRegistry : IMcpResourceRegistry
{
    private readonly ConcurrentDictionary<string, IMcpResourceProvider> _providers = new(StringComparer.Ordinal);

    public ICollection<IMcpResourceProvider> Providers => _providers.Values;

    public IAsyncDisposable RegisterProvider(IMcpResourceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providers[provider.ServerName] = provider;
        return new CallbackDisposable(() => _providers.TryRemove(provider.ServerName, out _));
    }

    public async Task<IReadOnlyList<McpResourceContents>> ReadAsync(string uri, CancellationToken ct = default)
    {
        var all = new List<McpResourceContents>();
        foreach (var provider in _providers.Values)
        {
            ct.ThrowIfCancellationRequested();
            all.AddRange(await provider.ReadResourceAsync(uri, ct).ConfigureAwait(false));
        }
        return all;
    }

    private sealed class CallbackDisposable(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
    }
}
