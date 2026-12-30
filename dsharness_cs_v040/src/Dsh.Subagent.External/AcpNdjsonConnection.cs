using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Dsh.Core.Session;

namespace Dsh.Subagent.External;

public sealed class AcpProtocolException(string message, int? rpcCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? RpcCode { get; } = rpcCode;
}

/// <summary>Bidirectional NDJSON JSON-RPC 2.0 transport over arbitrary reader/writer pairs.</summary>
public sealed class AcpNdjsonConnection : IAsyncDisposable
{
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly Action<string, JsonElement?> _onNotification;
    private readonly Func<string, JsonElement?, CancellationToken, ValueTask<JsonElement?>> _onRequest;

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _readLoopTask;

    private long _nextId;
    private volatile bool _disposed;

    public AcpNdjsonConnection(
        TextReader reader,
        TextWriter writer,
        Action<string, JsonElement?> onNotification,
        Func<string, JsonElement?, CancellationToken, ValueTask<JsonElement?>> onRequest)
    {
        _reader = reader;
        _writer = writer;
        _onNotification = onNotification;
        _onRequest = onRequest;
        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
                pending.TrySetCanceled(cancellationToken);
        });

        try
        {
            var envelope = new AcpRpcRequestEnvelope(
                "2.0", id, method, LosslessJson.SerializeToElement(parameters));
            await WriteFrameAsync(Frame(envelope), cancellationToken).ConfigureAwait(false);
            var rawResult = await tcs.Task.ConfigureAwait(false);

            if (rawResult is null)
                throw new AcpProtocolException($"ACP method '{method}' returned an empty result.");

            return LosslessJson.Deserialize<TResult>(rawResult.Value);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async ValueTask NotifyAsync<TParams>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        var envelope = new AcpRpcNotificationEnvelope(
            "2.0", method, LosslessJson.SerializeToElement(parameters));
        await WriteFrameAsync(Frame(envelope), cancellationToken).ConfigureAwait(false);
    }

    private static string Frame<T>(T value) =>
        Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value));

    private async Task WriteFrameAsync(string jsonLine, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_disposeCts.Token).ConfigureAwait(false);
                if (line is null) break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                HandleIncomingLine(trimmed);
            }
            FailAllPending(new AcpProtocolException("ACP peer closed stdout before completing pending request."));
        }
        catch (OperationCanceledException)
        {
            FailAllPending(new OperationCanceledException("ACP connection disposed."));
        }
        catch (Exception ex)
        {
            FailAllPending(new AcpProtocolException($"ACP transport read failed: {ex.Message}", inner: ex));
        }
    }

    private void HandleIncomingLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
        var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;

        if (hasMethod && !hasId)
        {
            JsonElement? p = root.TryGetProperty("params", out var np) ? np.Clone() : null;
            _onNotification(methodProp.GetString()!, p);
            return;
        }

        if (hasMethod && hasId)
        {
            var idClone = idProp.Clone();
            var method = methodProp.GetString()!;
            JsonElement? p = root.TryGetProperty("params", out var rp) ? rp.Clone() : null;
            _ = HandleInboundRequestAsync(idClone, method, p);
            return;
        }

        if (hasId && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var responseId))
        {
            if (!_pending.TryRemove(responseId, out var tcs)) return;

            if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
            {
                var code = errProp.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32000;
                var msg = errProp.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()!
                    : "Unknown ACP error";
                tcs.TrySetException(new AcpProtocolException($"ACP error ({code}): {msg}", code));
                return;
            }

            JsonElement? result = root.TryGetProperty("result", out var resProp) ? resProp.Clone() : null;
            tcs.TrySetResult(result);
        }
    }

    private async Task HandleInboundRequestAsync(JsonElement id, string method, JsonElement? parameters)
    {
        AcpRpcResponseEnvelope response;
        try
        {
            var result = await _onRequest(method, parameters, _disposeCts.Token).ConfigureAwait(false);
            response = new AcpRpcResponseEnvelope("2.0", id, Result: result);
        }
        catch (Exception ex)
        {
            response = new AcpRpcResponseEnvelope("2.0", id, Error: new AcpRpcError(-32603, ex.Message));
        }

        try
        {
            await WriteFrameAsync(Frame(response), _disposeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Peer already closed while responding; ignore.
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var (id, _) in _pending)
        {
            if (_pending.TryRemove(id, out var tcs))
                tcs.TrySetException(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        FailAllPending(new OperationCanceledException("ACP connection disposed."));
        try { await _readLoopTask.ConfigureAwait(false); } catch { }

        _writeGate.Dispose();
        _disposeCts.Dispose();
    }
}
