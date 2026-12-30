using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Sandbox.Policy;

namespace Dsh.Ptc.Runtime.Node;

public sealed record NodePtcRuntimeConfig(
    string NodeExecutable = "node",
    int DefaultTimeoutMs = 120_000,
    int MaxTimeoutMs = 600_000,
    bool DisableNodeApi = false);

internal sealed record WorkerMessage(
    string Type,
    string? Id = null,
    string? Namespace = null,
    string? Tool = null,
    JsonElement? Args = null,
    JsonElement? Result = null,
    string? Error = null,
    string? ToolName = null,
    string? Text = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(WorkerMessage))]
internal sealed partial class NodePtcWorkerJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class NodePtcRuntimePlugin : IPlugin
{
    public string Name => "@dsh/ptc-runtime-node";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var runtime = new NodePtcRuntime(cfg, ctx);
        ctx.Provide(PtcRuntimeKeys.PtcRuntime, runtime);
        ctx.On<Session>(
            SessionKeys.Disposed,
            session => _ = TrySandboxFor(ctx)?.ReleaseSessionAsync(session.Id),
            new EventOptions(Global: true));
        ctx.Effect(async () => await runtime.DisposeAsync().ConfigureAwait(false), "dispose-node-ptc-runtime");
        return ValueTask.CompletedTask;
    }

    private static ISandboxProvider? TrySandboxFor(HarnessContext ctx) =>
        ctx.TryGet(SandboxKeys.Sandbox, out var sb) ? sb : null;

    private static NodePtcRuntimeConfig ParseConfig(object? config)
    {
        if (config is NodePtcRuntimeConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new NodePtcRuntimeConfig();

        var exe = map.TryGetValue("nodeExecutable", out var e) && e is string es && !string.IsNullOrWhiteSpace(es)
            ? es
            : "node";
        var defMs = map.TryGetValue("defaultTimeoutMs", out var d) && d is not null ? Convert.ToInt32(d) : 120_000;
        var maxMs = map.TryGetValue("maxTimeoutMs", out var m) && m is not null ? Convert.ToInt32(m) : 600_000;
        var disableNodeApi = map.TryGetValue("disableNodeApi", out var dna) && dna is bool bDna && bDna;
        return new NodePtcRuntimeConfig(exe, defMs, maxMs, disableNodeApi);
    }
}

public sealed class NodePtcRuntime(NodePtcRuntimeConfig? config = null, HarnessContext? ctx = null) : IPtcRuntime
{
    private readonly NodePtcRuntimeConfig _config = config ?? new NodePtcRuntimeConfig();
    private readonly HarnessContext? _ctx = ctx;
    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();
    private volatile bool _disposed;

    private ISandboxProvider? TrySandbox() =>
        _ctx is not null && _ctx.TryGet(SandboxKeys.Sandbox, out var sb) ? sb : null;

    public string Language => "typescript";
    public string Isolation => "node-subprocess";
    public PtcProgramFormat ProgramFormat => PtcProgramFormat.FunctionBody;
    public PtcTimeoutCapabilities? Timeout => new(_config.DefaultTimeoutMs, _config.MaxTimeoutMs);
    public string? SandboxModeCapability => TrySandbox() is not null ? "sandbox" : null;
    public string? ExecutionInstructions => null;

