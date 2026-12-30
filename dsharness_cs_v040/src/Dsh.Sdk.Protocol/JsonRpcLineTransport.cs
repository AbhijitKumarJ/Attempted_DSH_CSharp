using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dsh.Core.Session;

namespace Dsh.Sdk.Protocol;

public delegate Task<object?> JsonRpcRequestHandler(string method, JsonElement? parameters, CancellationToken ct);
public delegate void JsonRpcNotificationHandler(string method, JsonElement? parameters);

public interface IJsonRpcTransportPeer
{
    Task<JsonElement?> RequestAsync(string method, object? parameters = null, CancellationToken ct = default);
    void Notify(string method, object? parameters = null);
    Task FlushAsync(CancellationToken ct = default);
}

public sealed class JsonRpcLineTransport : IJsonRpcTransportPeer, IAsyncDisposable
{
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    private readonly Stream? _underlyingOutput;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement?>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _stateLock = new();

    private JsonRpcRequestHandler? _requestHandler;
    private JsonRpcNotificationHandler? _notificationHandler;
    private Action<Exception?>? _closedHandler;
    private Action<string>? _responseSentHandler;
    private Task? _readLoopTask;
    private Task? _closeTask;
    private Exception? _failure;
    private bool _started;

    public JsonRpcLineTransport(Stream input, Stream output)
        : this(
            PipeReader.Create(input, new StreamPipeReaderOptions(leaveOpen: true)),
            PipeWriter.Create(output, new StreamPipeWriterOptions(leaveOpen: true)),
            output)
    {
    }

    public JsonRpcLineTransport(PipeReader reader, PipeWriter writer, Stream? underlyingOutput = null)
    {
        _reader = reader;
        _writer = writer;
        _underlyingOutput = underlyingOutput;
        _lifetimeToken = _lifetimeCts.Token;
    }

    public void OnRequest(JsonRpcRequestHandler handler) => _requestHandler = handler;
    public void OnNotification(JsonRpcNotificationHandler handler) => _notificationHandler = handler;
    public void OnClosed(Action<Exception?> handler) => _closedHandler = handler;
    public void OnResponseSent(Action<string> handler) => _responseSentHandler = handler;

    public void Start()
    {
        lock (_stateLock)
        {
            // Never reset a permanently failed or closing transport.
            if (_started || _failure is not null || _closeTask is not null)
                return;

            _started = true;
            _readLoopTask = Task.Run(ReadLoopAsync);
        }
    }

    public async Task<JsonElement?> RequestAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (GetLatchedFailure() is { } latched)
            throw latched;

        var id = $"req_{Guid.NewGuid():N}";
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        // If CloseAsync latched failure concurrently with adding to _pending, fail immediately.
        if (GetLatchedFailure() is { } latchedAfterAdd && _pending.TryRemove(id, out _))
        {
            tcs.TrySetException(latchedAfterAdd);
            return await tcs.Task.ConfigureAwait(false);
        }

        using var reg = ct.Register(() =>
        {
            // Remove immediately so any late wire response is silently dropped.
            if (_pending.TryRemove(id, out var pending))
                pending.TrySetCanceled(ct);
        });

