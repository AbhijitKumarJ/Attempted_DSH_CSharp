using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Acp.Server.Mcp;

/// <summary>
/// One live MCP connection bound to one ACP session's <c>agentCtx</c>. Discovered tools,
/// literal instructions and resource providers are scoped registrations that disappear
/// when this client is disposed.
/// </summary>
public sealed partial class McpSessionClient : IMcpResourceProvider, IAsyncDisposable
{
    private const string SupportedProtocolVersion = "2025-03-26";

    private readonly string _serverName;
    private readonly IMcpTransport _transport;
    private readonly HarnessContext _agentCtx;
    private readonly int _maxInstructionBytes;
    private readonly int _toolCallTimeoutMs;

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly List<IAsyncDisposable> _toolRegistrations = [];
    private IAsyncDisposable? _instructionRegistration;
    private IAsyncDisposable? _resourceRegistration;
    private int _disposed;

    public string ServerName => _serverName;
    public string? NegotiatedProtocolVersion { get; private set; }
    public IReadOnlyList<string> RegisteredToolNames { get; private set; } = [];

    [GeneratedRegex(@"[^A-Za-z0-9_-]")]
    private static partial Regex NonIdentifierChar();

    public McpSessionClient(
        string serverName,
        IMcpTransport transport,
        HarnessContext agentCtx,
        int maxInstructionBytes = 8192,
        int toolCallTimeoutMs = 60_000)
    {
        _serverName = serverName;
        _transport = transport;
        _agentCtx = agentCtx;
        _maxInstructionBytes = maxInstructionBytes;
        _toolCallTimeoutMs = toolCallTimeoutMs;
    }

    public async Task ConnectAndDiscoverAsync(CancellationToken ct)
    {
        var initResult = await _transport.RequestAsync<McpInitializeParams, McpInitializeResult>(
            McpMethods.Initialize,
            new McpInitializeParams(
                ProtocolVersion: SupportedProtocolVersion,
                Capabilities: new McpClientCapabilities(),
                ClientInfo: new McpImplementation("dsh-acp-mcp", "1.0.0")),
            ct).ConfigureAwait(false);

        NegotiatedProtocolVersion = string.IsNullOrWhiteSpace(initResult.ProtocolVersion)
            ? SupportedProtocolVersion
            : initResult.ProtocolVersion;

        if (_transport is StreamableHttpMcpTransport httpTransport)
            httpTransport.SetNegotiatedProtocolVersion(NegotiatedProtocolVersion);

        await _transport.NotifyAsync<object>(McpMethods.NotificationsInitialized, null, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(initResult.Instructions)
            && Encoding.UTF8.GetByteCount(initResult.Instructions) <= _maxInstructionBytes
            && Seam(McpSeamKeys.InstructionSink, b => b.InstructionSink) is { } instructionSink)
        {
            _instructionRegistration = instructionSink.PublishInstructions(_serverName, initResult.Instructions);
        }

        // Initial discovery must succeed before session/new or session/resume is accepted.
        var initialTools = await FetchAllToolsAsync(ct).ConfigureAwait(false);
        await SwapToolRegistrationsAsync(initialTools).ConfigureAwait(false);

        if (initResult.Capabilities?.Resources is { ValueKind: JsonValueKind.Object }
            && Seam(McpSeamKeys.ResourceRegistry, b => b.ResourceRegistry) is { } resourceRegistry)
        {
            _resourceRegistration = resourceRegistry.RegisterProvider(this);
        }

        _transport.NotificationReceived += OnNotification;
    }

    public async Task<IReadOnlyList<McpResourceDescriptor>> ListResourcesAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var all = new List<McpResourceDescriptor>();
        string? cursor = null;

