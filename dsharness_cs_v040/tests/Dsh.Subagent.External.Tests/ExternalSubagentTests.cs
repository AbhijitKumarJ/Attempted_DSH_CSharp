using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Subagent.Core;
using Dsh.Subagent.External;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Subagent.External.Tests;

public sealed class ExternalSubagentTests
{
    [Fact]
    public async Task AcpProvider_StreamsChunks_HandlesPermission_AndSettlesAsExternal()
    {
        var seenPermissions = new List<string>();
        var provider = CreateInMemoryAcpProvider(
            policy: AcpPermissionPolicy.DenyAll,
            serverBehavior: async (reader, writer, ct) =>
            {
                var initReq = await ReadRpcAsync(reader, ct);
                Assert.Equal("initialize", initReq.GetProperty("method").GetString());
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + initReq.GetProperty("id").GetInt64() + ",\"result\":{\"protocolVersion\":1}}", ct);

                var newReq = await ReadRpcAsync(reader, ct);
                Assert.Equal("session/new", newReq.GetProperty("method").GetString());
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + newReq.GetProperty("id").GetInt64() + ",\"result\":{\"sessionId\":\"acp_sess_1\"}}", ct);

                var promptReq = await ReadRpcAsync(reader, ct);
                Assert.Equal("session/prompt", promptReq.GetProperty("method").GetString());
                var promptId = promptReq.GetProperty("id").GetInt64();

                await WriteLineAsync(writer, """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"acp_sess_1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello "}}}}""", ct);
                await WriteLineAsync(writer, """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"acp_sess_1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"from ACP!"}}}}""", ct);
                await WriteLineAsync(writer, """{"jsonrpc":"2.0","id":99,"method":"session/request_permission","params":{"sessionId":"acp_sess_1","options":[{"optionId":"opt_allow","name":"Allow","kind":"allow_once"},{"optionId":"opt_deny","name":"Deny","kind":"reject_once"}]}}""", ct);
                var permReply = await ReadRpcAsync(reader, ct);
                seenPermissions.Add(permReply.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()!);
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + promptId + ",\"result\":{\"stopReason\":\"end_turn\"}}", ct);
            });

        var (root, runtime, rootAgent, endEvents) = await BootRuntimeAsync(provider);
        await using var fiber = root.Fiber;

        var activation = await runtime.StartActivationAsync(new SubagentStartRequest(
            rootAgent, "acp", "summarize", Name: "worker", Delivery: SubagentDeliveryMode.Caller));
        var result = await activation.Result;

        Assert.True(result.StopReason == SubagentStopReasons.Completed, result.Diagnostic);
        Assert.Equal("Hello from ACP!", Assert.IsType<TextBlock>(Assert.Single(result.Output)).Text);
        Assert.Equal("opt_deny", Assert.Single(seenPermissions));

        var endInfo = Assert.Single(endEvents);
        Assert.False(endInfo.Local);

        var ex = await Assert.ThrowsAsync<SubagentException>(() =>
            runtime.SendMessageAsync(rootAgent, activation.ChildId, [new TextBlock("follow up")]).AsTask());
        Assert.True(ex.Code is SubagentErrorCodes.NotResumable or SubagentErrorCodes.Unauthorized);
    }

    [Fact]
    public async Task AcpProvider_PrePublicationFailure_CleansUpTransportBeforeRejecting()
    {
        var disposed = false;
        var provider = CreateInMemoryAcpProvider(
            policy: AcpPermissionPolicy.DenyAll,
            serverBehavior: async (reader, writer, ct) =>
            {
                var initReq = await ReadRpcAsync(reader, ct);
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + initReq.GetProperty("id").GetInt64() + ",\"error\":{\"code\":-32001,\"message\":\"handshake rejected\"}}", ct);
            },
            onDispose: () => disposed = true);

        var (root, runtime, rootAgent, _) = await BootRuntimeAsync(provider);
        await using var fiber = root.Fiber;

        var ex = await Assert.ThrowsAsync<AcpProtocolException>(() =>
            runtime.StartActivationAsync(new SubagentStartRequest(
                rootAgent, "acp", "fail init", Delivery: SubagentDeliveryMode.Caller)).AsTask());
        Assert.Equal(-32001, ex.RpcCode);
        Assert.True(disposed);
    }

    [Fact]
    public async Task AcpProvider_Interrupt_SendsSessionCancel_AndSettlesAborted()
    {
        var sawCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = CreateInMemoryAcpProvider(
            policy: AcpPermissionPolicy.DenyAll,
            serverBehavior: async (reader, writer, ct) =>
            {
                var initReq = await ReadRpcAsync(reader, ct);
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + initReq.GetProperty("id").GetInt64() + ",\"result\":{\"protocolVersion\":1}}", ct);
                var newReq = await ReadRpcAsync(reader, ct);
                await WriteLineAsync(writer, "{\"jsonrpc\":\"2.0\",\"id\":" + newReq.GetProperty("id").GetInt64() + ",\"result\":{\"sessionId\":\"acp_sess_cancel\"}}", ct);
                _ = await ReadRpcAsync(reader, ct); // session/prompt held open.
                var cancelMsg = await ReadRpcAsync(reader, ct);
                if (cancelMsg.GetProperty("method").GetString() == "session/cancel")
                    sawCancel.TrySetResult(true);
            });

        var (root, runtime, rootAgent, _) = await BootRuntimeAsync(provider);
        await using var fiber = root.Fiber;

        var activation = await runtime.StartActivationAsync(new SubagentStartRequest(
            rootAgent, "acp", "long work", Delivery: SubagentDeliveryMode.Caller));
        runtime.Interrupt(activation.ChildId, rootAgent);

        var result = await activation.Result;
        Assert.Equal(SubagentStopReasons.Aborted, result.StopReason);
        Assert.True(await sawCancel.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task SubprocessProvider_OneShotCli_ReturnsStructuredJson()
    {
        if (OperatingSystem.IsWindows()) return;

        var provider = new SubprocessSubagentProvider(new SubprocessSubagentConfig(
            ProviderName: "cli",
            Command: "/bin/sh",
            Args: ["-c", "printf '{\"status\":\"ok\"}\\n'"],
            PromptMode: SubprocessPromptMode.Stdin,
            SupportsStructuredOutput: true));

        var (root, runtime, rootAgent, _) = await BootRuntimeAsync(provider);
        await using var fiber = root.Fiber;

        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"status":{"type":"string"}}}""");
        var activation = await runtime.StartActivationAsync(new SubagentStartRequest(
            rootAgent, "cli", "run check", Delivery: SubagentDeliveryMode.Caller,
            OutputSchema: schemaDoc.RootElement.Clone()));
        var result = await activation.Result;

        Assert.True(result.StopReason == SubagentStopReasons.Completed, result.Diagnostic);
        Assert.NotNull(result.Structured);
        Assert.Equal("ok", result.Structured!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public void DiagnosticSanitizer_RedactsSecretsAndCapsTo4096Bytes()
    {
        var raw = "Error with DEEPSEEK_API_KEY=sk-secretvalue123456 " + new string('x', 6000);
        var sanitized = DiagnosticSanitizer.Sanitize(raw)!;

        Assert.DoesNotContain("sk-secretvalue123456", sanitized, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", sanitized);
        Assert.True(Encoding.UTF8.GetByteCount(sanitized) <= SubagentConstants.MaxDiagnosticBytes);
    }

    private static AcpSubagentProvider CreateInMemoryAcpProvider(
        AcpPermissionPolicy policy,
        Func<StreamReader, StreamWriter, CancellationToken, Task> serverBehavior,
        Action? onDispose = null)
    {
        var config = new AcpSubagentConfig("acp", "fake-acp", PermissionPolicy: policy);
        return new AcpSubagentProvider(config, _ =>
        {
            var clientToServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var serverSideIn = new AnonymousPipeClientStream(PipeDirection.In, clientToServer.GetClientHandleAsString());
            var serverToClient = new AnonymousPipeServerStream(PipeDirection.Out);
            var clientSideIn = new AnonymousPipeClientStream(PipeDirection.In, serverToClient.GetClientHandleAsString());

            var cts = new CancellationTokenSource();
            var serverReader = new StreamReader(serverSideIn, Encoding.UTF8);
            var serverWriter = new StreamWriter(serverToClient, new UTF8Encoding(false)) { AutoFlush = true };
            var serverTask = Task.Run(async () =>
            {
                try { await serverBehavior(serverReader, serverWriter, cts.Token).ConfigureAwait(false); }
                catch { }
            });

            var clientReader = new StreamReader(clientSideIn, Encoding.UTF8);
            var clientWriter = new StreamWriter(clientToServer, new UTF8Encoding(false)) { AutoFlush = true };

            return ValueTask.FromResult(new AcpSubagentProvider.TransportSession(
                clientReader,
                clientWriter,
                () => null,
                async () =>
                {
                    onDispose?.Invoke();
                    cts.Cancel();
                    clientToServer.Dispose();
                    serverToClient.Dispose();
                    serverSideIn.Dispose();
                    clientSideIn.Dispose();
                    try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
                    cts.Dispose();
                }));
        });
    }

    private static async Task<JsonElement> ReadRpcAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
            ?? throw new EndOfStreamException("Peer closed pipe.");
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }

    private static Task WriteLineAsync(StreamWriter writer, string json, CancellationToken ct) =>
        writer.WriteLineAsync(json.AsMemory(), ct);

    private static async Task<(HarnessContext Ctx, SubagentRuntime Runtime, IAgent Root, List<SubagentRunEndInfo> EndEvents)>
        BootRuntimeAsync(ISubagentProvider provider)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new SubagentPlugin()).AwaitAsync();

        var runtime = ctx.Get(SubagentKeys.Subagents);
        runtime.RegisterProvider(provider);

        var endEvents = new List<SubagentRunEndInfo>();
        ctx.On<SubagentRunEndInfo>(SubagentKeys.End, info => endEvents.Add(info), new EventOptions(Global: true));

        var session = ctx.Get(SessionKeys.Sessions).Create("root_session", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        var root = new StubRootAgent(session, ctx);
        return (ctx, runtime, root, endEvents);
    }

    private sealed class StubRootAgent(SessionModel session, HarnessContext ctx) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public string Id => session.Id;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox { get; } = new EmptyInbox();
        public ModelSelection? CurrentModel() => null;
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