        try
        {
            var paramsElement = LosslessJson.Snapshot(parameters ?? EmptyJsonObject.Instance, $"rpc:request:{method}");
            var frame = new JsonRpcRequestFrame("2.0", id, method, paramsElement);
            await WriteFrameAsync(frame, SdkProtocolJsonContext.Default.JsonRpcRequestFrame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetException(ex);
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    public void Notify(string method, object? parameters = null)
    {
        if (GetLatchedFailure() is not null) return;
        var paramsElement = LosslessJson.Snapshot(parameters ?? EmptyJsonObject.Instance, $"rpc:notify:{method}");
        var frame = new JsonRpcNotificationFrame("2.0", method, paramsElement);
        _ = WriteFrameFireAndForgetAsync(frame, SdkProtocolJsonContext.Default.JsonRpcNotificationFrame);
    }

    /// <summary>
    /// Flush barrier guaranteeing all previously queued outbound frames have reached the OS pipe.
    /// </summary>
    public Task FlushAsync(CancellationToken ct = default) =>
        ExecuteWithWriteGateAsync(ct, FlushWriterCoreAsync);

    public ValueTask CloseAsync(Exception? reason = null)
    {
        Task? readLoopTask;
        TaskCompletionSource closeTcs;

        lock (_stateLock)
        {
            if (_closeTask is not null)
                return new ValueTask(_closeTask);

            _failure ??= reason ?? new IOException("JSON-RPC transport closed.");
            readLoopTask = _readLoopTask;
            closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = closeTcs.Task;
        }

        return new ValueTask(ExecuteCloseAsync(readLoopTask, closeTcs));
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private async Task ExecuteCloseAsync(Task? readLoopTask, TaskCompletionSource closeTcs)
    {
        try
        {
            FailPending(_failure!);
            try { await _lifetimeCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }

            try { await _reader.CompleteAsync().ConfigureAwait(false); } catch { }

            var gateAcquired = false;
            try
            {
                gateAcquired = await _writeGate.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch { }

            try
            {
                try { await _writer.CompleteAsync().ConfigureAwait(false); } catch { }
            }
            finally
            {
                if (gateAcquired)
                    _writeGate.Release();
            }

            if (readLoopTask is not null)
            {
                try { await readLoopTask.ConfigureAwait(false); } catch { }
            }

            _lifetimeCts.Dispose();
        }
        finally
        {
            closeTcs.TrySetResult();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? readError = null;
        try
        {
            while (!_lifetimeToken.IsCancellationRequested)
            {
                var result = await _reader.ReadAsync(_lifetimeToken).ConfigureAwait(false);
                var buffer = result.Buffer;

                while (TryReadLine(ref buffer, out var line))
                    ProcessLine(line);

                if (result.IsCompleted)
                {
                    if (!buffer.IsEmpty)
                    {
                        ProcessLine(buffer);
                        buffer = buffer.Slice(buffer.End);
                    }

                    _reader.AdvanceTo(buffer.Start, buffer.End);
                    break;
                }

                _reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close.
        }
        catch (Exception ex)
        {
            readError = ex;
        }
        finally
        {
            FailPending(readError ?? new EndOfStreamException("JSON-RPC input stream closed."));
            try { _closedHandler?.Invoke(readError); } catch { }
        }
    }

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var position = buffer.PositionOf((byte)'\n');
        if (position is null)
        {
            line = default;
            return false;
        }

        line = buffer.Slice(0, position.Value);
        buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
        return true;
    }

    private void ProcessLine(ReadOnlySequence<byte> line)
    {
        if (line.IsEmpty) return;

        var bytes = line.ToArray();
        var trimEnd = bytes.AsSpan().TrimEnd(" \t\r"u8);
        var span = trimEnd.TrimStart(" \t\r"u8);
        if (span.IsEmpty) return;

        var start = trimEnd.Length - span.Length;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes.AsMemory(start, span.Length));
        }
        catch (JsonException)
        {
            // Spec: malformed lines are ignored without terminating the transport.
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind is JsonValueKind.String or JsonValueKind.Number;
            var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;

            if (hasId && hasMethod)
            {
                // Incoming request: dispatch concurrently so long prompts never block concurrent RPCs or shutdown.
                var id = idProp.ValueKind == JsonValueKind.String ? idProp.GetString()! : idProp.GetRawText();
                var method = methodProp.GetString()!;
                JsonElement? paramClone = root.TryGetProperty("params", out var p) ? p.Clone() : null;
                _ = Task.Run(() => DispatchIncomingRequestAsync(id, method, paramClone));
            }
            else if (hasId)
            {
                // Incoming response
                var id = idProp.ValueKind == JsonValueKind.String ? idProp.GetString()! : idProp.GetRawText();
                if (!_pending.TryRemove(id, out var tcs)) return;

                if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                {
                    var code = errEl.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32603;
                    var msg = errEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()!
                        : "JSON-RPC error";
                    JsonElement? data = errEl.TryGetProperty("data", out var d) ? d.Clone() : null;
                    tcs.TrySetException(new JsonRpcResponseError(code, msg, data));
                }
                else
                {
                    JsonElement? res = root.TryGetProperty("result", out var r) ? r.Clone() : null;
                    tcs.TrySetResult(res);
                }
            }
            else if (hasMethod)
            {
                // Incoming notification
                var method = methodProp.GetString()!;
                JsonElement? paramClone = root.TryGetProperty("params", out var p) ? p.Clone() : null;
                try { _notificationHandler?.Invoke(method, paramClone); } catch { }
            }
        }
    }

    private async Task DispatchIncomingRequestAsync(string id, string method, JsonElement? paramClone)
    {
        JsonRpcResponseFrame responseFrame;
        var handler = _requestHandler;
        if (handler is null)
        {
            responseFrame = new JsonRpcResponseFrame("2.0", id, Error: new JsonRpcErrorObject(-32601, $"Method not found: {method}"));
        }
        else
        {
            try
            {
                var result = await handler(method, paramClone, _lifetimeToken).ConfigureAwait(false);
                var resultElement = LosslessJson.Snapshot(result ?? EmptyJsonObject.Instance, $"rpc:response:{method}");
                responseFrame = new JsonRpcResponseFrame("2.0", id, Result: resultElement);
            }
            catch (JsonRpcResponseError rpcErr)
            {
                responseFrame = new JsonRpcResponseFrame(
                    "2.0", id, Error: new JsonRpcErrorObject(rpcErr.Code, rpcErr.RpcMessage, rpcErr.ErrorData));
            }
            catch (Exception ex)
            {
                responseFrame = new JsonRpcResponseFrame(
                    "2.0", id, Error: new JsonRpcErrorObject(-32603, ex.Message));
            }
        }

        await WriteFrameSafeAsync(responseFrame, SdkProtocolJsonContext.Default.JsonRpcResponseFrame).ConfigureAwait(false);
        try { _responseSentHandler?.Invoke(method); } catch { }
    }

    private async Task WriteFrameFireAndForgetAsync<T>(T frame, JsonTypeInfo<T> typeInfo)
    {
        try { await WriteFrameAsync(frame, typeInfo, CancellationToken.None).ConfigureAwait(false); }
        catch { /* failure latched on next request/flush */ }
    }

    private async Task WriteFrameSafeAsync<T>(T frame, JsonTypeInfo<T> typeInfo)
    {
        try { await WriteFrameAsync(frame, typeInfo, CancellationToken.None).ConfigureAwait(false); }
        catch { /* peer closed before response could be written */ }
    }

    private Task WriteFrameAsync<T>(T frame, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(frame, typeInfo);
        return ExecuteWithWriteGateAsync(ct, async token =>
        {
            var mem = _writer.GetMemory(jsonBytes.Length + 1);
            jsonBytes.CopyTo(mem.Span);
            mem.Span[jsonBytes.Length] = (byte)'\n';
            _writer.Advance(jsonBytes.Length + 1);

            await FlushWriterCoreAsync(token).ConfigureAwait(false);
        });
    }

    private async Task FlushWriterCoreAsync(CancellationToken token)
    {
        var flushResult = await _writer.FlushAsync(token).ConfigureAwait(false);
        if (flushResult.IsCompleted)
        {
            var closedEx = new IOException("JSON-RPC output pipe completed.");
            FailPending(closedEx);
            throw GetLatchedFailure() ?? closedEx;
        }

        if (_underlyingOutput is not null)
            await _underlyingOutput.FlushAsync(token).ConfigureAwait(false);
    }

    private async Task ExecuteWithWriteGateAsync(CancellationToken ct, Func<CancellationToken, Task> action)
    {
        ct.ThrowIfCancellationRequested();

        if (GetLatchedFailure() is { } latchedBefore)
            throw latchedBefore;

        using var linkedCts = CreateLinkedLifetimeCts(ct);
        try
        {
            await _writeGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw GetLatchedFailure() ?? new IOException("JSON-RPC transport closed.");
        }

        try
        {
            if (GetLatchedFailure() is { } latched)
                throw latched;

            try
            {
                await action(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw GetLatchedFailure() ?? new IOException("JSON-RPC transport closed.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                var ioEx = new IOException("JSON-RPC output stream is closed.", ex);
                FailPending(ioEx);
                throw GetLatchedFailure() ?? ioEx;
            }
            catch (IOException ex)
            {
                FailPending(ex);
                throw GetLatchedFailure() ?? ex;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private CancellationTokenSource CreateLinkedLifetimeCts(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_failure is { } latched)
                throw latched;
            if (_closeTask is not null)
                throw new IOException("JSON-RPC transport is closing.");

            return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        }
    }

    private Exception? GetLatchedFailure()
    {
        lock (_stateLock)
        {
            return _failure;
        }
    }

    private void FailPending(Exception failure)
    {
        Exception effectiveFailure;
        lock (_stateLock)
        {
            _failure ??= failure;
            effectiveFailure = _failure;
        }

        foreach (var id in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(id, out var tcs))
                tcs.TrySetException(effectiveFailure);
        }
    }
}