        do
        {
            var page = await _transport.RequestAsync<McpListResourcesParams, McpListResourcesResult>(
                McpMethods.ResourcesList,
                cursor is null ? new McpListResourcesParams() : new McpListResourcesParams(cursor),
                ct).ConfigureAwait(false);

            all.AddRange(page.Resources);
            cursor = string.IsNullOrWhiteSpace(page.NextCursor) ? null : page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    public async Task<IReadOnlyList<McpResourceContents>> ReadResourceAsync(string uri, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var res = await _transport.RequestAsync<McpReadResourceParams, McpReadResourceResult>(
            McpMethods.ResourcesRead,
            new McpReadResourceParams(uri),
            ct).ConfigureAwait(false);

        return res.Contents;
    }

    private void OnNotification(string method, JsonElement? payload)
    {
        if (method == McpMethods.NotificationsToolsListChanged && Volatile.Read(ref _disposed) == 0)
            _ = RefreshToolsBestEffortAsync();
    }

    private async Task RefreshToolsBestEffortAsync()
    {
        if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // Fetch before touching current registrations so a failed refresh keeps the prior generation.
            var refreshed = await FetchAllToolsAsync(cts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0) return;

            await SwapToolRegistrationsAsync(refreshed).ConfigureAwait(false);
        }
        catch
        {
            // Retain previous tool generation on refresh failure.
        }
        finally
        {
            try { _refreshGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<IReadOnlyList<McpToolDefinition>> FetchAllToolsAsync(CancellationToken ct)
    {
        var all = new List<McpToolDefinition>();
        string? cursor = null;
        var pages = 0;

        do
        {
            if (++pages > 64)
                throw new McpProtocolException($"MCP server '{_serverName}' exceeded maximum tools/list pagination depth.");

            var page = await _transport.RequestAsync<McpListToolsParams, McpListToolsResult>(
                McpMethods.ToolsList,
                cursor is null ? new McpListToolsParams() : new McpListToolsParams(cursor),
                ct).ConfigureAwait(false);

            all.AddRange(page.Tools);
            cursor = string.IsNullOrWhiteSpace(page.NextCursor) ? null : page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    /// <summary>
    /// Prefer the bundle attached by this session's binder; fall back to host-provided services
    /// so embedders can mount their own sinks without the binder knowing about them.
    /// </summary>
    private T? Seam<T>(ServiceKey<T> key, Func<McpSeamBundle, T?> select) where T : class
    {
        if (_agentCtx.TryGetTag<McpSeamBundle>(McpSeamKeys.SessionSeams, out var bundle) && bundle is not null)
        {
            var fromBundle = select(bundle);
            if (fromBundle is not null) return fromBundle;
        }
        return _agentCtx.TryGet(key);
    }

    private async Task SwapToolRegistrationsAsync(IReadOnlyList<McpToolDefinition> definitions)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var toolSink = Seam(McpSeamKeys.ToolSink, b => b.ToolSink);
        if (toolSink is null && definitions.Count > 0)
            throw new McpProtocolException(
                $"MCP server '{_serverName}' declared {definitions.Count} tool(s) but no tool sink is mounted in the agent scope.");

        var nextRegistrations = new List<IAsyncDisposable>(definitions.Count);
        var nextNames = new List<string>(definitions.Count);

        var safeServer = SanitizeIdentifier(_serverName);
        foreach (var def in definitions)
        {
            var qualifiedName = $"mcp__{safeServer}__{SanitizeIdentifier(def.Name)}";
            var schema = def.InputSchema is { ValueKind: JsonValueKind.Object } s
                ? s.Clone()
                : DefaultEmptyObjectSchema();

            nextNames.Add(qualifiedName);

            if (toolSink is not null)
            {
                var remoteName = def.Name;
                var reg = toolSink.RegisterTool(new RegisteredMcpTool(
                    Name: qualifiedName,
                    Description: def.Description ?? $"MCP tool '{remoteName}' from server '{_serverName}'.",
                    InputSchema: schema,
                    InvokeAsync: (args, ct) => InvokeRemoteToolAsync(remoteName, args, ct)));
                nextRegistrations.Add(reg);
            }
        }

        var previous = _toolRegistrations.ToArray();
        _toolRegistrations.Clear();
        _toolRegistrations.AddRange(nextRegistrations);
        RegisteredToolNames = nextNames;

        for (var i = previous.Length - 1; i >= 0; i--)
        {
            try { await previous[i].DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async ValueTask<McpToolExecutionResult> InvokeRemoteToolAsync(
        string remoteToolName,
        JsonElement arguments,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var timeoutCts = new CancellationTokenSource(_toolCallTimeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var result = await _transport.RequestAsync<McpCallToolParams, McpCallToolResult>(
            McpMethods.ToolsCall,
            new McpCallToolParams(remoteToolName, arguments),
            linked.Token).ConfigureAwait(false);

        var blocks = ProjectContentBlocks(result.Content);
        return new McpToolExecutionResult(
            Content: blocks,
            IsError: result.IsError ?? false,
            StructuredContent: result.StructuredContent?.Clone());
    }

    private static IReadOnlyList<ContentBlock> ProjectContentBlocks(IReadOnlyList<McpContentItem>? items)
    {
        if (items is null || items.Count == 0) return [];

        var blocks = new List<ContentBlock>(items.Count);
        foreach (var item in items)
        {
            switch (item.Type)
            {
                case "text":
                    blocks.Add(new TextBlock(item.Text ?? string.Empty));
                    break;

                case "image" when !string.IsNullOrEmpty(item.Data):
                    blocks.Add(new ImageBlock($"mcp_img_{Guid.NewGuid():N}", item.MimeType ?? "image/png"));
                    break;

                case "resource" when item.Resource is { } res:
                    if (!string.IsNullOrEmpty(res.Text))
                        blocks.Add(new TextBlock(res.Text));
                    else
                        blocks.Add(new TextBlock($"[MCP binary resource: {res.Uri} ({res.MimeType ?? "application/octet-stream"})]"));
                    break;

                default:
                    blocks.Add(new TextBlock($"[MCP {item.Type} content omitted]"));
                    break;
            }
        }
        return blocks;
    }

    private static string SanitizeIdentifier(string raw)
    {
        var cleaned = NonIdentifierChar().Replace(raw.Trim(), "_");
        return string.IsNullOrEmpty(cleaned) ? "unnamed" : cleaned;
    }

    private static JsonElement DefaultEmptyObjectSchema()
    {
        using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        return doc.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _transport.NotificationReceived -= OnNotification;

        // Wait for any in-flight list_changed refresh so it cannot register tools after unwind.
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_resourceRegistration is not null)
            {
                try { await _resourceRegistration.DisposeAsync().ConfigureAwait(false); } catch { }
                _resourceRegistration = null;
            }

            for (var i = _toolRegistrations.Count - 1; i >= 0; i--)
            {
                try { await _toolRegistrations[i].DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _toolRegistrations.Clear();
            RegisteredToolNames = [];

            if (_instructionRegistration is not null)
            {
                try { await _instructionRegistration.DisposeAsync().ConfigureAwait(false); } catch { }
                _instructionRegistration = null;
            }
        }
        finally
        {
            _refreshGate.Release();
        }

        await _transport.DisposeAsync().ConfigureAwait(false);
        _refreshGate.Dispose();
    }
}
