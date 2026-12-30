using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Acp.Server;
using Dsh.Acp.Server.Mcp;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Session.Persistence.Jsonl;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Acp.Server.Tests;

public sealed class AcpMcpBinderTests
{
    [Theory]
    [InlineData("""{"type":"sse","name":"legacy","url":"https://example.com/sse"}""", "sse")]
    [InlineData("""{"type":"stdio","name":"rel","command":"./bin/mcp"}""", "relative command path")]
    [InlineData("""{"type":"http","name":"badurl","url":"ftp://example.com/mcp"}""", "http:// or https://")]
    public void Parser_RejectsUnsupportedOrUnsafeDeclarations(string json, string expectedMessageFragment)
    {
        using var doc = JsonDocument.Parse(json);
        var ex = Assert.Throws<AcpRpcException>(() =>
            AcpMcpDeclarationParser.ParseAll([doc.RootElement.Clone()]));

        Assert.Equal(-32602, ex.Code);
        Assert.Contains(expectedMessageFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parser_RejectsDuplicateNames()
    {
        using var d1 = JsonDocument.Parse("""{"name":"dup","command":"one"}""");
        using var d2 = JsonDocument.Parse("""{"name":"dup","command":"two"}""");
        var ex = Assert.Throws<AcpRpcException>(() =>
            AcpMcpDeclarationParser.ParseAll([d1.RootElement.Clone(), d2.RootElement.Clone()]));

        Assert.Equal(-32602, ex.Code);
        Assert.Contains("Duplicate MCP server name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioMcp_DiscoversTools_PublishesInstructions_RefreshesSafely_AndUnwindsOnDispose()
    {
        var toolSink = new InMemoryToolSink();
        var instructionSink = new InMemoryInstructionSink();
        var resourceRegistry = new InMemoryResourceRegistry();

        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        ctx.Provide(McpSeamKeys.ToolSink, toolSink);
        ctx.Provide(McpSeamKeys.InstructionSink, instructionSink);
        ctx.Provide(McpSeamKeys.ResourceRegistry, resourceRegistry);

        var failNextToolsList = 0;
        var listGeneration = 1;
        var toolsListRequests = 0;
        var notifyToolsChanged = new TaskCompletionSource<Func<Task>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var binder = new AcpMcpBinder(
            transportFactory: (_, _) => CreatePipeMcpTransport(async (reader, writer, ct) =>
            {
                notifyToolsChanged.TrySetResult(() =>
                    writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}"""));

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var method = root.GetProperty("method").GetString();
                    if (!root.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetInt64();

                    if (method == "initialize")
                    {
                        await writer.WriteLineAsync(RpcResult(id,
                            """{"protocolVersion":"2025-03-26","capabilities":{"tools":{},"resources":{}},"instructions":"Use repo_search before editing."}"""));
                    }
                    else if (method == "tools/list")
                    {
                        Interlocked.Increment(ref toolsListRequests);
                        if (Volatile.Read(ref failNextToolsList) != 0)
                        {
                            await writer.WriteLineAsync(RpcError(id, -32000, "temporary backend outage"));
                        }
                        else if (Volatile.Read(ref listGeneration) == 1)
                        {
                            await writer.WriteLineAsync(RpcResult(id,
                                """{"tools":[{"name":"search","description":"Search files","inputSchema":{"type":"object","properties":{"q":{"type":"string"}}}}]}"""));
                        }
                        else
                        {
                            await writer.WriteLineAsync(RpcResult(id,
                                """{"tools":[{"name":"search_v2","description":"Search v2","inputSchema":{"type":"object"}}]}"""));
                        }
                    }
                    else if (method == "tools/call")
                    {
                        var q = root.GetProperty("params").GetProperty("arguments").GetProperty("q").GetString();
                        await writer.WriteLineAsync(RpcResult(id,
                            "{\"content\":[{\"type\":\"text\",\"text\":\"match:" + q + "\"}],\"isError\":false}"));
                    }
                }
            }));

        using var declDoc = JsonDocument.Parse("""{"name":"repo","command":"fake-mcp","args":[]}""");
        var binding = await binder.BindAsync("sess_1", ctx, [declDoc.RootElement.Clone()], CancellationToken.None);

        // 1. Initial tool, instructions, and resource provider are registered.
        Assert.True(toolSink.Tools.TryGetValue("mcp__repo__search", out var searchTool));
        Assert.NotNull(searchTool);
        Assert.Equal("Use repo_search before editing.", instructionSink.Instructions["repo"]);
        Assert.True(resourceRegistry.Providers.ContainsKey("repo"));

        // 2. The adapted tool proxies through MCP tools/call.
        using var argDoc = JsonDocument.Parse("""{"q":"hello"}""");
        var callResult = await searchTool.InvokeAsync(argDoc.RootElement.Clone(), CancellationToken.None);
        Assert.False(callResult.IsError);
        Assert.Equal("match:hello", Assert.IsType<TextBlock>(Assert.Single(callResult.Content)).Text);

        // 3. A failing tools/list_changed refresh retains the previous tool generation.
        var triggerRefresh = await notifyToolsChanged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref failNextToolsList, 1);
        await triggerRefresh();
        await SpinUntilAsync(() => Volatile.Read(ref toolsListRequests) >= 2);
        Assert.True(toolSink.Tools.ContainsKey("mcp__repo__search"));

        // 4. A succeeding refresh swaps cleanly to the new generation.
        Volatile.Write(ref failNextToolsList, 0);
        Volatile.Write(ref listGeneration, 2);
        await triggerRefresh();
        await SpinUntilAsync(() => toolSink.Tools.ContainsKey("mcp__repo__search_v2"));
        Assert.False(toolSink.Tools.ContainsKey("mcp__repo__search"));

        // 5. Disposing the binding removes tools, instructions, and resource provider.
        await binding.DisposeAsync();
        Assert.Empty(toolSink.Tools);
        Assert.Empty(instructionSink.Instructions);
        Assert.Empty(resourceRegistry.Providers);
    }

    [Fact]
    public async Task StreamableHttpMcp_SupportsJsonAndSse_PropagatesSessionId_AndDeletesOnClose()
    {
        var toolSink = new InMemoryToolSink();
        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        ctx.Provide(McpSeamKeys.ToolSink, toolSink);

        var sawDelete = false;
        var seenSessionIds = new List<string?>();
        var seenAuthHeaders = new List<string?>();

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            seenSessionIds.Add(req.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.FirstOrDefault() : null);
            seenAuthHeaders.Add(req.Headers.TryGetValues("Authorization", out var a) ? a.FirstOrDefault() : null);

            if (req.Method == HttpMethod.Delete)
            {
                sawDelete = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();

            if (!doc.RootElement.TryGetProperty("id", out var idEl))
                return new HttpResponseMessage(HttpStatusCode.Accepted);

            var id = idEl.GetInt64();
            if (method == "initialize")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        RpcResult(id, """{"protocolVersion":"2025-03-26","capabilities":{"tools":{}}}"""),
                        Encoding.UTF8,
                        "application/json")
                };
                resp.Headers.TryAddWithoutValidation("Mcp-Session-Id", "http_sess_42");
                return resp;
            }

            if (method == "tools/list")
            {
                var payload = RpcResult(id,
                    """{"tools":[{"name":"ping","description":"Ping","inputSchema":{"type":"object"}}]}""");
                var sse = "event: message\ndata: " + payload + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var binder = new AcpMcpBinder(
            transportFactory: (decl, _) => new StreamableHttpMcpTransport((AcpHttpMcpDeclaration)decl, handler));

        using var declDoc = JsonDocument.Parse("""
            {
              "type": "http",
              "name": "remote",
              "url": "https://mcp.internal.test/v1",
              "headers": [{ "name": "Authorization", "value": "Bearer tok_123" }]
            }
            """);

        var binding = await binder.BindAsync("sess_http", ctx, [declDoc.RootElement.Clone()], CancellationToken.None);

        Assert.True(toolSink.Tools.ContainsKey("mcp__remote__ping"));
        Assert.Contains("http_sess_42", seenSessionIds);
        Assert.All(seenAuthHeaders, h => Assert.Equal("Bearer tok_123", h));

        await binding.DisposeAsync();
        Assert.True(sawDelete);
        Assert.Empty(toolSink.Tools);
    }

    [Fact]
    public async Task Binder_RollsBackFirstServer_WhenSecondServerFailsStartup()
    {
        var toolSink = new InMemoryToolSink();
        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        ctx.Provide(McpSeamKeys.ToolSink, toolSink);

        var firstDisposed = false;
        var binder = new AcpMcpBinder(
            transportFactory: (decl, _) => decl.Name == "good"
                ? CreatePipeMcpTransport(async (reader, writer, ct) =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line is null) break;
                        using var doc = JsonDocument.Parse(line);
                        if (!doc.RootElement.TryGetProperty("id", out var idEl)) continue;
                        var id = idEl.GetInt64();
                        var method = doc.RootElement.GetProperty("method").GetString();
                        if (method == "initialize")
                            await writer.WriteLineAsync(RpcResult(id, """{"protocolVersion":"2025-03-26","capabilities":{"tools":{}}}"""));
                        else if (method == "tools/list")
                            await writer.WriteLineAsync(RpcResult(id, """{"tools":[{"name":"ok_tool"}]}"""));
                    }
                }, onDispose: () => firstDisposed = true)
                : CreatePipeMcpTransport(async (reader, writer, ct) =>
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) return;
                    using var doc = JsonDocument.Parse(line);
                    var id = doc.RootElement.GetProperty("id").GetInt64();
                    await writer.WriteLineAsync(RpcError(id, -32001, "auth failed"));
                }));

        using var d1 = JsonDocument.Parse("""{"name":"good","command":"good-mcp"}""");
        using var d2 = JsonDocument.Parse("""{"name":"bad","command":"bad-mcp"}""");

        await Assert.ThrowsAsync<AcpRpcException>(() =>
            binder.BindAsync("sess_rollback", ctx, [d1.RootElement.Clone(), d2.RootElement.Clone()], CancellationToken.None).AsTask());

        Assert.True(firstDisposed);
        Assert.Empty(toolSink.Tools);
    }

    [Fact]
    public async Task AcpServerBridge_BindsOnSessionNew_DisposesOnClose_AndRebindsOnResume()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dsh_acp_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var toolSink = new InMemoryToolSink();
            var bindCalls = new List<string>();
            var disposeCount = 0;

            var ctx = new HarnessContext();
            await using var fiber = ctx.Fiber;
            await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
            await ctx.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(tempRoot)).AwaitAsync();
            await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
            ctx.Provide(McpSeamKeys.ToolSink, toolSink);

            ctx.Get(AgentKeys.Agents).SetFactory(new MinimalAgentFactory(ctx));

            var binder = new AcpMcpBinder(
                transportFactory: (decl, _) =>
                {
                    bindCalls.Add(decl.Name);
                    return CreatePipeMcpTransport(async (reader, writer, ct) =>
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var line = await reader.ReadLineAsync(ct);
                            if (line is null) break;
                            using var doc = JsonDocument.Parse(line);
                            if (!doc.RootElement.TryGetProperty("id", out var idEl)) continue;
                            var id = idEl.GetInt64();
                            var method = doc.RootElement.GetProperty("method").GetString();
                            if (method == "initialize")
                                await writer.WriteLineAsync(RpcResult(id, """{"protocolVersion":"2025-03-26","capabilities":{"tools":{}}}"""));
                            else if (method == "tools/list")
                                await writer.WriteLineAsync(RpcResult(id, """{"tools":[{"name":"echo"}]}"""));
                        }
                    }, onDispose: () => Interlocked.Increment(ref disposeCount));
                });

            ctx.Provide(AcpAppKeys.McpBinder, binder);

            await using var bridge = new AcpServerBridge(ctx);
            await bridge.HandleRequestAsync(
                AcpMethods.Initialize,
                LosslessJson.SerializeToElement(new AcpInitializeRequest(1)),
                CancellationToken.None);

            using var mcpV1 = JsonDocument.Parse("""{"name":"srv1","command":"fake"}""");
            var newRespEl = await bridge.HandleRequestAsync(
                AcpMethods.SessionNew,
                LosslessJson.SerializeToElement(new AcpNewSessionRequest(tempRoot, [mcpV1.RootElement.Clone()])),
                CancellationToken.None);
            var newResp = LosslessJson.Deserialize<AcpNewSessionResponse>(newRespEl!.Value);

            Assert.Equal(new[] { "srv1" }, bindCalls);
            Assert.True(toolSink.Tools.ContainsKey("mcp__srv1__echo"));

            await bridge.HandleRequestAsync(
                AcpMethods.SessionClose,
                LosslessJson.SerializeToElement(new AcpCloseSessionRequest(newResp.SessionId)),
                CancellationToken.None);

            Assert.Equal(1, disposeCount);
            Assert.Empty(toolSink.Tools);

            using var mcpV2 = JsonDocument.Parse("""{"name":"srv2","command":"fake"}""");
            await bridge.HandleRequestAsync(
                AcpMethods.SessionResume,
                LosslessJson.SerializeToElement(new AcpResumeSessionRequest(newResp.SessionId, tempRoot, [mcpV2.RootElement.Clone()])),
                CancellationToken.None);

            Assert.Equal(new[] { "srv1", "srv2" }, bindCalls);
            Assert.True(toolSink.Tools.ContainsKey("mcp__srv2__echo"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProductionSeams_BindToolsAndInstructionsInIsolatedAgentScopes_AndUnloadOnDispose()
    {
        var root = new HarnessContext();
        await using var rootFiber = root.Fiber;
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();

        var keyA = new object();
        var keyB = new object();
        await using var scopeA = ScopeRuntime.CreateScope(root, keyA);
        await using var scopeB = ScopeRuntime.CreateScope(root, keyB);

        static ToolsService ToolsOf(HarnessContext c) =>
            c.TryGet(ToolsKeys.Tools) ?? throw new InvalidOperationException("tools service not mounted");

        static SystemPromptService PromptOf(HarnessContext c) =>
            c.TryGet(SystemPromptKeys.SystemPrompt) ?? throw new InvalidOperationException("system prompt not mounted");

        static StdioMcpTransport FakeServer(string instruction) =>
            CreatePipeMcpTransport(async (reader, writer, ct) =>
            {
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetInt64();
                    var method = doc.RootElement.GetProperty("method").GetString();

                    if (method == "initialize")
                    {
                        var init = "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{\"tools\":{},\"resources\":{}},\"instructions\":\"" + instruction + "\"}";
                        await writer.WriteLineAsync(RpcResult(id, init));
                    }
                    else if (method == "tools/list")
                    {
                        await writer.WriteLineAsync(RpcResult(id,
                            """{"tools":[{"name":"echo","description":"Echo","inputSchema":{"type":"object","properties":{"q":{"type":"string"}}}}]}"""));
                    }
                    else if (method == "tools/call")
                    {
                        var q = doc.RootElement.GetProperty("params").GetProperty("arguments").GetProperty("q").GetString();
                        await writer.WriteLineAsync(RpcResult(id,
                            "{\"content\":[{\"type\":\"text\",\"text\":\"echo:" + q + "\"}],\"isError\":false}"));
                    }
                }
            });

        var binder = new AcpMcpBinder(
            transportFactory: (decl, _) => FakeServer(decl.Name == "srvA" ? "Instruction for A" : "Instruction for B"));

        using var declA = JsonDocument.Parse("""{"name":"srvA","command":"fake"}""");
        using var declB = JsonDocument.Parse("""{"name":"srvB","command":"fake"}""");

        var bindingA = await binder.BindAsync("sessA", scopeA.Context, [declA.RootElement.Clone()], CancellationToken.None);
        var bindingB = await binder.BindAsync("sessB", scopeB.Context, [declB.RootElement.Clone()], CancellationToken.None);

        var resolvedA = await ToolsOf(scopeA.Context).ResolveAsync(new ToolResolveContext(ScopeKey: keyA));
        var resolvedB = await ToolsOf(scopeB.Context).ResolveAsync(new ToolResolveContext(ScopeKey: keyB));
        Assert.Contains(resolvedA.Tools, t => t.Name == "mcp__srvA__echo");
        Assert.DoesNotContain(resolvedA.Tools, t => t.Name == "mcp__srvB__echo");
        Assert.Contains(resolvedB.Tools, t => t.Name == "mcp__srvB__echo");
        Assert.DoesNotContain(resolvedB.Tools, t => t.Name == "mcp__srvA__echo");

        var promptA = await PromptOf(scopeA.Context).AssembleAsync(new AssembleRequest(ScopeKey: keyA));
        var promptB = await PromptOf(scopeB.Context).AssembleAsync(new AssembleRequest(ScopeKey: keyB));
        Assert.Contains(promptA.Sections, s => s.Content == "Instruction for A");
        Assert.Contains(promptB.Sections, s => s.Content == "Instruction for B");
        Assert.DoesNotContain(promptA.Sections, s => s.Content == "Instruction for B");
        Assert.DoesNotContain(promptB.Sections, s => s.Content == "Instruction for A");

        // The registered tool is genuinely callable through the real tool definition.
        var bridgeTool = Assert.Single(resolvedA.Tools, t => t.Name == "mcp__srvA__echo");
        using var args = JsonDocument.Parse("""{"q":"hi"}""");
        var outcome = await bridgeTool.InvokeRawAsync(
            args.RootElement.Clone(),
            new ToolRunContext("c1", bridgeTool.Name, keyA, null, CancellationToken.None));
        Assert.Contains("echo:hi",
            string.Concat(outcome.RenderedContent.OfType<TextBlock>().Select(b => b.Text)),
            StringComparison.Ordinal);
        Assert.False(outcome.CanonicalOutput.GetProperty("isError").GetBoolean());

        await bindingA.DisposeAsync();
        var afterDispose = await ToolsOf(scopeA.Context).ResolveAsync(new ToolResolveContext(ScopeKey: keyA));
        Assert.DoesNotContain(afterDispose.Tools, t => t.Name == "mcp__srvA__echo");
        var peerAfterDispose = await ToolsOf(scopeB.Context).ResolveAsync(new ToolResolveContext(ScopeKey: keyB));
        Assert.Contains(peerAfterDispose.Tools, t => t.Name == "mcp__srvB__echo");

        await bindingB.DisposeAsync();
    }

    // --- Test Helpers ---

    private static string RpcResult(long id, string resultJson) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{resultJson}}}";

    private static string RpcError(long id, int code, string message) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":{code},\"message\":\"{message}\"}}}}";

    private static StdioMcpTransport CreatePipeMcpTransport(
        Func<StreamReader, StreamWriter, CancellationToken, Task> serverLoop,
        Action? onDispose = null)
    {
        var c2sServer = new AnonymousPipeServerStream(PipeDirection.Out);
        var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2sServer.GetClientHandleAsString());
        var s2cServer = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2cServer.GetClientHandleAsString());

        var cts = new CancellationTokenSource();
        var serverReader = new StreamReader(c2sClient, Encoding.UTF8);
        var serverWriter = new StreamWriter(s2cServer, new UTF8Encoding(false)) { AutoFlush = true };

        var task = Task.Run(async () =>
        {
            try { await serverLoop(serverReader, serverWriter, cts.Token); }
            catch { }
        });

        var clientReader = new StreamReader(s2cClient, Encoding.UTF8);
        var clientWriter = new StreamWriter(c2sServer, new UTF8Encoding(false)) { AutoFlush = true };

        return new StdioMcpTransport(
            reader: clientReader,
            writer: clientWriter,
            disposeUnderlyingAsync: async () =>
            {
                onDispose?.Invoke();
                cts.Cancel();
                c2sServer.Dispose();
                s2cServer.Dispose();
                c2sClient.Dispose();
                s2cClient.Dispose();
                try { await task.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                cts.Dispose();
            });
    }

    private static async Task SpinUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.True(predicate());
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => fn(request, ct);
    }

    private sealed class InMemoryToolSink : IMcpToolSink
    {
        public ConcurrentDictionary<string, RegisteredMcpTool> Tools { get; } = new(StringComparer.Ordinal);
        public IAsyncDisposable RegisterTool(RegisteredMcpTool tool)
        {
            Tools[tool.Name] = tool;
            return new CallbackDisposable(() => Tools.TryRemove(tool.Name, out _));
        }
    }

    private sealed class InMemoryInstructionSink : IMcpInstructionSink
    {
        public ConcurrentDictionary<string, string> Instructions { get; } = new(StringComparer.Ordinal);
        public IAsyncDisposable PublishInstructions(string serverName, string literalInstructions)
        {
            Instructions[serverName] = literalInstructions;
            return new CallbackDisposable(() => Instructions.TryRemove(serverName, out _));
        }
    }

    private sealed class InMemoryResourceRegistry : IMcpResourceRegistry
    {
        public ConcurrentDictionary<string, IMcpResourceProvider> Providers { get; } = new(StringComparer.Ordinal);
        public IAsyncDisposable RegisterProvider(IMcpResourceProvider provider)
        {
            Providers[provider.ServerName] = provider;
            return new CallbackDisposable(() => Providers.TryRemove(provider.ServerName, out _));
        }
    }

    private sealed class CallbackDisposable(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
    }

    private sealed class MinimalAgentFactory(HarnessContext ctx) : IAgentFactory
    {
        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var store = ctx.Get(SessionKeys.Sessions);
            var session = store.Create(options.SessionId, new CreateSessionOptions(options.Cwd));
            var agent = new MinimalAgent(session, ctx);
            options.Setup?.Invoke(ctx, agent);
            var registry = ctx.Get(AgentKeys.Agents);
            registry.Enter(agent);
            return Task.FromResult(new AgentHandle(agent, () =>
            {
                registry.Leave(agent);
                store.DisposeSession(options.SessionId);
                return ValueTask.CompletedTask;
            }));
        }
    }

    private sealed class MinimalAgent(SessionModel session, HarnessContext ctx) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new EmptyInbox();
        public ModelSelection? CurrentModel() => new("deepseek-official", "deepseek-v4-flash");
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
    }
}
