using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Subagent.External;

namespace Dsh.Workflow;

public interface IWorkflowHostBridge
{
    void ReportPhase(string title);
    void ReportLog(string message);
    Task<WorkflowAgentCallOutcome> InvokeAgentAsync(WorkflowAgentCallRequest request, CancellationToken ct);
}

public sealed record ScriptExecutionOutcome(
    JsonElement Value,
    int? ScriptAcceptedAgentCount = null);

public interface IWorkflowScriptRunner
{
    Task<ScriptExecutionOutcome> ExecuteAsync(
        string script,
        JsonElement args,
        string workingDirectory,
        IWorkflowHostBridge host,
        CancellationToken ct);
}

/// <summary>
/// Out-of-process Node.js workflow script runner over NDJSON stdio. Scripts are async function
/// bodies with args, agent(opts), phase(title) and log(message) globals.
/// </summary>
public sealed class NodePtcWorkflowScriptRunner(
    string nodeCommand = "node",
    int eofGraceMs = 2_000,
    int termGraceMs = 2_000) : IWorkflowScriptRunner
{
    private const string BootstrapScript = """
        const readline = require('node:readline');
        const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
        const pending = new Map();
        let nextCallId = 1;
        let acceptedAgents = 0;

        function send(obj) {
          process.stdout.write(JSON.stringify(obj) + '\n');
        }

        let initResolve;
        const initPromise = new Promise((r) => { initResolve = r; });

        rl.on('line', (line) => {
          if (!line.trim()) return;
          let msg;
          try { msg = JSON.parse(line); } catch { return; }
          if (msg.type === 'init') {
            initResolve(msg);
          } else if (msg.type === 'agent_reply') {
            const waiter = pending.get(msg.callId);
            if (!waiter) return;
            pending.delete(msg.callId);
            if (msg.ok) waiter.resolve(msg.result);
            else waiter.reject(new Error(msg.error || 'Subagent call failed'));
          }
        });

        rl.on('close', () => {
          for (const w of pending.values()) w.reject(new Error('Host closed workflow pipe'));
          pending.clear();
        });

        function phase(title) {
          send({ type: 'phase', title: String(title ?? '') });
        }

        function log(message) {
          send({ type: 'log', message: String(message ?? '') });
        }

        function agent(options) {
          acceptedAgents += 1;
          const callId = nextCallId++;
          return new Promise((resolve, reject) => {
            pending.set(callId, { resolve, reject });
            send({ type: 'agent_call', callId, request: options ?? {} });
          });
        }

        (async () => {
          const init = await initPromise;
          try {
            const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
            const fn = new AsyncFunction('args', 'agent', 'phase', 'log', init.script);
            const raw = await fn(init.args, agent, phase, log);
            const normalized = raw === undefined ? null : JSON.parse(JSON.stringify(raw));
            send({ type: 'done', value: normalized, agentsAccepted: acceptedAgents });
          } catch (err) {
            const message = err && typeof err.message === 'string' ? err.message : String(err);
            send({ type: 'error', error: message, agentsAccepted: acceptedAgents });
          } finally {
            rl.close();
          }
        })();
        """;

    public async Task<ScriptExecutionOutcome> ExecuteAsync(
        string script,
        JsonElement args,
        string workingDirectory,
        IWorkflowHostBridge host,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var env = ProcessScrubber.BuildScrubbedEnvironment();
        var executable = ProcessScrubber.ResolveExecutable(nodeCommand, env);

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(BootstrapScript);

        psi.Environment.Clear();
        foreach (var (k, v) in env)
            psi.Environment[k] = v;

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new WorkflowException($"Failed to launch Node workflow runtime '{nodeCommand}'.", WorkflowErrorCodes.ScriptFailed);

        var writeGate = new SemaphoreSlim(1, 1);
        var inFlightCalls = new ConcurrentDictionary<Task, byte>();
        var stderr = new StringBuilder();
        var stderrPump = Task.Run(async () =>
        {
            try
            {
                var buf = new char[1024];
                int n;
                while ((n = await process.StandardError.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    if (stderr.Length < 4096) stderr.Append(buf, 0, n);
                }
            }
            catch { }
        });

        async Task WriteFrameAsync(string json)
        {
            await writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await process.StandardInput.WriteLineAsync(json).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch { }
            finally
            {
                writeGate.Release();
            }
        }

        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var cancelReg = ct.Register(() =>
        {
            try { workerCts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.Run(async () =>
            {
                try { await ExternalProcessTeardown.DisposeProcessAsync(process, 0, termGraceMs).ConfigureAwait(false); }
                catch { }
            });
        });

        try
        {
            await WriteFrameAsync(Frame(new WorkerInitCommand("init", script, args))).ConfigureAwait(false);

            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(workerCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    var errText = DiagnosticSanitizer.Sanitize(stderr.ToString());
                    throw new WorkflowException(
                        string.IsNullOrWhiteSpace(errText)
                            ? "Workflow worker exited before reporting a result."
                            : $"Workflow worker exited unexpectedly: {errText}",
                        WorkflowErrorCodes.ScriptFailed);
                }

                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                switch (type)
                {
                    case "phase":
                        host.ReportPhase(root.TryGetProperty("title", out var pt) ? pt.GetString() ?? string.Empty : string.Empty);
                        break;

                    case "log":
                        host.ReportLog(root.TryGetProperty("message", out var lm) ? lm.GetString() ?? string.Empty : string.Empty);
                        break;

                    case "agent_call":
                        var callId = root.GetProperty("callId").GetInt64();
                        var req = LosslessJson.Deserialize<WorkflowAgentCallRequest>(root.GetProperty("request"));
                        var callTask = DispatchAgentCallAsync(callId, req, host, WriteFrameAsync, workerCts.Token);
                        inFlightCalls[callTask] = 0;
                        _ = callTask.ContinueWith(tsk => inFlightCalls.TryRemove(tsk, out _), TaskScheduler.Default);
                        break;

                    case "done":
                        var value = root.TryGetProperty("value", out var v)
                            ? LosslessJson.Snapshot(v, "workflow:return")
                            : WorkflowValidation.JsonNull();
                        int? accepted = root.TryGetProperty("agentsAccepted", out var ac) && ac.TryGetInt32(out var aci)
                            ? aci : null;
                        return new ScriptExecutionOutcome(value, accepted);

                    case "error":
                        var rawErr = root.TryGetProperty("error", out var em) ? em.GetString() : null;
                        var errMsg = DiagnosticSanitizer.Sanitize(rawErr) ?? "Workflow script error";
                        throw new WorkflowException(errMsg, WorkflowErrorCodes.ScriptFailed);
                }
            }
        }
        finally
        {
            // Cancel fire-and-forget agent calls so worker crash/error cannot leave children
            // running for their full lifetime while the caller waits for teardown.
            try { workerCts.Cancel(); } catch (ObjectDisposedException) { }

            try { await ExternalProcessTeardown.DisposeProcessAsync(process, eofGraceMs, termGraceMs).ConfigureAwait(false); }
            catch { }

            var remaining = inFlightCalls.Keys.ToArray();
            if (remaining.Length > 0)
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }

            try { await stderrPump.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
            writeGate.Dispose();
        }
    }

    private static string Frame<T>(T value) =>
        Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value));

    private static async Task DispatchAgentCallAsync(
        long callId,
        WorkflowAgentCallRequest request,
        IWorkflowHostBridge host,
        Func<string, Task> writeFrame,
        CancellationToken ct)
    {
        WorkerAgentReplyCommand reply;
        try
        {
            var outcome = await host.InvokeAgentAsync(request, ct).ConfigureAwait(false);
            reply = new WorkerAgentReplyCommand("agent_reply", callId, Ok: true, Result: outcome);
        }
        catch (Exception ex)
        {
            reply = new WorkerAgentReplyCommand("agent_reply", callId, Ok: false, Error: ex.Message);
        }

        await writeFrame(Frame(reply)).ConfigureAwait(false);
    }
}
