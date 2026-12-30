using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;

namespace Dsh.Subagent.External;

public enum SubprocessPromptMode
{
    Stdin,
    Argv
}

public sealed record SubprocessSubagentConfig(
    string ProviderName,
    string Command,
    IReadOnlyList<string>? Args = null,
    SubprocessPromptMode PromptMode = SubprocessPromptMode.Stdin,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlySet<string>? PassthroughEnv = null,
    bool SupportsStructuredOutput = false,
    int MaxOutputBytes = 1_048_576,
    int EofGraceMs = 3_000,
    int TermGraceMs = 2_000);

public sealed class SubprocessSubagentPlugin : IPlugin
{
    public string Name => "@dsh/subagent-subprocess";
    public IReadOnlyList<string> Inject => ["subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Get(SubagentKeys.Subagents).RegisterProvider(new SubprocessSubagentProvider(ParseConfig(config)));
        return ValueTask.CompletedTask;
    }

    private static SubprocessSubagentConfig ParseConfig(object? config)
    {
        if (config is SubprocessSubagentConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new SubagentException("Subprocess subagent plugin requires config with 'command'.", SubagentErrorCodes.InvalidRequest);

        var providerName = map.TryGetValue("providerName", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps) ? ps : "subprocess";
        var command = map.TryGetValue("command", out var c) && c is string cs && !string.IsNullOrWhiteSpace(cs)
            ? cs
            : throw new SubagentException("Subprocess subagent config requires non-empty 'command'.", SubagentErrorCodes.InvalidRequest);
        IReadOnlyList<string>? args = map.TryGetValue("args", out var rawArgs) && rawArgs is IEnumerable<object?> list
            ? list.Select(x => x?.ToString() ?? string.Empty).ToList()
            : null;
        var mode = map.TryGetValue("promptMode", out var pm)
            && string.Equals(pm?.ToString(), "argv", StringComparison.OrdinalIgnoreCase)
                ? SubprocessPromptMode.Argv
                : SubprocessPromptMode.Stdin;
        Dictionary<string, string>? env = null;
        if (map.TryGetValue("env", out var rawEnv) && rawEnv is IReadOnlyDictionary<string, object?> envMap)
            env = envMap.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        HashSet<string>? passthrough = null;
        if (map.TryGetValue("passthroughEnv", out var rawPass) && rawPass is IEnumerable<object?> passList)
            passthrough = new HashSet<string>(passList.Select(x => x?.ToString() ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        var supportsSchema = map.TryGetValue("supportsStructuredOutput", out var so) && Convert.ToBoolean(so);

        return new SubprocessSubagentConfig(providerName, command, args, mode, env, passthrough, supportsSchema);
    }
}

public sealed class SubprocessSubagentProvider(SubprocessSubagentConfig config) : ISubagentProvider
{
    public string Name => config.ProviderName;
    public SubagentCapabilities Capabilities =>
        SubagentCapabilities.Cwd |
        (config.SupportsStructuredOutput ? SubagentCapabilities.OutputSchema : SubagentCapabilities.None);
    public bool InheritsParentContext => false;
    public Func<ResolvedSubagentStartRequest, ValueTask<ISubagentRun>> Start => StartCoreAsync;

    private async ValueTask<ISubagentRun> StartCoreAsync(ResolvedSubagentStartRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();

        if (request.OutputSchema is { } schema)
            JsonSchemaValidator.AssertObjectJsonSchema(schema);

        var env = ProcessScrubber.BuildScrubbedEnvironment(config.Env, config.PassthroughEnv);
        var executable = ProcessScrubber.ResolveExecutable(config.Command, env);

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
        if (config.Args is not null)
            foreach (var arg in config.Args) psi.ArgumentList.Add(arg);
        if (config.PromptMode == SubprocessPromptMode.Argv)
            psi.ArgumentList.Add(request.Task);

        psi.Environment.Clear();
        foreach (var (k, v) in env) psi.Environment[k] = v;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new SubagentException($"Failed to spawn subprocess '{config.Command}'.", SubagentErrorCodes.InvalidRequest);

        try
        {
            if (config.PromptMode == SubprocessPromptMode.Stdin)
            {
                try
                {
                    await process.StandardInput.WriteAsync(request.Task.AsMemory(), request.CancellationToken).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(request.CancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // One-shot CLI may close stdin immediately without reading the prompt.
                }
            }
            try { process.StandardInput.Close(); } catch (IOException) { }
        }
        catch
        {
            try { await ExternalProcessTeardown.DisposeProcessAsync(process, config.EofGraceMs, config.TermGraceMs).ConfigureAwait(false); } catch { }
            process.Dispose();
            throw;
        }

        return new SubprocessSubagentRun(process, config, request.OutputSchema);
    }

    private sealed class SubprocessSubagentRun : ISubagentRun
    {
        private readonly Process _process;
        private readonly SubprocessSubagentConfig _config;
        private readonly JsonElement? _outputSchema;
        private readonly CancellationTokenSource _runCts = new();
        private readonly Task<SubagentResult> _resultTask;
        private int _interrupted;
        private int _disposed;

        public SubprocessSubagentRun(Process process, SubprocessSubagentConfig config, JsonElement? outputSchema)
        {
            _process = process;
            _config = config;
            _outputSchema = outputSchema;
            _resultTask = RunToCompletionAsync();
        }

        public Task<SubagentResult> Result => _resultTask;

        public void Interrupt()
        {
            if (Interlocked.Exchange(ref _interrupted, 1) != 0) return;
            try { _runCts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.Run(async () =>
            {
                try
                {
                    await ExternalProcessTeardown.DisposeProcessAsync(
                        _process, eofGraceMs: 0, termGraceMs: _config.TermGraceMs).ConfigureAwait(false);
                }
                catch { }
            });
        }

        private async Task<SubagentResult> RunToCompletionAsync()
        {
            var stdoutTask = ReadBoundedAsync(_process.StandardOutput, _config.MaxOutputBytes, _runCts.Token);
            var stderrTask = ReadBoundedAsync(_process.StandardError, SubagentConstants.MaxDiagnosticBytes * 2, _runCts.Token);

            try
            {
                await _process.WaitForExitAsync(_runCts.Token).ConfigureAwait(false);
                var stdout = (await stdoutTask.ConfigureAwait(false)).TrimEnd('\r', '\n');
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                IReadOnlyList<ContentBlock> output = stdout.Length > 0 ? [new TextBlock(stdout)] : [];

                if (_process.ExitCode != 0)
                {
                    var diag = string.IsNullOrWhiteSpace(stderr)
                        ? $"Subprocess exited with code {_process.ExitCode}."
                        : $"Subprocess exited with code {_process.ExitCode}: {stderr}";
                    return new SubagentResult(output, SubagentStopReasons.Error, Diagnostic: DiagnosticSanitizer.Sanitize(diag));
                }

                if (_outputSchema is { } schema)
                {
                    if (!TryParseObjectJson(stdout, out var structured, out var parseError))
                    {
                        return new SubagentResult(
                            output, SubagentStopReasons.Error,
                            Diagnostic: DiagnosticSanitizer.Sanitize($"Structured output validation failed: {parseError}"));
                    }

                    var violations = JsonSchemaValidator.ValidateValue(schema, structured, "output");
                    if (violations.Count > 0)
                    {
                        return new SubagentResult(
                            output, SubagentStopReasons.Error,
                            Diagnostic: DiagnosticSanitizer.Sanitize(
                                $"Structured output validation failed: {string.Join("; ", violations)}"));
                    }

                    return new SubagentResult(output, SubagentStopReasons.Completed, Structured: structured);
                }

                return new SubagentResult(output, SubagentStopReasons.Completed);
            }
            catch (OperationCanceledException)
            {
                return new SubagentResult([], SubagentStopReasons.Aborted, Diagnostic: "External subprocess subagent interrupted.");
            }
            catch (Exception ex)
            {
                return new SubagentResult([], SubagentStopReasons.Error, Diagnostic: DiagnosticSanitizer.Sanitize(ex.Message));
            }
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxBytes, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var buf = new char[4096];
            var totalBytes = 0;
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    var remaining = maxBytes - totalBytes;
                    if (remaining <= 0) continue; // Drain pipe without growing memory.
                    var chunk = new string(buf, 0, n);
                    var chunkBytes = Encoding.UTF8.GetByteCount(chunk);
                    if (chunkBytes <= remaining) { sb.Append(chunk); totalBytes += chunkBytes; }
                    else
                    {
                        var bytes = Encoding.UTF8.GetBytes(chunk);
                        sb.Append(Encoding.UTF8.GetString(bytes, 0, remaining));
                        totalBytes = maxBytes;
                    }
                }
            }
            catch (OperationCanceledException) { }
            return sb.ToString();
        }

        private static bool TryParseObjectJson(string raw, out JsonElement structured, out string error)
        {
            structured = default;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Child produced empty stdout.";
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"Expected JSON object root, got {doc.RootElement.ValueKind}.";
                    return false;
                }
                structured = doc.RootElement.Clone();
                return true;
            }
            catch (JsonException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _runCts.Cancel(); } catch (ObjectDisposedException) { }
            try
            {
                await ExternalProcessTeardown.DisposeProcessAsync(
                    _process, _config.EofGraceMs, _config.TermGraceMs).ConfigureAwait(false);
            }
            finally
            {
                _process.Dispose();
                _runCts.Dispose();
            }
        }
    }
}
