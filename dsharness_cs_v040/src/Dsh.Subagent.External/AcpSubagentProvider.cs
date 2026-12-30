using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;

namespace Dsh.Subagent.External;

public sealed record AcpSubagentConfig(
    string ProviderName,
    string Command,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlySet<string>? PassthroughEnv = null,
    AcpPermissionPolicy PermissionPolicy = AcpPermissionPolicy.DenyAll,
    int InitializeTimeoutMs = 10_000,
    int EofGraceMs = 4_000,
    int TermGraceMs = 2_000,
    int ProtocolVersion = 1);

public sealed class AcpSubagentPlugin : IPlugin
{
    public string Name => "@dsh/subagent-acp";
    public IReadOnlyList<string> Inject => ["subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Get(SubagentKeys.Subagents).RegisterProvider(new AcpSubagentProvider(ParseConfig(config)));
        return ValueTask.CompletedTask;
    }

    private static AcpSubagentConfig ParseConfig(object? config)
    {
        if (config is AcpSubagentConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new SubagentException("ACP subagent plugin requires config with 'command'.", SubagentErrorCodes.InvalidRequest);

        var providerName = map.TryGetValue("providerName", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            ? ps : "acp";
        var command = map.TryGetValue("command", out var c) && c is string cs && !string.IsNullOrWhiteSpace(cs)
            ? cs
            : throw new SubagentException("ACP subagent config requires non-empty 'command'.", SubagentErrorCodes.InvalidRequest);

        IReadOnlyList<string>? args = map.TryGetValue("args", out var rawArgs) && rawArgs is IEnumerable<object?> list
            ? list.Select(x => x?.ToString() ?? string.Empty).ToList()
            : null;
        Dictionary<string, string>? env = null;
        if (map.TryGetValue("env", out var rawEnv) && rawEnv is IReadOnlyDictionary<string, object?> envMap)
            env = envMap.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        HashSet<string>? passthrough = null;
        if (map.TryGetValue("passthroughEnv", out var rawPass) && rawPass is IEnumerable<object?> passList)
            passthrough = new HashSet<string>(passList.Select(x => x?.ToString() ?? string.Empty), StringComparer.OrdinalIgnoreCase);

        var policy = map.TryGetValue("permissionPolicy", out var rawPol)
            && string.Equals(rawPol?.ToString(), "allow-once", StringComparison.OrdinalIgnoreCase)
                ? AcpPermissionPolicy.AllowOnce
                : AcpPermissionPolicy.DenyAll;
        var initTimeout = map.TryGetValue("initializeTimeoutMs", out var it) && it is not null ? Convert.ToInt32(it) : 10_000;

        return new AcpSubagentConfig(providerName, command, args, env, passthrough, policy, initTimeout);
    }
}

public sealed class AcpSubagentProvider : ISubagentProvider
{
    public sealed record TransportSession(
        TextReader Reader,
        TextWriter Writer,
        Func<string?> ReadStderrTail,
        Func<ValueTask> DisposeUnderlyingAsync);

    private readonly AcpSubagentConfig _config;
    private readonly Func<ResolvedSubagentStartRequest, ValueTask<TransportSession>> _transportFactory;

    public AcpSubagentProvider(
        AcpSubagentConfig config,
        Func<ResolvedSubagentStartRequest, ValueTask<TransportSession>>? transportFactory = null)
    {
        _config = config;
        _transportFactory = transportFactory ?? SpawnProcessTransportAsync;
    }

    public string Name => _config.ProviderName;
    public SubagentCapabilities Capabilities => SubagentCapabilities.Cwd;
    public bool InheritsParentContext => false;
    public Func<ResolvedSubagentStartRequest, ValueTask<ISubagentRun>> Start => StartCoreAsync;

    private async ValueTask<ISubagentRun> StartCoreAsync(ResolvedSubagentStartRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();

        var transport = await _transportFactory(request).ConfigureAwait(false);
        var textAccumulator = new StringBuilder();
        var textGate = new Lock();

        void OnNotification(string method, JsonElement? parameters)
        {
            if (method != "session/update" || parameters is null) return;
            try
            {
                var updateParams = LosslessJson.Deserialize<AcpSessionUpdateParams>(parameters.Value);
                if (updateParams.Update.SessionUpdate == "agent_message_chunk"
                    && updateParams.Update.Content is { Type: "text", Text: { Length: > 0 } chunk })
                {
                    lock (textGate) textAccumulator.Append(chunk);
                }
            }
            catch
            {
                // Ignore unrecognized or partial update variants without breaking the stream.
            }
        }

        ValueTask<JsonElement?> OnRequest(string method, JsonElement? parameters, CancellationToken ct)
        {
            if (method == "session/request_permission" && parameters is not null)
            {
                var perm = LosslessJson.Deserialize<AcpRequestPermissionParams>(parameters.Value);
                return ValueTask.FromResult<JsonElement?>(
                    LosslessJson.SerializeToElement(DecidePermission(perm, _config.PermissionPolicy)));
            }
            throw new AcpProtocolException($"Unsupported client method '{method}'.", -32601);
        }

        var conn = new AcpNdjsonConnection(transport.Reader, transport.Writer, OnNotification, OnRequest);

        try
        {
            using var initTimeoutCts = new CancellationTokenSource(_config.InitializeTimeoutMs);
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken, initTimeoutCts.Token);

            await conn.RequestAsync<AcpInitializeParams, AcpInitializeResult>(
                "initialize",
                new AcpInitializeParams(
                    _config.ProtocolVersion,
                    new AcpClientCapabilities(),
                    new AcpClientInfo("dsh-subagent-acp", "1.0.0")),
                startupCts.Token).ConfigureAwait(false);

            var sessionResult = await conn.RequestAsync<AcpNewSessionParams, AcpNewSessionResult>(
                "session/new",
                new AcpNewSessionParams(request.Cwd, []),
                startupCts.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(sessionResult.SessionId))
                throw new AcpProtocolException("ACP session/new returned an empty sessionId.");

            return new AcpSubagentRun(
                conn,
                transport,
                sessionResult.SessionId,
                request.Task,
                () => { lock (textGate) return textAccumulator.ToString(); });
        }
        catch
        {
            // Pre-publication failure: reap everything before throwing.
            await conn.DisposeAsync().ConfigureAwait(false);
            try { await transport.DisposeUnderlyingAsync().ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private ValueTask<TransportSession> SpawnProcessTransportAsync(ResolvedSubagentStartRequest request)
    {
        var env = ProcessScrubber.BuildScrubbedEnvironment(_config.Env, _config.PassthroughEnv);
        var executable = ProcessScrubber.ResolveExecutable(_config.Command, env);

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = request.Cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (_config.Args is not null)
            foreach (var arg in _config.Args) psi.ArgumentList.Add(arg);

        psi.Environment.Clear();
        foreach (var (k, v) in env) psi.Environment[k] = v;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new SubagentException($"Failed to start ACP process '{_config.Command}'.", SubagentErrorCodes.InvalidRequest);

        var stderrBuffer = new StringBuilder();
        var stderrGate = new Lock();
        const int maxStderrChars = 8192;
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
                        stderrBuffer.Append(buf, 0, n);
                        if (stderrBuffer.Length > maxStderrChars)
                            stderrBuffer.Remove(0, stderrBuffer.Length - maxStderrChars);
                    }
                }
            }
            catch { }
        });

