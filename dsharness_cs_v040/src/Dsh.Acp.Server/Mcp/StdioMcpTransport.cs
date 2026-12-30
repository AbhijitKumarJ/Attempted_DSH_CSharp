using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Subagent.External;

namespace Dsh.Acp.Server.Mcp;

/// <summary>
/// NDJSON stdio MCP transport. Correlates JSON-RPC responses by numeric id, emits
/// best-effort cancellation notifications, and tears down spawned processes through
/// the shared stdin EOF / SIGTERM / process-tree kill ladder.
/// </summary>
public sealed class StdioMcpTransport : IMcpTransport
{
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly Func<string?> _readStderrTail;
    private readonly Func<ValueTask> _disposeUnderlyingAsync;

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _readLoop;

    private long _nextId;
    private int _disposed;

    public event Action<string, JsonElement?>? NotificationReceived;

    public StdioMcpTransport(
        TextReader reader,
        TextWriter writer,
        Func<string?>? readStderrTail = null,
        Func<ValueTask>? disposeUnderlyingAsync = null)
    {
        _reader = reader;
        _writer = writer;
        _readStderrTail = readStderrTail ?? (() => null);
        _disposeUnderlyingAsync = disposeUnderlyingAsync ?? (() => ValueTask.CompletedTask);
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public static StdioMcpTransport Spawn(
        AcpStdioMcpDeclaration declaration,
        string workingDirectory,
        IReadOnlySet<string>? passthroughEnv = null,
        int eofGraceMs = 3_000,
        int termGraceMs = 2_000)
    {
        var env = ProcessScrubber.BuildScrubbedEnvironment(declaration.Env, passthroughEnv);
        var executable = ProcessScrubber.ResolveExecutable(declaration.Command, env);

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in declaration.Args)
            psi.ArgumentList.Add(arg);

        psi.Environment.Clear();
        foreach (var (k, v) in env)
            psi.Environment[k] = v;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new McpProtocolException($"Failed to start stdio MCP server '{declaration.Name}' ({declaration.Command}).");

        var stderr = new StringBuilder();
        var stderrGate = new Lock();
        const int maxStderrChars = 4096;

        var stderrPump = Task.Run(async () =>
        {
            try
            {
                var buf = new char[1024];
                int n;
                while ((n = await process.StandardError.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    lock (stderrGate)
                    {
                        stderr.Append(buf, 0, n);
                        if (stderr.Length > maxStderrChars)
                            stderr.Remove(0, stderr.Length - maxStderrChars);
                    }
                }
            }
            catch { }
        });

        string? ReadTail()
        {
            lock (stderrGate) return stderr.Length == 0 ? null : stderr.ToString();
        }

        async ValueTask DisposeProcessAsync()
        {
            try
            {
                await ExternalProcessTeardown.DisposeProcessAsync(
                    process,
                    eofGraceMs: eofGraceMs,
                    termGraceMs: termGraceMs).ConfigureAwait(false);
            }
            finally
            {
                try { await stderrPump.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
                process.Dispose();
            }
        }

        return new StdioMcpTransport(process.StandardOutput, process.StandardInput, ReadTail, DisposeProcessAsync);
    }

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams? parameters,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(ct);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await NotifyAsync(
                            McpMethods.NotificationsCancelled,
                            new McpCancelledParams(id, "Caller cancelled request"),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
        });

        try
        {
            JsonElement? paramEl = parameters is null ? null : LosslessJson.SerializeToElement(parameters);
            var frame = new McpRpcRequest("2.0", id, method, paramEl);
            await WriteLineAsync(Frame(frame), ct).ConfigureAwait(false);

            var raw = await tcs.Task.ConfigureAwait(false);
            if (raw is null)
                throw new McpProtocolException($"MCP method '{method}' returned empty result.");

            return LosslessJson.Deserialize<TResult>(raw.Value);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public ValueTask NotifyAsync<TParams>(string method, TParams? parameters, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return ValueTask.CompletedTask;
        JsonElement? paramEl = parameters is null ? null : LosslessJson.SerializeToElement(parameters);
        var frame = new McpRpcNotification("2.0", method, paramEl);
        return WriteLineAsync(Frame(frame), ct);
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
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_disposeCts.Token).ConfigureAwait(false);
                if (line is null) break;

                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;

                ProcessIncomingLine(trimmed);
            }

            var tail = DiagnosticSanitizer.Sanitize(_readStderrTail());
            var msg = string.IsNullOrWhiteSpace(tail)
                ? "Stdio MCP server closed stdout unexpectedly."
                : $"Stdio MCP server closed stdout unexpectedly (stderr: {tail}).";
            FailAllPending(new McpProtocolException(msg));
        }
        catch (OperationCanceledException)
        {
            FailAllPending(new OperationCanceledException("Stdio MCP transport disposed."));
        }
        catch (Exception ex)
        {
            FailAllPending(new McpProtocolException($"Stdio MCP read error: {ex.Message}", inner: ex));
        }
    }

    private void ProcessIncomingLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
        var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;

        if (hasMethod)
        {
            // A frame carrying a method is a notification or a server→client request; it is
            // never a response, even when it also carries an id that collides with ours.
            if (!hasId)
            {
                JsonElement? p = root.TryGetProperty("params", out var pr) ? pr.Clone() : null;
                try { NotificationReceived?.Invoke(methodProp.GetString()!, p); } catch { }
            }
            return;
        }

        if (hasId && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var responseId))
        {
            if (!_pending.TryRemove(responseId, out var tcs)) return;

            if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
            {
                var code = errProp.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32000;
                var msg = errProp.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()! : "MCP server error";
                tcs.TrySetException(new McpProtocolException($"MCP error ({code}): {msg}", code));
                return;
            }

            JsonElement? result = root.TryGetProperty("result", out var rp) ? rp.Clone() : null;
            tcs.TrySetResult(result);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        FailAllPending(new OperationCanceledException("Stdio MCP transport disposed."));

        try { await _disposeUnderlyingAsync().ConfigureAwait(false); } catch { }
        try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }

        _writeGate.Dispose();
        _disposeCts.Dispose();
    }
}
