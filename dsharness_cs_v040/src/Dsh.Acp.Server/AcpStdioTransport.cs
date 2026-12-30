using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Dsh.Core.Session;

namespace Dsh.Acp.Server;

/// <summary>
/// Bidirectional NDJSON stdio transport. Owns stdout for JSON-RPC frames only and fires
/// <c>onEof</c> when stdin closes so the launcher can drain cleanly.
/// </summary>
public sealed class AcpStdioTransport : IAsyncDisposable
{
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly Func<string, JsonElement?, CancellationToken, Task<JsonElement?>> _onRequest;
    private readonly Action<string, JsonElement?> _onNotification;
    private readonly Func<ValueTask>? _onEof;

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pendingOutbound = new();
    private readonly ConcurrentDictionary<Task, byte> _inFlightHandlers = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private Task? _readLoopTask;
    private long _nextId;
    private int _started;
    private int _disposed;

    public AcpStdioTransport(
        TextReader reader,
        TextWriter writer,
        Func<string, JsonElement?, CancellationToken, Task<JsonElement?>> onRequest,
        Action<string, JsonElement?> onNotification,
        Func<ValueTask>? onEof = null)
    {
        _reader = reader;
        _writer = writer;
        _onRequest = onRequest;
        _onNotification = onNotification;
        _onEof = onEof;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOutbound[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pendingOutbound.TryRemove(id, out var pending)) pending.TrySetCanceled(ct);
        });

        try
        {
            var req = new AcpJsonRpcRequest("2.0", id, method, LosslessJson.SerializeToElement(parameters));
            await WriteLineAsync(Frame(req), ct).ConfigureAwait(false);
            var raw = await tcs.Task.ConfigureAwait(false);
            if (raw is null) throw new AcpRpcException(-32603, $"ACP client returned null result for '{method}'.");
            return LosslessJson.Deserialize<TResult>(raw.Value);
        }
        finally
        {
            _pendingOutbound.TryRemove(id, out _);
        }
    }

    public ValueTask NotifyAsync<TParams>(string method, TParams parameters, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return ValueTask.CompletedTask;
        var note = new AcpJsonRpcNotification("2.0", method, LosslessJson.SerializeToElement(parameters));
        return WriteLineAsync(Frame(note), ct);
    }

    private static string Frame<T>(T value) =>
        Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value));

    private async ValueTask WriteLineAsync(string line, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var sawEof = false;
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_disposeCts.Token).ConfigureAwait(false);
                if (line is null) { sawEof = true; break; }
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                DispatchFrame(trimmed);
            }
        }
        catch (OperationCanceledException) { }
        catch { sawEof = true; }
        finally
        {
            FailAllOutbound(new IOException("ACP stdio transport closed."));
            if (sawEof && _onEof is not null && Volatile.Read(ref _disposed) == 0)
            {
                try { await _onEof().ConfigureAwait(false); } catch { }
            }
        }
    }

    private void DispatchFrame(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch { return; } // Ignore malformed stdin lines without crashing the peer.

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
            var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;

            if (hasMethod && !hasId)
            {
                JsonElement? p = root.TryGetProperty("params", out var pr) ? pr.Clone() : null;
                try { _onNotification(methodProp.GetString()!, p); } catch { }
                return;
            }

            if (hasMethod && hasId)
            {
                var idClone = idProp.Clone();
                var method = methodProp.GetString()!;
                JsonElement? p = root.TryGetProperty("params", out var pr) ? pr.Clone() : null;
                var task = HandleInboundRequestAsync(idClone, method, p);
                _inFlightHandlers[task] = 0;
                _ = task.ContinueWith(t => _inFlightHandlers.TryRemove(t, out _), TaskScheduler.Default);
                return;
            }

            if (hasId && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var replyId))
            {
                if (!_pendingOutbound.TryRemove(replyId, out var tcs)) return;
                if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    var code = errProp.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32000;
                    var msg = errProp.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()! : "ACP client error";
                    tcs.TrySetException(new AcpRpcException(code, msg));
                    return;
                }

                JsonElement? res = root.TryGetProperty("result", out var rp) ? rp.Clone() : null;
                tcs.TrySetResult(res);
            }
        }
    }

    private async Task HandleInboundRequestAsync(JsonElement id, string method, JsonElement? parameters)
    {
        AcpJsonRpcResponse response;
        try
        {
            var result = await _onRequest(method, parameters, _disposeCts.Token).ConfigureAwait(false);
            response = new AcpJsonRpcResponse("2.0", id, Result: result);
        }
        catch (AcpRpcException ex)
        {
            response = new AcpJsonRpcResponse("2.0", id, Error: new AcpJsonRpcError(ex.Code, ex.Message));
        }
        catch (OperationCanceledException)
        {
            response = new AcpJsonRpcResponse("2.0", id, Error: new AcpJsonRpcError(-32800, "Request cancelled."));
        }
        catch (Exception ex)
        {
            response = new AcpJsonRpcResponse("2.0", id, Error: new AcpJsonRpcError(-32603, ex.Message));
        }

        try { await WriteLineAsync(Frame(response), CancellationToken.None).ConfigureAwait(false); }
        catch { }
    }

    private void FailAllOutbound(Exception ex)
    {
        foreach (var (id, _) in _pendingOutbound)
        {
            if (_pendingOutbound.TryRemove(id, out var tcs)) tcs.TrySetException(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        FailAllOutbound(new OperationCanceledException("ACP transport disposed."));

        var pending = _inFlightHandlers.Keys.ToArray();
        if (pending.Length > 0)
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        if (_readLoopTask is not null)
            try { await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }

        _writeGate.Dispose();
        _disposeCts.Dispose();
    }
}