        string? ReadStderrTail()
        {
            lock (stderrGate) return stderrBuffer.Length == 0 ? null : stderrBuffer.ToString();
        }

        async ValueTask DisposeProcessAsync()
        {
            try
            {
                await ExternalProcessTeardown.DisposeProcessAsync(
                    process, _config.EofGraceMs, _config.TermGraceMs).ConfigureAwait(false);
            }
            finally
            {
                try { await stderrPump.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
                process.Dispose();
            }
        }

        return ValueTask.FromResult(new TransportSession(
            process.StandardOutput, process.StandardInput, ReadStderrTail, DisposeProcessAsync));
    }

    internal static AcpRequestPermissionResult DecidePermission(
        AcpRequestPermissionParams request,
        AcpPermissionPolicy policy)
    {
        if (policy == AcpPermissionPolicy.AllowOnce)
        {
            var allow = request.Options.FirstOrDefault(o =>
                            string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))
                        ?? request.Options.FirstOrDefault(o =>
                            o.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase));
            if (allow is not null)
                return new AcpRequestPermissionResult(new AcpPermissionOutcome("selected", allow.OptionId));
        }

        var reject = request.Options.FirstOrDefault(o =>
                         string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase))
                     ?? request.Options.FirstOrDefault(o =>
                         o.Kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase));
        return reject is not null
            ? new AcpRequestPermissionResult(new AcpPermissionOutcome("selected", reject.OptionId))
            : new AcpRequestPermissionResult(new AcpPermissionOutcome("cancelled"));
    }

    private sealed class AcpSubagentRun : ISubagentRun
    {
        private readonly AcpNdjsonConnection _conn;
        private readonly TransportSession _transport;
        private readonly string _sessionId;
        private readonly Func<string> _readAccumulatedText;
        private readonly CancellationTokenSource _runCts = new();
        private readonly Task<SubagentResult> _resultTask;
        private int _interrupted;
        private int _disposed;

        public AcpSubagentRun(
            AcpNdjsonConnection conn,
            TransportSession transport,
            string sessionId,
            string taskPrompt,
            Func<string> readAccumulatedText)
        {
            _conn = conn;
            _transport = transport;
            _sessionId = sessionId;
            _readAccumulatedText = readAccumulatedText;
            _resultTask = ExecutePromptAsync(taskPrompt);
        }

        public Task<SubagentResult> Result => _resultTask;

        public void Interrupt()
        {
            if (Interlocked.Exchange(ref _interrupted, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var notifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await _conn.NotifyAsync("session/cancel", new AcpCancelNotificationParams(_sessionId), notifyCts.Token).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    try { _runCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            });
        }

        private async Task<SubagentResult> ExecutePromptAsync(string taskPrompt)
        {
            try
            {
                var promptResult = await _conn.RequestAsync<AcpPromptParams, AcpPromptResult>(
                    "session/prompt",
                    new AcpPromptParams(_sessionId, [new AcpPromptContentBlock("text", taskPrompt)]),
                    _runCts.Token).ConfigureAwait(false);

                var stopReason = MapStopReason(promptResult.StopReason);
                var diagnostic = stopReason == SubagentStopReasons.Completed
                    ? null
                    : DiagnosticSanitizer.Sanitize($"ACP child ended with stopReason '{promptResult.StopReason}'.");
                return new SubagentResult(BuildOutput(_readAccumulatedText()), stopReason, Diagnostic: diagnostic);
            }
            catch (OperationCanceledException)
            {
                return new SubagentResult(
                    BuildOutput(_readAccumulatedText()), SubagentStopReasons.Aborted,
                    Diagnostic: "ACP subagent interrupted.");
            }
            catch (Exception ex)
            {
                var stderr = _transport.ReadStderrTail();
                var detail = string.IsNullOrWhiteSpace(stderr) ? ex.Message : $"{ex.Message} | stderr: {stderr}";
                return new SubagentResult(
                    BuildOutput(_readAccumulatedText()), SubagentStopReasons.Error,
                    Diagnostic: DiagnosticSanitizer.Sanitize(detail));
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _runCts.Cancel(); } catch (ObjectDisposedException) { }

            Exception? teardownFailure = null;
            try { await _conn.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { teardownFailure = ex; }

            try { await _transport.DisposeUnderlyingAsync().ConfigureAwait(false); }
            catch (Exception ex) { teardownFailure ??= ex; }

            _runCts.Dispose();
            if (teardownFailure is not null) throw teardownFailure;
        }

        private static IReadOnlyList<ContentBlock> BuildOutput(string text) =>
            string.IsNullOrEmpty(text) ? [] : [new TextBlock(text)];

        private static string MapStopReason(string? acpReason) => acpReason switch
        {
            "end_turn" or "completed" => SubagentStopReasons.Completed,
            "max_tokens" or "max_turn_requests" => SubagentStopReasons.MaxTokens,
            "refusal" => SubagentStopReasons.Refusal,
            "cancelled" => SubagentStopReasons.Aborted,
            _ => SubagentStopReasons.Error
        };
    }
}
