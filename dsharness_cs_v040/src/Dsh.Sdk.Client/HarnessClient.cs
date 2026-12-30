using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Dsh.Core.Session;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Client;

public interface INotificationSubscription : IAsyncDisposable
{
    ValueTask<HarnessNotification> NextAsync(CancellationToken ct = default);
    bool TryNext(out HarnessNotification? notification);
    IAsyncEnumerable<HarnessNotification> ReadAllAsync(CancellationToken ct = default);
}

public sealed class HarnessClient : IAsyncDisposable
{
    private sealed class SubscriptionImpl(
        string id,
        NotificationFilter? filter,
        Action<string> unsubscribe) : INotificationSubscription
    {
        private readonly Channel<HarnessNotification> _channel = Channel.CreateUnbounded<HarnessNotification>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        private int _closed;

        public string Id { get; } = id;

        public void Push(HarnessNotification notification)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            if (filter is null || filter(notification))
                _channel.Writer.TryWrite(notification);
        }

        public void Fail(Exception ex)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                _channel.Writer.TryComplete(ex);
        }

        public ValueTask<HarnessNotification> NextAsync(CancellationToken ct = default) =>
            _channel.Reader.ReadAsync(ct);

        public bool TryNext(out HarnessNotification? notification) =>
            _channel.Reader.TryRead(out notification);

        public IAsyncEnumerable<HarnessNotification> ReadAllAsync(CancellationToken ct = default) =>
            _channel.Reader.ReadAllAsync(ct);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _channel.Writer.TryComplete();
                unsubscribe(Id);
            }
            return ValueTask.CompletedTask;
        }
    }

    private const int MaxStderrTailLines = 50;
    private const int MaxCancelledQuestionHistory = 1024;

    private readonly HarnessClientOptions _options;
    private readonly Lock _gate = new();
    private readonly Queue<string> _stderrTail = new();
    private readonly ConcurrentDictionary<string, SubscriptionImpl> _subscriptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessionParents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeQuestions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _cancelledQuestions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _cancelledQuestionOrder = new();

    private Process? _child;
    private int? _lastExitCode;
    private JsonRpcLineTransport? _transport;
    private Task _stderrPump = Task.CompletedTask;
    private Task? _closeTask;
    private bool _started;
    private bool _closed;
    private int _subSeq;

    private bool IsClosed
    {
        get { lock (_gate) { return _closed; } }
    }

    public HarnessClient(HarnessClientOptions? options = null)
    {
        _options = options ?? new HarnessClientOptions();
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(HarnessClient), "Closed HarnessClient cannot be reused.");
            if (_started) return;

            Process? spawnedChild = null;
            JsonRpcLineTransport? createdTransport = null;
            try
            {
                if (_options.CustomPipeReader is not null && _options.CustomPipeWriter is not null)
                {
                    createdTransport = new JsonRpcLineTransport(_options.CustomPipeReader, _options.CustomPipeWriter);
                }
                else
                {
                    spawnedChild = SpawnRuntimeProcess();
                    _child = spawnedChild;
                    _stderrPump = Task.Run(() => DrainStderrAsync(spawnedChild.StandardError));
                    createdTransport = new JsonRpcLineTransport(spawnedChild.StandardOutput.BaseStream, spawnedChild.StandardInput.BaseStream);
                }

                createdTransport.OnRequest(HandleServerRequestAsync);
                createdTransport.OnNotification(HandleNotification);
                createdTransport.OnClosed(err =>
                {
                    var closedErr = new TransportClosedError("Runtime transport closed.", TryGetExitCode(), GetStderrTail(), err);
                    foreach (var sub in _subscriptions.Values)
                        sub.Fail(closedErr);
                });

                createdTransport.Start();
                _transport = createdTransport;
                _started = true;
            }
            catch
            {
                _transport = null;
                _started = false;
                if (createdTransport is not null)
                    _ = createdTransport.CloseAsync();
                if (spawnedChild is not null)
                {
                    try { if (!spawnedChild.HasExited) spawnedChild.Kill(entireProcessTree: true); } catch { }
                    try { spawnedChild.Dispose(); } catch { }
                    _child = null;
                    _stderrPump = Task.CompletedTask;
                }
                throw;
            }
        }
    }

    public async Task<InitializeResult> InitializeAsync(InitializeParams parameters, CancellationToken ct = default)
    {
        Start();

        var effective = _options.OnUserQuestion is null
            ? parameters
            : parameters with
            {
                Capabilities = (parameters.Capabilities ?? new SdkHostCapabilities()) with { UserQuestions = true }
            };

        var raw = await RequestAsync(SdkMethods.Initialize, effective, _options.InitializeTimeoutMs, ct).ConfigureAwait(false);
        var result = raw is { } el ? el.Deserialize(LosslessJson.GetRequiredTypeInfo<InitializeResult>()) : null;

        if (result?.ServerInfo is null
            || string.IsNullOrEmpty(result.ServerInfo.Name)
            || string.IsNullOrEmpty(result.ServerInfo.Version))
        {
            throw new SdkProtocolError($"initialize returned no valid serverInfo identity: {raw}");
        }

        return result;
    }

    public async Task<SessionPromptResult> PromptAsync(SessionPromptParams parameters, CancellationToken ct = default)
    {
        var raw = await RequestAsync(SdkMethods.SessionPrompt, parameters, _options.RequestTimeoutMs, ct).ConfigureAwait(false);
        return (raw is { } el ? el.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionPromptResult>()) : null)
            ?? throw new SdkProtocolError("session/prompt returned no messageId.");
    }

    public async Task<SessionQueryResult> QueryAsync(SessionQueryParams parameters, CancellationToken ct = default)
    {
        var raw = await RequestAsync(SdkMethods.SessionQuery, parameters, _options.RequestTimeoutMs, ct).ConfigureAwait(false);
        return (raw is { } el ? el.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionQueryResult>()) : null)
            ?? throw new SdkProtocolError("session/query returned invalid payload.");
    }

    public Task ResumeAsync(string sessionId, CancellationToken ct = default) =>
        RequestAsync(SdkMethods.SessionResume, new SessionResumeParams(sessionId), _options.RequestTimeoutMs, ct);

    public Task WaitAsync(string sessionId, CancellationToken ct = default) =>
        RequestAsync(SdkMethods.SessionWait, new SessionWaitParams(sessionId), _options.RequestTimeoutMs, ct);

    public async Task<string> GetWorkingDirectoryAsync(string sessionId, CancellationToken ct = default)
    {
        var raw = await RequestAsync(SdkMethods.WorkingDirectoryGet, new SessionWorkingDirectoryParams(sessionId), _options.RequestTimeoutMs, ct).ConfigureAwait(false);
        return (raw is { } el ? el.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionWorkingDirectoryResult>())?.Directory : null)
            ?? throw new SdkProtocolError("session/working-directory/get returned no directory.");
    }

    public async Task<string> SetWorkingDirectoryAsync(string sessionId, string directory, CancellationToken ct = default)
    {
        var raw = await RequestAsync(SdkMethods.WorkingDirectorySet, new SessionWorkingDirectorySetParams(sessionId, directory), _options.RequestTimeoutMs, ct).ConfigureAwait(false);
        return (raw is { } el ? el.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionWorkingDirectoryResult>())?.Directory : null)
            ?? throw new SdkProtocolError("session/working-directory/set returned no directory.");
    }

    public async Task<JsonElement?> RequestAsync(
        string method,
        object? parameters = null,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        Start();
        var transport = _transport ?? throw new TransportClosedError("Transport unavailable.", TryGetExitCode(), GetStderrTail());

        using var timeoutCts = timeoutMs is > 0 ? new CancellationTokenSource(timeoutMs.Value) : null;
        using var linked = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            return await transport.RequestAsync(method, parameters, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
        {
            throw new RequestTimeoutError(method, timeoutMs!.Value, GetStderrTail());
        }
        catch (EndOfStreamException ex)
        {
            throw new TransportClosedError($"Transport closed during '{method}'.", TryGetExitCode(), GetStderrTail(), ex);
        }
        catch (IOException ex)
        {
            throw new TransportClosedError($"Transport closed during '{method}'.", TryGetExitCode(), GetStderrTail(), ex);
        }
        catch (ObjectDisposedException) when (IsClosed)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw new TransportClosedError($"Transport closed during '{method}'.", TryGetExitCode(), GetStderrTail(), ex);
        }
    }

    public INotificationSubscription Subscribe(NotificationFilter? filter = null)
    {
        var id = $"sub_{Interlocked.Increment(ref _subSeq)}";
        var sub = new SubscriptionImpl(id, filter, key => _subscriptions.TryRemove(key, out _));
        _subscriptions[id] = sub;
        return sub;
    }

    /// <summary>
    /// Client-side session-tree filter scoped to sessionId and all descendants observed via subagent.started.
    /// </summary>
    public INotificationSubscription SubscribeSessionTree(string rootSessionId) =>
        Subscribe(n =>
        {
            if (n.Params is null || n.Params.Value.ValueKind != JsonValueKind.Object) return false;
            if (!n.Params.Value.TryGetProperty("sessionId", out var sidProp) || sidProp.ValueKind != JsonValueKind.String)
                return false;

            var sid = sidProp.GetString()!;
            return sid == rootSessionId || IsDescendantOf(sid, rootSessionId);
        });

    public Task CloseAsync()
    {
        lock (_gate)
        {
            _closeTask ??= PerformCloseAsync();
            return _closeTask;
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private async Task PerformCloseAsync()
    {
        List<CancellationTokenSource> toCancel;
        lock (_gate)
        {
            _closed = true;
            toCancel = [];
            foreach (var (reqId, _) in _activeQuestions.ToArray())
            {
                if (_activeQuestions.TryRemove(reqId, out var removed))
                    toCancel.Add(removed);
            }
            _cancelledQuestions.Clear();
            _cancelledQuestionOrder.Clear();
        }

        // Cancel any in-flight host user-question callbacks; Dispose() is owned solely by HandleServerRequestAsync.
        foreach (var removed in toCancel)
        {
            try { await removed.CancelAsync().ConfigureAwait(false); } catch { }
        }

        // Best-effort protocol shutdown bounded by ShutdownTimeoutMs.
        if (_transport is not null)
        {
            try
            {
                using var shutdownCts = new CancellationTokenSource(Math.Max(0, _options.ShutdownTimeoutMs));
                await _transport.RequestAsync(SdkMethods.Shutdown, EmptyJsonObject.Instance, shutdownCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Fall through to process teardown ladder.
            }
        }

        if (_child is not null)
        {
            await ProcessTeardownLadder.DisposeProcessAsync(_child, _options.DisposeEofGraceMs, _options.DisposeGraceMs)
                .ConfigureAwait(false);
            _lastExitCode = TryGetExitCode();
            try { await _stderrPump.ConfigureAwait(false); } catch { }
            _child.Dispose();
            _child = null;
        }

        if (_transport is not null)
            await _transport.CloseAsync().ConfigureAwait(false);

        foreach (var sub in _subscriptions.Values)
            await sub.DisposeAsync().ConfigureAwait(false);
        _subscriptions.Clear();
    }

    private async Task<object?> HandleServerRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (method == SdkMethods.ApprovalRequest)
        {
            if (_options.OnApprovalRequest is null)
                return new ApprovalRequestResult("rejected");

            var req = (parameters is { } p ? p.Deserialize(LosslessJson.GetRequiredTypeInfo<ApprovalRequestParams>()) : null)
                ?? throw new SdkProtocolError("Malformed approval/request payload.");
            var decision = await _options.OnApprovalRequest(req, ct).ConfigureAwait(false);
            return new ApprovalRequestResult(decision);
        }

        if (method == SdkMethods.UserQuestionAsk)
        {
            if (_options.OnUserQuestion is null)
                throw new JsonRpcResponseError(-32601, "No user-question handler registered.");

            var req = (parameters is { } p ? p.Deserialize(LosslessJson.GetRequiredTypeInfo<SdkUserQuestionRequest>()) : null)
                ?? throw new SdkProtocolError("Malformed user-question/ask payload.");

            using var qCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var cancelImmediately = false;
            lock (_gate)
            {
                _activeQuestions[req.RequestId] = qCts;
                if (_cancelledQuestions.TryRemove(req.RequestId, out _) || _closed)
                    cancelImmediately = true;
            }
            if (cancelImmediately)
            {
                try { qCts.Cancel(); } catch { }
            }
            try
            {
                return await _options.OnUserQuestion(req, qCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeQuestions.TryRemove(req.RequestId, out _);
            }
        }

        throw new JsonRpcResponseError(-32601, $"Unsupported server-to-client method '{method}'.");
    }

    private void HandleNotification(string method, JsonElement? parameters)
    {
        if (method == SdkMethods.SubagentStarted && parameters is { ValueKind: JsonValueKind.Object } startedEl)
        {
            var started = startedEl.Deserialize(LosslessJson.GetRequiredTypeInfo<SubagentStartedNotification>());
            if (started is not null
                && !string.IsNullOrEmpty(started.SessionId)
                && !string.IsNullOrEmpty(started.ParentSessionId)
                && started.SessionId != started.ParentSessionId)
            {
                _sessionParents[started.SessionId] = started.ParentSessionId;
            }
        }
        else if (method == SdkMethods.UserQuestionCancelled && parameters is { ValueKind: JsonValueKind.Object } cancelEl)
        {
            var cancelled = cancelEl.Deserialize(LosslessJson.GetRequiredTypeInfo<SdkUserQuestionCancelled>());
            if (cancelled is not null && !string.IsNullOrEmpty(cancelled.RequestId))
            {
                CancellationTokenSource? toCancel = null;
                lock (_gate)
                {
                    if (_activeQuestions.TryRemove(cancelled.RequestId, out var qCts))
                    {
                        toCancel = qCts;
                    }
                    else if (_cancelledQuestions.TryAdd(cancelled.RequestId, 0))
                    {
                        _cancelledQuestionOrder.Enqueue(cancelled.RequestId);
                        while (_cancelledQuestions.Count > MaxCancelledQuestionHistory
                               && _cancelledQuestionOrder.TryDequeue(out var oldest))
                        {
                            _cancelledQuestions.TryRemove(oldest, out _);
                        }
                        while (_cancelledQuestionOrder.Count > MaxCancelledQuestionHistory * 2
                               && _cancelledQuestionOrder.TryDequeue(out _))
                        {
                        }
                    }
                }
                if (toCancel is not null)
                {
                    try { toCancel.Cancel(); } catch { }
                }
            }
        }

        var note = new HarnessNotification(method, parameters);
        foreach (var sub in _subscriptions.Values)
            sub.Push(note);
    }

    private bool IsDescendantOf(string candidateId, string ancestorId)
    {
        var cur = candidateId;
        var guard = 0;
        while (_sessionParents.TryGetValue(cur, out var parent) && guard++ < 64)
        {
            if (parent == ancestorId) return true;
            cur = parent;
        }
        return false;
    }

    private Process SpawnRuntimeProcess()
    {
        var exe = _options.ExecutablePath ?? "dsh";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = _options.ProcessCwd is null ? Directory.GetCurrentDirectory() : Path.GetFullPath(_options.ProcessCwd),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (_options.LaunchArguments is not null)
        {
            foreach (var arg in _options.LaunchArguments)
                psi.ArgumentList.Add(arg);
        }
        else
        {
            psi.ArgumentList.Add("--profile");
            psi.ArgumentList.Add(_options.Profile);
            if (_options.Patches is not null)
            {
                foreach (var patch in _options.Patches)
                {
                    psi.ArgumentList.Add("--patch");
                    psi.ArgumentList.Add(Path.GetFullPath(patch));
                }
            }
        }

        if (_options.Environment is not null)
        {
            psi.Environment.Clear();
            foreach (var (k, v) in _options.Environment)
            {
                if (v is null)
                    psi.Environment.Remove(k);
                else
                    psi.Environment[k] = v;
            }
        }

        if (!string.IsNullOrWhiteSpace(_options.DshHome))
            psi.Environment["DSH_HOME"] = Path.GetFullPath(_options.DshHome);

        return Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start runtime executable '{exe}'.");
    }

    private async Task DrainStderrAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_stderrTail)
                {
                    if (_stderrTail.Count >= MaxStderrTailLines) _stderrTail.Dequeue();
                    _stderrTail.Enqueue(line);
                }
            }
        }
        catch { }
    }

    private string GetStderrTail()
    {
        lock (_stderrTail) { return string.Join('\n', _stderrTail); }
    }

    /// <summary>Child runtime exit code captured after <see cref="CloseAsync"/> teardown, if spawned.</summary>
    public int? ExitCode
    {
        get { lock (_gate) { return _lastExitCode; } }
    }

    private int? TryGetExitCode()
    {
        try { return _child is { HasExited: true } c ? c.ExitCode : null; }
        catch { return null; }
    }
}
