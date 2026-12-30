using System.Text.Json;
using Cordis.Net;
using Dsh.Acp.Server;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;

namespace Dsh.Acp.Server.Mcp;

public sealed record AcpMcpBinderConfig(
    int StartupTimeoutMs = 15_000,
    int ToolCallTimeoutMs = 60_000,
    int MaxInstructionBytes = 8_192,
    int MaxServersPerSession = 16,
    IReadOnlySet<string>? PassthroughEnv = null);

public sealed class AcpMcpBinderPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-acp-mcp-binder";
    public IReadOnlyList<string> Inject => [];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = config as AcpMcpBinderConfig ?? new AcpMcpBinderConfig();
        ctx.Provide(AcpAppKeys.McpBinder, new AcpMcpBinder(cfg));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Connects all MCP servers declared for one ACP session. Every declaration is validated
/// before any transport opens; a partial failure unwinds all already-connected clients.
/// </summary>
public sealed class AcpMcpBinder : IAcpMcpBinder
{
    public delegate IMcpTransport TransportFactory(AcpMcpServerDeclaration declaration, string workingDirectory);

    private readonly AcpMcpBinderConfig _config;
    private readonly TransportFactory _transportFactory;

    public AcpMcpBinder(AcpMcpBinderConfig? config = null, TransportFactory? transportFactory = null)
    {
        _config = config ?? new AcpMcpBinderConfig();
        _transportFactory = transportFactory ?? CreateDefaultTransport;
    }

    public async ValueTask<IAsyncDisposable> BindAsync(
        string sessionId,
        HarnessContext agentCtx,
        IReadOnlyList<JsonElement> mcpServers,
        CancellationToken ct)
    {
        if (mcpServers.Count == 0)
            return EmptyBinding.Instance;

        var sessionCtx = BuildSessionContext(agentCtx);

        // Validate everything before opening a subprocess or socket.
        var declarations = AcpMcpDeclarationParser.ParseAll(mcpServers, _config.MaxServersPerSession);
        var sessionCwd = ResolveSessionCwd(sessionId, agentCtx);

        var connected = new List<McpSessionClient>(declarations.Count);

        try
        {
            foreach (var decl in declarations)
            {
                ct.ThrowIfCancellationRequested();

                using var startupTimeoutCts = new CancellationTokenSource(_config.StartupTimeoutMs);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, startupTimeoutCts.Token);

                var transport = _transportFactory(decl, sessionCwd);
                var client = new McpSessionClient(
                    serverName: decl.Name,
                    transport: transport,
                    agentCtx: sessionCtx,
                    maxInstructionBytes: _config.MaxInstructionBytes,
                    toolCallTimeoutMs: _config.ToolCallTimeoutMs);

                try
                {
                    await client.ConnectAndDiscoverAsync(linked.Token).ConfigureAwait(false);
                    connected.Add(client);
                }
                catch
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            return new CompositeMcpBinding(connected);
        }
        catch (AcpRpcException)
        {
            await DisposeAllLifoAsync(connected).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await DisposeAllLifoAsync(connected).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await DisposeAllLifoAsync(connected).ConfigureAwait(false);
            throw new AcpRpcException(-32000, $"Failed to bind ACP MCP servers for session '{sessionId}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Builds a per-session seam bundle on a tagged child context. Bundles are carried on the
    /// context rather than registered as named services, so concurrent sessions can never
    /// reuse each other's sinks. Host-provided service seams take precedence when present.
    /// </summary>
    private static HarnessContext BuildSessionContext(HarnessContext agentCtx)
    {
        var toolSink = agentCtx.TryGet(McpSeamKeys.ToolSink)
            ?? (agentCtx.TryGet(ToolsKeys.Tools, out _) ? new HarnessMcpToolSink(agentCtx) : null);
        var instructionSink = agentCtx.TryGet(McpSeamKeys.InstructionSink)
            ?? (agentCtx.TryGet(SystemPromptKeys.SystemPrompt, out _) ? new HarnessMcpInstructionSink(agentCtx) : null);
        var resourceRegistry = agentCtx.TryGet(McpSeamKeys.ResourceRegistry) ?? new ScopedMcpResourceRegistry();

        return agentCtx.WithTag(
            McpSeamKeys.SessionSeams,
            new McpSeamBundle(toolSink, instructionSink, resourceRegistry));
    }

    private IMcpTransport CreateDefaultTransport(AcpMcpServerDeclaration declaration, string workingDirectory) =>
        declaration switch
        {
            AcpStdioMcpDeclaration stdio => StdioMcpTransport.Spawn(
                stdio,
                workingDirectory,
                passthroughEnv: _config.PassthroughEnv),

            AcpHttpMcpDeclaration http => new StreamableHttpMcpTransport(
                http,
                requestTimeout: TimeSpan.FromMilliseconds(_config.ToolCallTimeoutMs)),

            _ => throw new AcpRpcException(-32602, $"Unsupported MCP declaration type '{declaration.GetType().Name}'.")
        };

    private static string ResolveSessionCwd(string sessionId, HarnessContext agentCtx)
    {
        if (agentCtx.TryGet(SessionKeys.Sessions, out var store)
            && store.Get(sessionId) is { } session
            && !string.IsNullOrWhiteSpace(session.Header.Cwd))
        {
            return session.Header.Cwd;
        }

        return Directory.GetCurrentDirectory();
    }

    private static async ValueTask DisposeAllLifoAsync(List<McpSessionClient> clients)
    {
        for (var i = clients.Count - 1; i >= 0; i--)
        {
            try { await clients[i].DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private sealed class CompositeMcpBinding(List<McpSessionClient> clients) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var errors = new List<Exception>();
            for (var i = clients.Count - 1; i >= 0; i--)
            {
                try { await clients[i].DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { errors.Add(ex); }
            }

            if (errors.Count == 1) throw errors[0];
            if (errors.Count > 1) throw new AggregateException("One or more MCP session bindings failed to dispose.", errors);
        }
    }

    private sealed class EmptyBinding : IAsyncDisposable
    {
        public static readonly EmptyBinding Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
