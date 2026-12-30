using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core.Session;
using Dsh.Sdk.Protocol;
using Xunit;

namespace Dsh.Milestone4.Tests;

public sealed class ProtocolTransportTests
{
    private static (JsonRpcLineTransport Client, JsonRpcLineTransport Server, Pipe ClientToServer, Pipe ServerToClient) CreateDuplexPair()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var client = new JsonRpcLineTransport(s2c.Reader, c2s.Writer);
        var server = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);
        return (client, server, c2s, s2c);
    }

    private static async Task<string?> ReadLineFromPipeAsync(PipeReader reader, CancellationToken ct)
    {
        while (true)
        {
            var result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;
            var pos = buffer.PositionOf((byte)'\n');
            if (pos is not null)
            {
                var line = Encoding.UTF8.GetString(buffer.Slice(0, pos.Value).ToArray()).TrimEnd('\r');
                reader.AdvanceTo(buffer.GetPosition(1, pos.Value));
                return line;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
                return null;
        }
    }

    [Fact]
    public async Task RequestResponse_AndErrorMapping_OverDuplexPipes_SupportsStringAndNumericIds()
    {
        var (client, server, _, _) = CreateDuplexPair();
        try
        {
            server.OnRequest((method, parameters, _) =>
            {
                if (method == SdkMethods.Initialize)
                {
                    var p = LosslessJson.Deserialize<InitializeParams>(parameters!.Value);
                    return Task.FromResult<object?>(new InitializeResult(new ServerInfo(
                        SdkProtocolConstants.ServerName,
                        $"{SdkProtocolConstants.ServerVersion}:{p.Model}")));
                }

                if (method == "test/fail")
                {
                    var data = LosslessJson.SerializeToElement(new JsonObject { ["detail"] = "bad input" });
                    throw new JsonRpcResponseError(-32001, "Custom RPC failure", data);
                }

                throw new JsonRpcResponseError(-32601, $"Method not found: {method}");
            });

            client.Start();
            server.Start();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var initJson = await client.RequestAsync(
                SdkMethods.Initialize,
                new InitializeParams("/tmp/work", "deepseek", "deepseek-chat"),
                cts.Token);

            Assert.NotNull(initJson);
            var initResult = LosslessJson.Deserialize<InitializeResult>(initJson.Value);
            Assert.Equal(SdkProtocolConstants.ServerName, initResult.ServerInfo.Name);
            Assert.Equal("0.0.1:deepseek-chat", initResult.ServerInfo.Version);

            var rpcEx = await Assert.ThrowsAsync<JsonRpcResponseError>(() =>
                client.RequestAsync("test/fail", EmptyJsonObject.Instance, cts.Token));
            Assert.Equal(-32001, rpcEx.Code);
            Assert.Equal("Custom RPC failure", rpcEx.RpcMessage);
            Assert.NotNull(rpcEx.ErrorData);
            Assert.Equal("bad input", rpcEx.ErrorData.Value.GetProperty("detail").GetString());
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }

        // Now verify raw numeric and string IDs directly against a standalone server transport
        var rawIn = new Pipe();
        var rawOut = new Pipe();
        var rawServer = new JsonRpcLineTransport(rawIn.Reader, rawOut.Writer);
        rawServer.OnRequest((method, parameters, _) =>
            Task.FromResult<object?>(new JsonObject { ["echoed"] = method, ["n"] = parameters?.GetProperty("n").GetInt32() }));
        rawServer.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var payload = Encoding.UTF8.GetBytes(
                "{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"echo/num\",\"params\":{\"n\":7}}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":\"str-9\",\"method\":\"echo/str\",\"params\":{\"n\":8}}\n");
            await rawIn.Writer.WriteAsync(payload, cts.Token);
            await rawIn.Writer.FlushAsync(cts.Token);

            var line1 = await ReadLineFromPipeAsync(rawOut.Reader, cts.Token);
            var line2 = await ReadLineFromPipeAsync(rawOut.Reader, cts.Token);
            Assert.NotNull(line1);
            Assert.NotNull(line2);

            var docs = new[] { JsonDocument.Parse(line1!), JsonDocument.Parse(line2!) };
            try
            {
                var ids = docs.Select(d => d.RootElement.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);
                Assert.Contains("42", ids);
                Assert.Contains("str-9", ids);
            }
            finally
            {
                foreach (var d in docs) d.Dispose();
            }
        }
        finally
        {
            await rawServer.CloseAsync();
        }
    }

    [Fact]
    public async Task IncomingRequests_DispatchConcurrently_SlowHandlerDoesNotBlockFastPing()
    {
        var (client, server, _, _) = CreateDuplexPair();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        server.OnRequest(async (method, _, ct) =>
        {
            if (method == "slow/op")
            {
                slowStarted.TrySetResult();
                await releaseSlow.Task.WaitAsync(ct);
                return new JsonObject { ["done"] = "slow" };
            }

            if (method == "fast/ping")
            {
                return new JsonObject { ["done"] = "fast" };
            }

            throw new JsonRpcResponseError(-32601, "Unknown");
        });

        client.Start();
        server.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var slowTask = client.RequestAsync("slow/op", null, cts.Token);
            await slowStarted.Task.WaitAsync(cts.Token);

            var fastResult = await client.RequestAsync("fast/ping", null, cts.Token);
            Assert.Equal("fast", fastResult!.Value.GetProperty("done").GetString());

            releaseSlow.TrySetResult();
            var slowResult = await slowTask;
            Assert.Equal("slow", slowResult!.Value.GetProperty("done").GetString());
        }
        finally
        {
            releaseSlow.TrySetResult();
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task RequestAsync_WhenCancelled_RemovesPendingImmediatelyAndIgnoresLateResponse()
    {
        var (client, server, _, _) = CreateDuplexPair();
        var serverReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        server.OnRequest(async (method, _, _) =>
        {
            if (method == "delayed")
            {
                serverReceived.TrySetResult();
                await allowReply.Task;
                return new JsonObject { ["late"] = true };
            }
            return new JsonObject { ["ok"] = true };
        });

        client.Start();
        server.Start();

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var reqCts = new CancellationTokenSource();

            var delayedTask = client.RequestAsync("delayed", null, reqCts.Token);
            await serverReceived.Task.WaitAsync(timeoutCts.Token);

            reqCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delayedTask);

            // Allow the server to send the late response with the same ID.
            allowReply.TrySetResult();

            // Verify transport remains healthy and subsequent RPC works cleanly.
            var ping = await client.RequestAsync("ping", null, timeoutCts.Token);
            Assert.True(ping!.Value.GetProperty("ok").GetBoolean());
        }
        finally
        {
            allowReply.TrySetResult();
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task IncomingLines_BlankAndMalformedJson_AreIgnoredWithoutTerminatingTransport()
    {
        var input = new Pipe();
        var output = new Pipe();
        var server = new JsonRpcLineTransport(input.Reader, output.Writer);
        server.OnRequest((method, _, _) => Task.FromResult<object?>(new JsonObject { ["method"] = method }));
        server.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var wire = Encoding.UTF8.GetBytes(
                "\n" +
                "   \t\r\n" +
                "{this is not valid json}\n" +
                "[1, 2, 3]\n" +
                "42\n" +
                " \t {\"jsonrpc\":\"2.0\",\"id\":\"ok-1\",\"method\":\"health\"}\t \r\n" +
                "{\"truncated\":\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":\"ok-2\",\"method\":\"health2\"}\n");
            await input.Writer.WriteAsync(wire, cts.Token);
            await input.Writer.FlushAsync(cts.Token);

            var r1 = await ReadLineFromPipeAsync(output.Reader, cts.Token);
            var r2 = await ReadLineFromPipeAsync(output.Reader, cts.Token);
            Assert.NotNull(r1);
            Assert.NotNull(r2);

            using var d1 = JsonDocument.Parse(r1!);
            using var d2 = JsonDocument.Parse(r2!);
            var byId = new[] { d1.RootElement, d2.RootElement }
                .ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("result").GetProperty("method").GetString()!);
            Assert.Equal("health", byId["ok-1"]);
            Assert.Equal("health2", byId["ok-2"]);
        }
        finally
        {
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task OnResponseSent_FiresStrictlyAfterResponseLineIsReadableOnPeer()
    {
        var inPipe = new Pipe();
        var outPipe = new Pipe();
        var server = new JsonRpcLineTransport(inPipe.Reader, outPipe.Writer);

        var responseSentObserved = new TaskCompletionSource<(string Method, bool LineAlreadyReadable)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        server.OnRequest((method, _, _) =>
        {
            if (method == SdkMethods.Shutdown)
                return Task.FromResult<object?>(new JsonObject { ["ok"] = true });
            throw new JsonRpcResponseError(-32601, "Unknown");
        });

        server.OnResponseSent(method =>
        {
            var readable = outPipe.Reader.TryRead(out var readResult);
            var hasNewline = readable && readResult.Buffer.PositionOf((byte)'\n') is not null;
            if (readable)
                outPipe.Reader.AdvanceTo(readResult.Buffer.Start, readResult.Buffer.Start);

            responseSentObserved.TrySetResult((method, hasNewline));
        });

        server.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reqBytes = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":\"s1\",\"method\":\"shutdown\"}\n");
            await inPipe.Writer.WriteAsync(reqBytes, cts.Token);
            await inPipe.Writer.FlushAsync(cts.Token);

            var (method, lineReadable) = await responseSentObserved.Task.WaitAsync(cts.Token);
            Assert.Equal(SdkMethods.Shutdown, method);
            Assert.True(lineReadable, "Response line must already be flushed to peer PipeReader before OnResponseSent fires.");

            var line = await ReadLineFromPipeAsync(outPipe.Reader, cts.Token);
            Assert.NotNull(line);
            using var doc = JsonDocument.Parse(line!);
            Assert.Equal("s1", doc.RootElement.GetProperty("id").GetString());
        }
        finally
        {
            await server.CloseAsync();
        }
    }

    [Fact]
    public async Task FlushAsync_And_ConcurrentIdempotentCloseAsync_FailPendingWithoutObjectDisposedException()
    {
        var (client, server, _, serverToClient) = CreateDuplexPair();
        var notifReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnNotification((method, parameters) =>
        {
            if (method == SdkMethods.SessionStatus)
                notifReceived.TrySetResult(parameters!.Value.GetProperty("status").GetString()!);
        });

        var pendingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequest(async (method, _, ct) =>
        {
            if (method == "hang")
            {
                pendingEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return null;
        });

        client.Start();
        server.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        server.Notify(SdkMethods.SessionStatus, new SessionStatusNotification("sess-1", "running"));
        await server.FlushAsync(cts.Token);
        Assert.Equal("running", await notifReceived.Task.WaitAsync(cts.Token));

        var pendingRequest = client.RequestAsync("hang", null, cts.Token);
        await pendingEntered.Task.WaitAsync(cts.Token);

        var customReason = new IOException("Intentional transport shutdown");
        var closeTasks = Enumerable.Range(0, 8)
            .Select(_ => client.CloseAsync(customReason).AsTask())
            .ToArray();

        await Task.WhenAll(closeTasks);

        var ex = await Assert.ThrowsAsync<IOException>(() => pendingRequest);
        Assert.Same(customReason, ex);
        Assert.IsNotType<ObjectDisposedException>(ex);

        // Post-close calls must reject cleanly without ObjectDisposedException.
        var postCloseEx = await Assert.ThrowsAsync<IOException>(() => client.RequestAsync("after", null, cts.Token));
        Assert.Same(customReason, postCloseEx);
        client.Notify("after.notify", EmptyJsonObject.Instance);
        await Assert.ThrowsAsync<IOException>(() => client.FlushAsync(cts.Token));

        await server.CloseAsync();
        _ = serverToClient;
    }

    [Fact]
    public async Task OnResponseSent_FiresAfterErrorResponse_And_CompletedWriterMapsToIOException()
    {
        var inPipe = new Pipe();
        var outPipe = new Pipe();
        var server = new JsonRpcLineTransport(inPipe.Reader, outPipe.Writer);

        var errorSentObserved = new TaskCompletionSource<(string Method, bool LineReadable)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        server.OnResponseSent(method =>
        {
            var readable = outPipe.Reader.TryRead(out var readResult);
            var hasNewline = readable && readResult.Buffer.PositionOf((byte)'\n') is not null;
            if (readable)
                outPipe.Reader.AdvanceTo(readResult.Buffer.Start, readResult.Buffer.Start);
            errorSentObserved.TrySetResult((method, hasNewline));
        });

        server.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reqBytes = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":\"err-1\",\"method\":\"missing/method\"}\n");
            await inPipe.Writer.WriteAsync(reqBytes, cts.Token);
            await inPipe.Writer.FlushAsync(cts.Token);

            var (method, lineReadable) = await errorSentObserved.Task.WaitAsync(cts.Token);
            Assert.Equal("missing/method", method);
            Assert.True(lineReadable);

            var line = await ReadLineFromPipeAsync(outPipe.Reader, cts.Token);
            Assert.NotNull(line);
            using var doc = JsonDocument.Parse(line!);
            Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        finally
        {
            await server.CloseAsync();
        }

        // Completed PipeWriter must map InvalidOperationException cleanly to IOException and latch failure.
        var closedIn = new Pipe();
        var closedOut = new Pipe();
        await closedOut.Writer.CompleteAsync();
        var brokenTransport = new JsonRpcLineTransport(closedIn.Reader, closedOut.Writer);
        brokenTransport.Start();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<IOException>(() => brokenTransport.RequestAsync("ping", null, cts.Token));
            await Assert.ThrowsAsync<IOException>(() => brokenTransport.FlushAsync(cts.Token));
        }
        finally
        {
            await brokenTransport.CloseAsync();
        }
    }

    [Fact]
    public async Task StreamConstructor_RoundTripsRequestsAndFlushesUnderlyingOutput()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();

        await using var clientStreamIn = s2c.Reader.AsStream();
        await using var clientStreamOut = c2s.Writer.AsStream();
        await using var serverStreamIn = c2s.Reader.AsStream();
        await using var serverStreamOut = s2c.Writer.AsStream();

        var client = new JsonRpcLineTransport(clientStreamIn, clientStreamOut);
        var server = new JsonRpcLineTransport(serverStreamIn, serverStreamOut);
        server.OnRequest((method, _, _) => Task.FromResult<object?>(new JsonObject { ["method"] = method, ["ok"] = true }));

        client.Start();
        server.Start();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var res = await client.RequestAsync("stream/ping", EmptyJsonObject.Instance, cts.Token);
            Assert.NotNull(res);
            Assert.True(res.Value.GetProperty("ok").GetBoolean());
            await client.FlushAsync(cts.Token);
        }
        finally
        {
            await client.CloseAsync();
            await server.CloseAsync();
        }
    }
}
