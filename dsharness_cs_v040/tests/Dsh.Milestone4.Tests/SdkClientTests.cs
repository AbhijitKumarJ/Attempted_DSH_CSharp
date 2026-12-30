using System.ComponentModel;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.Milestone4.Tests;

public sealed class SdkClientTests
{
    private static (Pipe ClientToServer, Pipe ServerToClient, HarnessClient Client, JsonRpcLineTransport Server) CreatePipeHarness(
        Func<HarnessClientOptions, HarnessClientOptions>? configure = null)
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var baseOpts = new HarnessClientOptions(
            CustomPipeReader: s2c.Reader,
            CustomPipeWriter: c2s.Writer,
            InitializeTimeoutMs: 5_000,
            RequestTimeoutMs: 5_000,
            ShutdownTimeoutMs: 500);
        var opts = configure is null ? baseOpts : configure(baseOpts);
        var client = new HarnessClient(opts);
        var server = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);
        return (c2s, s2c, client, server);
    }

    private sealed class SingleTurnAdapter(string responseText) : ILlmAdapter
    {
        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new BlockStartChunk(0, "text");
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new TextDeltaChunk(0, responseText);
            yield return new BlockEndChunk(0, new TextBlock(responseText));
            yield return new UsageChunk(new TokenUsage(8, 4));
            yield return new FinishChunk(new StopFinish());
        }
    }

    [Fact]
    public async Task ProcessTeardownLadder_Stage1_CooperativeStdinEof_ExitsCleanly()
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/cat",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        Assert.False(proc.HasExited);

        await ProcessTeardownLadder.DisposeProcessAsync(proc, eofGraceMs: 2_000, graceMs: 1_000);

        Assert.True(proc.HasExited);
        Assert.Equal(0, proc.ExitCode);
    }

    [Fact]
    public async Task ProcessTeardownLadder_Stage3_EscalatesAndReapsUncooperativeChild()
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/sh",
            Arguments = "-c \"trap '' TERM; sleep 30\"",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        // Allow /bin/sh brief time to install SIGTERM trap before escalating.
        await Task.Delay(50);
        Assert.False(proc.HasExited);

        await ProcessTeardownLadder.DisposeProcessAsync(proc, eofGraceMs: 80, graceMs: 120);

        Assert.True(proc.HasExited);
    }

    [Fact]
    public async Task HarnessClient_InitializeAsync_ValidatesServerInfo_AndSetsUserQuestionsCapability()
    {
        InitializeParams? capturedInit = null;
        var (_, _, client, server) = CreatePipeHarness(o => o with
        {
            OnUserQuestion = (_, _) => Task.FromResult(new SdkUserQuestionResult(Cancelled: true))
        });

        try
        {
            server.OnRequest((method, parameters, _) =>
            {
                if (method == SdkMethods.Initialize)
                {
                    capturedInit = LosslessJson.Deserialize<InitializeParams>(parameters!.Value);
                    return Task.FromResult<object?>(new InitializeResult(new ServerInfo("", "1.0.0")));
                }

                return Task.FromResult<object?>(EmptyJsonObject.Instance);
            });
            server.Start();

            await Assert.ThrowsAsync<SdkProtocolError>(() =>
                client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash")));

            Assert.NotNull(capturedInit);
            Assert.True(capturedInit!.Capabilities?.UserQuestions);
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task HarnessClient_RequestAsync_DistinguishesTimeoutFromCallerCancellation()
    {
        var (_, _, client, server) = CreatePipeHarness(o => o with { RequestTimeoutMs = 80 });

        try
        {
            server.OnRequest(async (method, _, ct) =>
            {
                if (method == SdkMethods.Initialize)
                    return new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion));

                if (method == SdkMethods.SessionWait)
                {
                    await Task.Delay(5_000, ct);
                    return EmptyJsonObject.Instance;
                }

                return EmptyJsonObject.Instance;
            });
            server.Start();

            await client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash"));

            var timeoutEx = await Assert.ThrowsAsync<RequestTimeoutError>(() => client.WaitAsync("sess-1"));
            Assert.Equal(SdkMethods.SessionWait, timeoutEx.Method);
            Assert.Equal(80, timeoutEx.TimeoutMs);

            using var callerCts = new CancellationTokenSource(40);
            var cancelEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.RequestAsync(SdkMethods.SessionWait, new SessionWaitParams("sess-1"), timeoutMs: 5_000, ct: callerCts.Token));
            Assert.IsNotType<RequestTimeoutError>(cancelEx);
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task HarnessClient_RequestAsync_ThrowsTransportClosedOnPipeDrop_AndObjectDisposedAfterClientClose()
    {
        var (c2s, s2c, client, server) = CreatePipeHarness();

        try
        {
            var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.OnRequest(async (method, _, _) =>
            {
                if (method == SdkMethods.Initialize)
                    return new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion));

                if (method == SdkMethods.SessionWait)
                {
                    requestArrived.TrySetResult();
                    await Task.Delay(5_000);
                }

                return EmptyJsonObject.Instance;
            });
            server.Start();

            await client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash"));

            var pendingWait = client.WaitAsync("sess-drop");
            await requestArrived.Task;

            // Drop peer pipe abruptly.
            await s2c.Writer.CompleteAsync();
            await c2s.Reader.CompleteAsync();

            await Assert.ThrowsAsync<TransportClosedError>(() => pendingWait);
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }

        // Calling RequestAsync on an explicitly closed HarnessClient throws ObjectDisposedException.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.WaitAsync("sess-after-close"));
    }

    [Fact]
    public async Task HarnessClient_ServerToClientRequests_HandleApprovalAndCancelUserQuestion()
    {
        var questionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var questionCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeQuestionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeQuestionCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (_, _, client, server) = CreatePipeHarness(o => o with
        {
            OnApprovalRequest = (req, _) => Task.FromResult(req.ToolName == "bash" ? "allowed-once" : "rejected"),
            OnUserQuestion = async (req, ct) =>
            {
                if (req.RequestId == "q-cancel-notify")
                {
                    questionStarted.TrySetResult();
                    using var _ = ct.Register(() => questionCancelled.TrySetResult());
                    await Task.Delay(Timeout.Infinite, ct);
                }
                else if (req.RequestId == "q-cancel-close")
                {
                    closeQuestionStarted.TrySetResult();
                    using var _ = ct.Register(() => closeQuestionCancelled.TrySetResult());
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return new SdkUserQuestionResult(Cancelled: true);
            }
        });

        try
        {
            server.OnRequest((method, _, _) =>
            {
                if (method == SdkMethods.Initialize)
                    return Task.FromResult<object?>(new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion)));
                return Task.FromResult<object?>(EmptyJsonObject.Instance);
            });
            server.Start();

            await client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash"));

            var approvalRaw = await server.RequestAsync(
                SdkMethods.ApprovalRequest,
                new ApprovalRequestParams("s1", "bash", "call_1", "shell command"));
            var approval = LosslessJson.Deserialize<ApprovalRequestResult>(approvalRaw!.Value);
            Assert.Equal("allowed-once", approval.Outcome);

            // Send user-question/ask and then cancel it via user-question.cancelled notification.
            var askTask1 = server.RequestAsync(
                SdkMethods.UserQuestionAsk,
                new SdkUserQuestionRequest("q-cancel-notify", "s1", [new SdkUserQuestionItem("i1", "Continue?")]));

            await questionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            server.Notify(SdkMethods.UserQuestionCancelled, new SdkUserQuestionCancelled("q-cancel-notify", "s1"));
            await server.FlushAsync();

            await questionCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAsync<JsonRpcResponseError>(() => askTask1);

            // Second question cancelled by HarnessClient.CloseAsync (verifies clean qCts cancellation without dispose race).
            var askTask2 = server.RequestAsync(
                SdkMethods.UserQuestionAsk,
                new SdkUserQuestionRequest("q-cancel-close", "s1", [new SdkUserQuestionItem("i2", "Close?")]));

            await closeQuestionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await client.CloseAsync();
            await closeQuestionCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<Exception>(() => askTask2);
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task HarnessClient_EarlyUserQuestionCancelledAndClose_CancelCallbackTokenWithoutHanging()
    {
        var earlyCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeQuestionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeQuestionCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (_, _, client, server) = CreatePipeHarness(o => o with
        {
            ShutdownTimeoutMs = 5_000,
            OnUserQuestion = async (req, ct) =>
            {
                if (req.RequestId == "q-early-notify")
                {
                    earlyCancelled.TrySetResult(ct.IsCancellationRequested);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                else if (req.RequestId == "q-during-close")
                {
                    closeQuestionStarted.TrySetResult();
                    using var _ = ct.Register(() => closeQuestionCancelled.TrySetResult(true));
                    if (ct.IsCancellationRequested)
                        closeQuestionCancelled.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }

                return new SdkUserQuestionResult(Cancelled: true);
            }
        });

        try
        {
            Task<JsonElement?>? duringCloseAskTask = null;
            server.OnRequest(async (method, _, _) =>
            {
                if (method == SdkMethods.Initialize)
                    return new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion));

                if (method == SdkMethods.Shutdown)
                {
                    duringCloseAskTask = server.RequestAsync(
                        SdkMethods.UserQuestionAsk,
                        new SdkUserQuestionRequest("q-during-close", "s1", [new SdkUserQuestionItem("i2", "Close?")]));

                    await closeQuestionStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
                    await closeQuestionCancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
                    return EmptyJsonObject.Instance;
                }

                return EmptyJsonObject.Instance;
            });
            server.Start();

            await client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash"));

            // 1. Pre-registration user-question.cancelled notification arrives before user-question/ask.
            await using var sub = client.Subscribe(n => n.Method == SdkMethods.UserQuestionCancelled);
            server.Notify(SdkMethods.UserQuestionCancelled, new SdkUserQuestionCancelled("q-early-notify", "s1"));
            await server.FlushAsync();
            await sub.NextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            var earlyAskTask = server.RequestAsync(
                SdkMethods.UserQuestionAsk,
                new SdkUserQuestionRequest("q-early-notify", "s1", [new SdkUserQuestionItem("i1", "Wait?")]));

            Assert.True(await earlyCancelled.Task.WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<JsonRpcResponseError>(() => earlyAskTask).WaitAsync(TimeSpan.FromSeconds(1));

            // 2. user-question/ask arriving after CloseAsync enters PerformCloseAsync cancels immediately via IsClosed.
            await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(duringCloseAskTask);
            await Assert.ThrowsAnyAsync<Exception>(() => duringCloseAskTask!).WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task HarnessClient_RepeatedStartAfterSpawnFailure_StillThrowsRealSpawnException()
    {
        var missingExe = Path.Combine(Path.GetTempPath(), $"missing-dsh-{Guid.NewGuid():N}");
        await using var client = new HarnessClient(new HarnessClientOptions(ExecutablePath: missingExe));

        Assert.Throws<Win32Exception>(() => client.Start());
        Assert.Throws<Win32Exception>(() => client.Start());
        await Assert.ThrowsAsync<Win32Exception>(() =>
            client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash")));
    }

    [Fact]
    public async Task HarnessClient_SubscribeSessionTree_IncludesRootAndGrandchild_ExcludesUnrelatedSibling()
    {
        var (_, _, client, server) = CreatePipeHarness();

        try
        {
            server.OnRequest((method, _, _) =>
            {
                if (method == SdkMethods.Initialize)
                    return Task.FromResult<object?>(new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion)));
                return Task.FromResult<object?>(EmptyJsonObject.Instance);
            });
            server.Start();

            await client.InitializeAsync(new InitializeParams("/tmp", "deepseek-official", "deepseek-v4-flash"));

            await using var sub = client.SubscribeSessionTree("root");

            // Lineage: root -> child -> grandchild; unrelated: other -> sibling
            server.Notify(SdkMethods.SubagentStarted, new SubagentStartedNotification("child", "root", "worker-1"));
            server.Notify(SdkMethods.SubagentStarted, new SubagentStartedNotification("grandchild", "child", "worker-2"));
            server.Notify(SdkMethods.SubagentStarted, new SubagentStartedNotification("sibling", "other", "unrelated"));

            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("root", "running"));
            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("sibling", "running"));
            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("child", "running"));
            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("grandchild", "running"));
            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("other", "idle"));
            server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("root", "idle"));
            await server.FlushAsync();

            var received = new List<(string Method, string SessionId)>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (received.Count < 6)
            {
                var n = await sub.NextAsync(cts.Token);
                var sid = n.Params!.Value.GetProperty("sessionId").GetString()!;
                received.Add((n.Method, sid));
            }

            Assert.DoesNotContain(received, r => r.SessionId == "sibling" || r.SessionId == "other");
            Assert.Contains(received, r => r == (SdkMethods.SubagentStarted, "child"));
            Assert.Contains(received, r => r == (SdkMethods.SubagentStarted, "grandchild"));
            Assert.Contains(received, r => r == (SdkMethods.SessionStatus, "root"));
            Assert.Contains(received, r => r == (SdkMethods.SessionStatus, "child"));
            Assert.Contains(received, r => r == (SdkMethods.SessionStatus, "grandchild"));
            Assert.False(sub.TryNext(out _));
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task DeepSeekHarness_StartAsync_CleansUpFailedHandshake_AndRecoversWithConcurrentCallers()
    {
        var createdClients = 0;
        var initRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var servers = new List<JsonRpcLineTransport>();

        HarnessClient BuildClient()
        {
            var attempt = Interlocked.Increment(ref createdClients);
            var c2s = new Pipe();
            var s2c = new Pipe();

            var server = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);
            servers.Add(server);

            if (attempt == 1)
            {
                server.OnRequest(async (method, _, _) =>
                {
                    if (method == SdkMethods.Initialize)
                    {
                        await initRelease.Task;
                        throw new JsonRpcResponseError(-32000, "boot failed");
                    }

                    if (method == SdkMethods.Shutdown)
                    {
                        closeEntered.TrySetResult();
                        await closeRelease.Task;
                        return EmptyJsonObject.Instance;
                    }

                    return EmptyJsonObject.Instance;
                });
            }
            else
            {
                server.OnRequest((method, _, _) =>
                {
                    if (method == SdkMethods.Initialize)
                        return Task.FromResult<object?>(new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion)));
                    return Task.FromResult<object?>(EmptyJsonObject.Instance);
                });
            }

            server.Start();
            return new HarnessClient(new HarnessClientOptions(
                CustomPipeReader: s2c.Reader,
                CustomPipeWriter: c2s.Writer,
                InitializeTimeoutMs: 5_000,
                ShutdownTimeoutMs: 2_000));
        }

        var harness = new DeepSeekHarness(
            new DeepSeekHarnessOptions(Cwd: "/tmp", Provider: "deepseek-official", Model: "deepseek-v4-flash"),
            BuildClient);

        try
        {
            // Two concurrent callers enter StartAsync while attempt 1 is initializing.
            var start1 = harness.StartAsync();
            var start2 = harness.StartAsync();

            Assert.Equal(1, Volatile.Read(ref createdClients));
            initRelease.SetResult();

            // Wait until attempt 1 has failed and entered CloseAsync teardown.
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Third concurrent caller during mid-close MUST await the in-flight failed task, not touch dying client or create client #2 yet.
            var start3 = harness.StartAsync();
            Assert.Equal(1, Volatile.Read(ref createdClients));

            closeRelease.SetResult();

            await Assert.ThrowsAsync<JsonRpcResponseError>(() => start1);
            await Assert.ThrowsAsync<JsonRpcResponseError>(() => start2);
            await Assert.ThrowsAsync<JsonRpcResponseError>(() => start3);

            // Replacement client was created atomically when cleanup completed.
            Assert.Equal(2, Volatile.Read(ref createdClients));

            // Subsequent StartAsync succeeds cleanly on the fresh client.
            await harness.StartAsync();
            Assert.Equal(2, Volatile.Read(ref createdClients));
        }
        finally
        {
            await harness.DisposeAsync();
            foreach (var s in servers)
                await s.CloseAsync();
        }
    }

    [Fact]
    public async Task DeepSeekHarness_CloseAsync_DuringFailedHandshakeCleanup_PreventsRetryAndOrphanClient()
    {
        var createdClients = 0;
        var initRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var servers = new List<JsonRpcLineTransport>();

        HarnessClient BuildClient()
        {
            Interlocked.Increment(ref createdClients);
            var c2s = new Pipe();
            var s2c = new Pipe();
            var server = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);
            servers.Add(server);

            server.OnRequest(async (method, _, _) =>
            {
                if (method == SdkMethods.Initialize)
                {
                    await initRelease.Task;
                    throw new JsonRpcResponseError(-32000, "boot failed");
                }

                if (method == SdkMethods.Shutdown)
                {
                    closeEntered.TrySetResult();
                    await closeRelease.Task;
                    return EmptyJsonObject.Instance;
                }

                return EmptyJsonObject.Instance;
            });

            server.Start();
            return new HarnessClient(new HarnessClientOptions(
                CustomPipeReader: s2c.Reader,
                CustomPipeWriter: c2s.Writer,
                InitializeTimeoutMs: 5_000,
                ShutdownTimeoutMs: 2_000));
        }

        var harness = new DeepSeekHarness(
            new DeepSeekHarnessOptions(Cwd: "/tmp", Provider: "deepseek-official", Model: "deepseek-v4-flash"),
            BuildClient);

        try
        {
            var startTask = harness.StartAsync();
            initRelease.SetResult();
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Close the harness while failed-handshake cleanup is still in flight.
            var harnessCloseTask = harness.CloseAsync();
            closeRelease.SetResult();

            await Assert.ThrowsAsync<JsonRpcResponseError>(() => startTask);
            await harnessCloseTask;

            // No orphan replacement client should have been created after CloseAsync.
            Assert.Equal(1, Volatile.Read(ref createdClients));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => harness.StartAsync());
        }
        finally
        {
            await harness.DisposeAsync();
            foreach (var s in servers)
                await s.CloseAsync();
        }
    }

    [Fact]
    public async Task HarnessSession_RunAsync_CollectsEventsAndFinalTextUntilIdle()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var serverTransport = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);

        var ctx = new HarnessContext();
        await ctx.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(PersonaPrefix: "You are concise.")).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentLoopPlugin()).AwaitAsync();
        ctx.Get(LlmKeys.Llm).RegisterAdapter(["mock"], new SingleTurnAdapter("Hello from DeepSeek!"));

        var rpcServer = new HarnessSdkJsonRpcServer(ctx, serverTransport);
        serverTransport.OnRequest(rpcServer.HandleRequestAsync);
        serverTransport.Start();

        var harness = new DeepSeekHarness(new DeepSeekHarnessOptions(
            Cwd: Directory.GetCurrentDirectory(),
            Provider: "mock",
            Model: "deepseek-v4-flash",
            ClientOptions: new HarnessClientOptions(
                CustomPipeReader: s2c.Reader,
                CustomPipeWriter: c2s.Writer,
                InitializeTimeoutMs: 5_000,
                RequestTimeoutMs: 5_000,
                ShutdownTimeoutMs: 500)));

        try
        {
            var session = harness.Session("sdk-run-1");
            var result = await session.RunAsync("Say hello");

            Assert.Equal("sdk-run-1", result.SessionId);
            Assert.False(string.IsNullOrEmpty(result.MessageId));
            Assert.Equal("Hello from DeepSeek!", result.FinalText);
            Assert.NotNull(result.TurnEndReason);
            Assert.Contains(result.Events, e => e.Type == SessionEventTypes.AssistantMessage);
            Assert.Contains(result.Events, e => e.Type == SessionEventTypes.TurnEnd);
        }
        finally
        {
            await harness.DisposeAsync();
            await rpcServer.ShutdownAsync();
            await serverTransport.CloseAsync();
            await ctx.Fiber.DisposeAsync();
        }
    }
}