    public PtcRunSpec Resolve(PtcRunRequest request)
    {
        int? timeoutMs = request.NoDeadline
            ? null
            : Math.Clamp(request.TimeoutMs ?? _config.DefaultTimeoutMs, 1, _config.MaxTimeoutMs);

        var cwd = string.IsNullOrWhiteSpace(request.Cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(request.Cwd);

        return new PtcRunSpec(
            Program: request.Program,
            Bindings: request.Bindings,
            Cwd: cwd,
            TimeoutMs: timeoutMs,
            StateOwner: request.StateOwner,
            SandboxPolicy: request.SandboxPolicy,
            CancellationToken: request.CancellationToken);
    }

    public async ValueTask<PtcRunResult> RunAsync(PtcRunSpec spec)
    {
        if (_disposed)
            return new PtcRunResult([], Error: new PtcRunFailure(PtcRunFailureKind.Substrate, "Node PTC runtime is disposed."));

        var tempDir = Path.Combine(Path.GetTempPath(), $"dsh-ptc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var userProgramPath = Path.Combine(tempDir, "program.mts");
        var harnessPath = Path.Combine(tempDir, "harness.mjs");

        try
        {
            await File.WriteAllTextAsync(userProgramPath, BuildUserModuleSource(spec), Encoding.UTF8, spec.CancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(harnessPath, BuildHarnessSource(userProgramPath, spec.Bindings, _config.DisableNodeApi, spec.Program), Encoding.UTF8, spec.CancellationToken).ConfigureAwait(false);
            return await ExecuteSubprocessAsync(harnessPath, spec).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private async Task<PtcRunResult> ExecuteSubprocessAsync(string harnessPath, PtcRunSpec spec)
    {
        IReadOnlyList<string> rawArgv = [_config.NodeExecutable, "--no-warnings", harnessPath];
        ConfinedArgv? confined = null;

        if (spec.SandboxPolicy is { Mode: not SandboxMode.DangerFullAccess } sbPolicy)
        {
            var sandbox = TrySandbox()
                ?? throw new HarnessException(
                    SandboxOutcomeClassifier.BuildUnavailableMessage(sbPolicy.Mode),
                    SandboxErrorCodes.Unavailable);

            confined = await sandbox.ConfineAsync(
                rawArgv,
                new SandboxWrapContext(sbPolicy, (spec.StateOwner as Dsh.Core.Session.Session)?.Id),
                spec.CancellationToken).ConfigureAwait(false);
        }

        var finalArgv = confined?.Argv ?? rawArgv;
        var psi = new ProcessStartInfo
        {
            FileName = finalArgv[0],
            WorkingDirectory = spec.Cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // A BOM on stdin would break the worker's JSON.parse on the first frame.
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        psi.StandardInputEncoding = utf8NoBom;
        psi.StandardOutputEncoding = utf8NoBom;
        psi.StandardErrorEncoding = utf8NoBom;
        for (var i = 1; i < finalArgv.Count; i++) psi.ArgumentList.Add(finalArgv[i]);
        if (confined?.EnvironmentOverrides is { } envOverrides)
        {
            foreach (var (key, value) in envOverrides) psi.Environment[key] = value;
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Node executable '{_config.NodeExecutable}'.");

        _activeProcesses[proc.Id] = proc;

        using var timeoutCts = spec.TimeoutMs is { } ms ? new CancellationTokenSource(ms) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(spec.CancellationToken, timeoutCts.Token);

        var logs = new List<string>();
        var stderrBuilder = new StringBuilder();
        var stdinLock = new SemaphoreSlim(1, 1);
        var bindingTasks = new ConcurrentBag<Task>();
        var bindingsByNs = spec.Bindings.ToDictionary(b => b.Name, StringComparer.Ordinal);

        JsonElement? completionValue = null;
        PtcRunFailure? failure = null;
        var completedNormally = false;

        using var cancelReg = linkedCts.Token.Register(() => TryKillTree(proc));

        // Drain stderr concurrently so a chatty worker cannot deadlock the stdout pump.
        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } errLine)
                stderrBuilder.AppendLine(errLine);
        });

        try
        {
            while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                WorkerMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize(line, NodePtcWorkerJsonContext.Default.WorkerMessage);
                }
                catch
                {
                    logs.Add(line);
                    continue;
                }

                if (msg is null) continue;

                switch (msg.Type)
                {
                    case "log":
                        if (msg.Text is not null) logs.Add(msg.Text);
                        break;

                    case "call":
                        bindingTasks.Add(HandleBindingCallAsync(
                            msg, bindingsByNs, proc.StandardInput, stdinLock, linkedCts.Token));
                        break;

                    case "done":
                        completionValue = msg.Result;
                        completedNormally = true;
                        break;

                    case "error":
                        failure = new PtcRunFailure(PtcRunFailureKind.Program, msg.Error ?? "Program threw an error.");
                        completedNormally = true;
                        break;
                }
            }

            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);
            if (!bindingTasks.IsEmpty)
                await Task.WhenAll(bindingTasks).ConfigureAwait(false);
        }
        finally
        {
            _activeProcesses.TryRemove(proc.Id, out _);
            stdinLock.Dispose();
        }

        var stderrText = stderrBuilder.ToString().Trim();
        PtcRunSandbox? sandboxReport = null;

        if (spec.SandboxPolicy is { } activePolicy)
        {
            string? enforcement = confined is null
                ? null
                : SandboxOutcomeClassifier.FormatEnforcement(confined.Enforcement);
            var denied = false;

            if (confined is not null)
            {
                var assessment = SandboxOutcomeClassifier.Assess(confined, proc.ExitCode, stderrText);
                if (assessment.Classification == SandboxStderrClassification.RunnerFailed)
                {
                    return new PtcRunResult(
                        logs,
                        Sandbox: new PtcRunSandbox(SandboxModeParser.Format(activePolicy.Mode), false, enforcement),
                        Error: new PtcRunFailure(
                            PtcRunFailureKind.Substrate,
                            SandboxOutcomeClassifier.BuildUnavailableMessage(activePolicy.Mode, assessment.FailureDetail)));
                }

                var combinedDiagnostic = $"{stderrText}\n{failure?.Message}";
                denied = assessment.Classification == SandboxStderrClassification.Denied
                    || confined.DenialSignatures.Any(sig =>
                        combinedDiagnostic.Contains(sig, StringComparison.OrdinalIgnoreCase));
            }

            sandboxReport = new PtcRunSandbox(SandboxModeParser.Format(activePolicy.Mode), denied, enforcement);
        }

        if (spec.CancellationToken.IsCancellationRequested)
            return new PtcRunResult(logs, Sandbox: sandboxReport, Error: new PtcRunFailure(PtcRunFailureKind.Abort, "Program aborted."));

        if (timeoutCts.IsCancellationRequested)
            return new PtcRunResult(logs, Sandbox: sandboxReport, Error: new PtcRunFailure(PtcRunFailureKind.Timeout, $"Program timed out after {spec.TimeoutMs} ms."));

        if (failure is not null)
            return new PtcRunResult(logs, Sandbox: sandboxReport, Error: failure);

        if (!completedNormally || proc.ExitCode != 0)
        {
            return new PtcRunResult(
                logs,
                Sandbox: sandboxReport,
                Error: new PtcRunFailure(
                    PtcRunFailureKind.Substrate,
                    string.IsNullOrEmpty(stderrText) ? $"Node worker exited with code {proc.ExitCode}." : stderrText));
        }

        return new PtcRunResult(logs, Value: completionValue, Sandbox: sandboxReport);
    }

    private static async Task HandleBindingCallAsync(
        WorkerMessage msg,
        Dictionary<string, PtcBindingNamespace> bindingsByNs,
        StreamWriter stdin,
        SemaphoreSlim stdinLock,
        CancellationToken ct)
    {
        WorkerMessage reply;
        try
        {
            if (msg.Namespace is null || msg.Tool is null
                || !bindingsByNs.TryGetValue(msg.Namespace, out var ns)
                || !ns.Functions.TryGetValue(msg.Tool, out var fn))
            {
                reply = new WorkerMessage("call_err", Id: msg.Id, ToolName: msg.Tool ?? "", Error: $"Unknown tool '{msg.Tool}'.");
            }
            else
            {
                var args = msg.Args ?? JsonDocument.Parse("{}").RootElement.Clone();
                var value = await fn(args, ct).ConfigureAwait(false);
                reply = new WorkerMessage("call_ok", Id: msg.Id, Result: value);
            }
        }
        catch (Exception ex)
        {
            reply = new WorkerMessage("call_err", Id: msg.Id, ToolName: msg.Tool ?? "", Error: ex.Message);
        }

        var json = JsonSerializer.Serialize(reply, NodePtcWorkerJsonContext.Default.WorkerMessage);
        await stdinLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await stdin.WriteLineAsync(json).ConfigureAwait(false);
            await stdin.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // Worker already exited / closed stdin.
        }
        finally
        {
            stdinLock.Release();
        }
    }

    private static string BuildUserModuleSource(PtcRunSpec spec)
    {
        var nsParams = string.Join(", ", spec.Bindings.Select(b => b.Name));
        return $$"""
            export async function __dshRun({{nsParams}}) {
            {{spec.Program}}
            }
            """;
    }

    internal static string BuildHarnessSource(
        string userModulePath,
        IReadOnlyList<PtcBindingNamespace> bindings,
        bool disableNodeApi = false,
        string? rawProgram = null)
    {
        var fileUrl = new Uri(userModulePath).AbsoluteUri;
        var str = static (string s) => JsonSerializer.Serialize(s, NodePtcWorkerJsonContext.Default.String);
        var nsNames = string.Join(", ", bindings.Select(b => str(b.Name)));
        var passArgs = string.Join(", ", bindings.Select(b => $"namespaces[{str(b.Name)}]"));
        var nsParams = string.Join(", ", bindings.Select(b => b.Name));

        var execBlock = disableNodeApi
            ? $$"""
              const vm = await import('node:vm');
              const sandbox = Object.create(null);
              for (const key of [{{string.Join(", ", NodeApiPolicy.SafeTimerGlobals.Select(str))}}]) {
                sandbox[key] = globalThis[key];
              }
              sandbox.console = console;
              sandbox.ToolCallError = ToolCallError;
              const context = vm.createContext(sandbox);
              const wrapped = `(async ({{nsParams}}) => {\n${{{str(rawProgram ?? string.Empty)}}}\n})`;
              const script = new vm.Script(wrapped, {
                filename: 'program.js',
                importModuleDynamically: (specifier) => {
                  throw new Error(`Module loading (import) is disabled when disableNodeApi is enabled (${specifier}); use the supplied bindings instead.`);
                }
              });
              const fn = script.runInContext(context);
              const value = await fn({{passArgs}});
              writeFrame({ type: 'done', result: value === undefined ? undefined : value });
              """
            : $$"""
              const mod = await import({{str(fileUrl)}});
              const value = await mod.__dshRun({{passArgs}});
              writeFrame({ type: 'done', result: value === undefined ? undefined : value });
              """;

        return $$"""
            import readline from 'node:readline';
            import util from 'node:util';

            const writeFrame = (obj) => process.stdout.write(JSON.stringify(obj) + '\n');
            const formatArgs = (args) => args.map(a => typeof a === 'string' ? a : util.inspect(a, { depth: 6 })).join(' ');
            console.log = (...args) => writeFrame({ type: 'log', text: formatArgs(args) });
            console.info = console.log;
            console.warn = (...args) => writeFrame({ type: 'log', text: formatArgs(args) });
            console.error = (...args) => writeFrame({ type: 'log', text: formatArgs(args) });

            class ToolCallError extends Error {
              constructor(toolName, message) {
                super(message);
                this.name = 'ToolCallError';
                this.toolName = toolName;
              }
            }
            globalThis.ToolCallError = ToolCallError;

            let nextId = 0;
            const pending = new Map();
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              const slot = pending.get(msg.id);
              if (!slot) return;
              pending.delete(msg.id);
              if (msg.type === 'call_ok') slot.resolve(msg.result);
              else slot.reject(new ToolCallError(msg.toolName || '', msg.error || 'Tool call failed'));
            });

            const namespaces = {};
            for (const nsName of [{{nsNames}}]) {
              namespaces[nsName] = new Proxy(Object.create(null), {
                get(_target, prop) {
                  if (typeof prop !== 'string') return undefined;
                  return (args = {}) => new Promise((resolve, reject) => {
                    const id = String(++nextId);
                    pending.set(id, { resolve, reject });
                    writeFrame({ type: 'call', id, namespace: nsName, tool: prop, args });
                  });
                }
              });
            }

            try {
            {{execBlock}}
            } catch (err) {
              const message = err instanceof Error ? (err.stack || err.message) : String(err);
              writeFrame({ type: 'error', error: message });
            } finally {
              rl.close();
            }
            """;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var proc in _activeProcesses.Values)
            TryKillTree(proc);
        return ValueTask.CompletedTask;
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
