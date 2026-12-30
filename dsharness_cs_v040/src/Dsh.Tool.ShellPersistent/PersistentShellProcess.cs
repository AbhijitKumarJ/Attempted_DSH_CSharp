using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dsh.Sandbox.Policy;

namespace Dsh.Tool.ShellPersistent;

public sealed class PersistentShellProcess : IAsyncDisposable
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ShellKind _kind;
    private readonly ShellPersistentConfig _config;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TaskCompletionSource _allCallersExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _processLock = new();

    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _stdoutPump;
    private Task? _stderrPump;
    private StreamCapture? _stdoutCapture;
    private StreamCapture? _stderrCapture;
    private string _lastKnownCwd;
    private ConfinedArgv? _confinedArgv;
    private string? _confinementKey;
    private int _disposed;
    private int _activeCallers;

    public PersistentShellProcess(
        ShellKind kind,
        string initialWorkingDirectory,
        ShellPersistentConfig? config = null)
    {
        _kind = kind;
        _config = ShellPersistentConfigParser.Parse(config);
        _lastKnownCwd = ResolveExistingOrCurrentDirectory(initialWorkingDirectory);
    }

    /// <summary>
    /// Applies the confinement wrapper for a policy mode. Changing the key recycles the shell so a
    /// mid-session <c>sandbox/mode</c> change can never leave an unconfined process alive.
    /// </summary>
    public void ApplyConfinement(ConfinedArgv? confined, string? key)
    {
        if (string.Equals(key, _confinementKey, StringComparison.Ordinal))
            return;

        lock (_processLock)
        {
            ResetProcessSync();
            _confinedArgv = confined;
            _confinementKey = key;
        }
    }

    public ConfinedArgv? CurrentConfinement
    {
        get { lock (_processLock) return _confinedArgv; }
    }

    public async Task<ShellExecutionResult> ExecuteAsync(
        string command,
        string desiredWorkingDirectory,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command cannot be empty.", nameof(command));

        ct.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _activeCallers);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(PersistentShellProcess));

            var disposeToken = _disposeCts.Token;
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeToken);

            await _commandGate.WaitAsync(waitCts.Token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(PersistentShellProcess));

                var targetCwd = NormalizeDirectory(
                    string.IsNullOrWhiteSpace(desiredWorkingDirectory)
                        ? _lastKnownCwd
                        : desiredWorkingDirectory);

                var effectiveTimeoutMs = Math.Clamp(timeoutMs ?? _config.TimeoutMs, 1, int.MaxValue);
                var (proc, stdin, needsCd) = EnsureStarted(targetCwd);

                var nonce = Guid.NewGuid().ToString("N");
                var stdoutMarker = $"__DSH_DONE_{nonce}__:";
                var stderrMarker = $"__DSH_ERR_{nonce}__";

                var stdoutCapture = new StreamCapture(stdoutMarker, _config.MaxOutputBytes);
                var stderrCapture = new StreamCapture(stderrMarker, _config.MaxOutputBytes);

                lock (_processLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        throw new OperationCanceledException(disposeToken);

                    _stdoutCapture = stdoutCapture;
                    _stderrCapture = stderrCapture;
                }

                using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeToken, timeoutCts.Token);

                try
                {
                    var script = BuildFramedScript(_kind, command, needsCd ? targetCwd : null, stdoutMarker, stderrMarker);
                    try
                    {
                        await stdin.WriteAsync(script.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                        await stdin.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (IOException) when (proc.HasExited)
                    {
                        // Shell exited prematurely while writing stdin; fall through to EOF/exit handling.
                    }

                    var streamsDone = Task.WhenAll(stdoutCapture.CompletionTask, stderrCapture.CompletionTask);
                    var procExited = proc.WaitForExitAsync(linkedCts.Token);

                    await Task.WhenAny(streamsDone, procExited).WaitAsync(linkedCts.Token).ConfigureAwait(false);

                    if (streamsDone.IsCompleted)
                    {
                        await streamsDone.ConfigureAwait(false);
                    }
                    else
                    {
                        // Process exited before both sentinels arrived (e.g., `exit N` or syntax error).
                        // Allow a brief drain window for buffered pipe output to flush through pumps.
                        try
                        {
                            await streamsDone.WaitAsync(TimeSpan.FromMilliseconds(250), linkedCts.Token).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                        }
                    }

                    var truncated = stdoutCapture.Truncated || stderrCapture.Truncated;

                    if (stdoutCapture.TryGetSentinelPayload(out var payload))
                    {
                        var (exitCode, reportedCwd) = ParseStdoutSentinelPayload(payload);
                        if (!string.IsNullOrWhiteSpace(reportedCwd))
                            _lastKnownCwd = NormalizeDirectory(reportedCwd);

                        if (proc.HasExited)
                            await ResetProcessAsync().ConfigureAwait(false);

                        return new ShellExecutionResult(
                            ExitCode: exitCode,
                            Stdout: stdoutCapture.GetText(),
                            Stderr: stderrCapture.GetText(),
                            WorkingDirectory: _lastKnownCwd,
                            TimedOut: false,
                            Truncated: truncated);
                    }

                    // Premature EOF / shell exit without sentinel.
                    if (!proc.HasExited)
                        await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);

                    var processExitCode = proc.ExitCode;
                    var finalCwd = _lastKnownCwd;
                    await ResetProcessAsync().ConfigureAwait(false);

                    return new ShellExecutionResult(
                        ExitCode: processExitCode,
                        Stdout: stdoutCapture.GetText(),
                        Stderr: stderrCapture.GetText(),
                        WorkingDirectory: finalCwd,
                        TimedOut: false,
                        Truncated: truncated);
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested && !disposeToken.IsCancellationRequested)
                {
                    await ResetProcessAsync().ConfigureAwait(false);
                    return new ShellExecutionResult(
                        ExitCode: -1,
                        Stdout: stdoutCapture.GetText(),
                        Stderr: stderrCapture.GetText(),
                        WorkingDirectory: _lastKnownCwd,
                        TimedOut: true,
                        Truncated: stdoutCapture.Truncated || stderrCapture.Truncated);
                }
                catch (ObjectDisposedException) when (disposeToken.IsCancellationRequested)
                {
                    await ResetProcessAsync().ConfigureAwait(false);
                    throw new OperationCanceledException(disposeToken);
                }
                catch (OperationCanceledException)
                {
                    await ResetProcessAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    lock (_processLock)
                    {
                        if (ReferenceEquals(_stdoutCapture, stdoutCapture))
                            _stdoutCapture = null;
                        if (ReferenceEquals(_stderrCapture, stderrCapture))
                            _stderrCapture = null;
                    }
                }
            }
            finally
            {
                _commandGate.Release();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeCallers) == 0 && Volatile.Read(ref _disposed) != 0)
                _allCallersExited.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _disposeCts.Cancel(); } catch { }

        await ResetProcessAsync().ConfigureAwait(false);

        if (Volatile.Read(ref _activeCallers) > 0)
            await _allCallersExited.Task.ConfigureAwait(false);

        await ResetProcessAsync().ConfigureAwait(false);
        _commandGate.Dispose();
        _disposeCts.Dispose();
    }

    private (Process Process, StreamWriter Stdin, bool NeedsCd) EnsureStarted(string desiredWorkingDirectory)
    {
        lock (_processLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_process is { HasExited: false } existing && _stdin is not null)
            {
                var needsCd = !string.Equals(_lastKnownCwd, desiredWorkingDirectory, PathComparison);
                return (existing, _stdin, needsCd);
            }
        }

        // Clean up any dead process outside the lock before starting a fresh one.
        ResetProcessSync();

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var startCwd = ResolveExistingOrCurrentDirectory(desiredWorkingDirectory);
        var psi = CreateStartInfo(_kind, _config.ShellExecutable, startCwd, _confinedArgv);

        Process proc;
        try
        {
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start {_kind} shell executable '{psi.FileName}'.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            throw new InvalidOperationException(
                $"Failed to start {_kind} shell executable '{psi.FileName}': {ex.Message}", ex);
        }

        var stdin = new StreamWriter(proc.StandardInput.BaseStream, Utf8NoBom) { AutoFlush = true };

        lock (_processLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                KillAndDisposeHandles(proc, stdin);
                throw new ObjectDisposedException(nameof(PersistentShellProcess));
            }

            _process = proc;
            _stdin = stdin;
            _lastKnownCwd = startCwd;
            _stdoutPump = PumpStreamAsync(proc, proc.StandardOutput, isStderr: false);
            _stderrPump = PumpStreamAsync(proc, proc.StandardError, isStderr: true);
        }

        var initialNeedsCd = !string.Equals(startCwd, desiredWorkingDirectory, PathComparison);
        return (proc, stdin, initialNeedsCd);
    }

    private static ProcessStartInfo CreateStartInfo(
        ShellKind kind,
        string? executableOverride,
        string workingDirectory,
        ConfinedArgv? confined)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var argv = confined?.Argv ?? ConfinedShellRunner.BuildRawPersistentArgv(kind, executableOverride);
        psi.FileName = argv[0];
        for (var i = 1; i < argv.Count; i++) psi.ArgumentList.Add(argv[i]);
        if (confined?.EnvironmentOverrides is { } overrides)
        {
            foreach (var (key, value) in overrides) psi.Environment[key] = value;
        }

        if (kind == ShellKind.Bash)
        {
            psi.Environment["TERM"] = "dumb";
            psi.Environment["PAGER"] = "cat";
            psi.Environment["GIT_PAGER"] = "cat";
            psi.Environment["PS1"] = string.Empty;
            psi.Environment["PS2"] = string.Empty;
        }
        else
        {
            psi.Environment["NO_COLOR"] = "1";
        }

        return psi;
    }

    private static string BuildFramedScript(
        ShellKind kind,
        string command,
        string? cdTarget,
        string stdoutMarker,
        string stderrMarker)
    {
        var normalizedCommand = command.Replace("\r\n", "\n", StringComparison.Ordinal);
        var sb = new StringBuilder(normalizedCommand.Length + 256);

        if (kind == ShellKind.Bash)
        {
            if (cdTarget is not null)
                sb.Append("if cd -- '").Append(cdTarget.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'; then\n");

            sb.Append(normalizedCommand);
            if (!normalizedCommand.EndsWith('\n'))
                sb.Append('\n');
            sb.Append("__dsh_ec=$?\n");

            if (cdTarget is not null)
                sb.Append("else\n__dsh_ec=$?\nfi\n");

            sb.Append("printf '").Append(stdoutMarker).Append("%d:%s\\n' \"$__dsh_ec\" \"$(pwd -P 2>/dev/null || pwd)\"\n");
            sb.Append("printf '").Append(stderrMarker).Append("\\n' >&2\n");
            return sb.ToString();
        }

        if (cdTarget is not null)
        {
            sb.Append("Set-Location -LiteralPath '").Append(cdTarget.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
            sb.Append("if ($?) {\n");
        }

        sb.Append("$global:LASTEXITCODE = 0\n");
        sb.Append("$true | Out-Null\n");
        sb.Append(normalizedCommand);
        if (!normalizedCommand.EndsWith('\n'))
            sb.Append('\n');
        sb.Append("$__dsh_ok = $?\n");
        sb.Append("$__dsh_ec = if ($null -ne $global:LASTEXITCODE -and $global:LASTEXITCODE -ne 0) { [int]$global:LASTEXITCODE } elseif ($__dsh_ok) { 0 } else { 1 }\n");

        if (cdTarget is not null)
            sb.Append("} else {\n$__dsh_ec = 1\n}\n");
        sb.Append("$__dsh_pwd = (Get-Location).ProviderPath\n");
        sb.Append("[Console]::Out.WriteLine((\"").Append(stdoutMarker).Append("{0}:{1}\" -f $__dsh_ec, $__dsh_pwd))\n");
        sb.Append("[Console]::Out.Flush()\n");
        sb.Append("[Console]::Error.WriteLine(\"").Append(stderrMarker).Append("\")\n");
        sb.Append("[Console]::Error.Flush()\n");
        return sb.ToString();
    }

    private async Task PumpStreamAsync(Process ownerProcess, StreamReader reader, bool isStderr)
    {
        const int MaxPendingWithoutNewline = 32 * 1024;
        const int TailGuardChars = 4096;

        var buffer = new char[4096];
        var pending = new StringBuilder();

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                {
                    if (pending.Length > 0)
                    {
                        DispatchChunk(ownerProcess, isStderr, pending.ToString());
                        pending.Clear();
                    }

                    DispatchEof(ownerProcess, isStderr);
                    break;
                }

                pending.Append(buffer, 0, read);

                var consumed = 0;
                for (var i = 0; i < pending.Length; i++)
                {
                    if (pending[i] == '\n')
                    {
                        var lineLen = i - consumed + 1;
                        var line = pending.ToString(consumed, lineLen);
                        consumed = i + 1;
                        DispatchChunk(ownerProcess, isStderr, line);
                    }
                }

                if (consumed > 0)
                    pending.Remove(0, consumed);

                if (pending.Length > MaxPendingWithoutNewline)
                {
                    var flushLen = pending.Length - TailGuardChars;
                    var markerPrefixIdx = FindLastMarkerPrefix(pending, flushLen);
                    if (markerPrefixIdx >= 0 && markerPrefixIdx < flushLen)
                        flushLen = markerPrefixIdx;

                    if (flushLen > 0)
                    {
                        var chunk = pending.ToString(0, flushLen);
                        pending.Remove(0, flushLen);
                        DispatchChunk(ownerProcess, isStderr, chunk);
                    }
                }
            }
        }
        catch
        {
            DispatchEof(ownerProcess, isStderr);
        }
    }

    private static int FindLastMarkerPrefix(StringBuilder sb, int maxSearchEnd)
    {
        const string prefix = "__DSH_";
        var searchLimit = Math.Min(sb.Length, maxSearchEnd + prefix.Length);
        for (var i = searchLimit - prefix.Length; i >= Math.Max(0, maxSearchEnd - 128); i--)
        {
            var matched = true;
            for (var j = 0; j < prefix.Length; j++)
            {
                if (sb[i + j] != prefix[j])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return i;
        }

        return -1;
    }

    private void DispatchChunk(Process ownerProcess, bool isStderr, string chunk)
    {
        StreamCapture? capture;
        lock (_processLock)
        {
            if (!ReferenceEquals(_process, ownerProcess))
                return;

            capture = isStderr ? _stderrCapture : _stdoutCapture;
        }

        capture?.Feed(chunk);
    }

    private void DispatchEof(Process ownerProcess, bool isStderr)
    {
        StreamCapture? capture;
        lock (_processLock)
        {
            if (!ReferenceEquals(_process, ownerProcess))
                return;

            capture = isStderr ? _stderrCapture : _stdoutCapture;
        }

        capture?.SignalEof();
    }

    private static (int ExitCode, string WorkingDirectory) ParseStdoutSentinelPayload(string payload)
    {
        var trimmed = payload.TrimEnd('\r', '\n');
        var colonIdx = trimmed.IndexOf(':');
        if (colonIdx < 0)
            return (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ecOnly) ? ecOnly : 0, string.Empty);

        var codeSpan = trimmed[..colonIdx];
        var cwd = trimmed[(colonIdx + 1)..];
        var exitCode = int.TryParse(codeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ec) ? ec : 0;
        return (exitCode, cwd);
    }

    private async Task ResetProcessAsync()
    {
        var (proc, stdin, stdoutPump, stderrPump) = DetachProcessHandles();
        KillAndDisposeHandles(proc, stdin);

        await AwaitPumpSafeAsync(stdoutPump).ConfigureAwait(false);
        await AwaitPumpSafeAsync(stderrPump).ConfigureAwait(false);
    }

    private void ResetProcessSync()
    {
        var (proc, stdin, _, _) = DetachProcessHandles();
        KillAndDisposeHandles(proc, stdin);
    }

    private (Process? Proc, StreamWriter? Stdin, Task? StdoutPump, Task? StderrPump) DetachProcessHandles()
    {
        lock (_processLock)
        {
            var tuple = (_process, _stdin, _stdoutPump, _stderrPump);
            _process = null;
            _stdin = null;
            _stdoutPump = null;
            _stderrPump = null;
            return tuple;
        }
    }

    private static void KillAndDisposeHandles(Process? proc, StreamWriter? stdin)
    {
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            try
            {
                proc.WaitForExit(1000);
            }
            catch
            {
            }
        }

        try { stdin?.Dispose(); } catch { }
        try { proc?.Dispose(); } catch { }
    }

    private static async Task AwaitPumpSafeAsync(Task? pump)
    {
        if (pump is null)
            return;

        try
        {
            await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string ResolveExistingOrCurrentDirectory(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var normalized = NormalizeDirectory(path);
                if (Directory.Exists(normalized))
                    return normalized;
            }
            catch
            {
            }
        }

        return NormalizeDirectory(Environment.CurrentDirectory);
    }

    internal static string NormalizeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.TrimEndingDirectorySeparator(full);
    }

    private sealed class StreamCapture(string sentinelMarker, int maxOutputBytes)
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _output = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _bytesUsed;
        private bool _truncated;
        private bool _completed;
        private string? _sentinelPayload;

        public Task CompletionTask => _completion.Task;

        public bool Truncated
        {
            get
            {
                lock (_gate) { return _truncated; }
            }
        }

        public bool TryGetSentinelPayload(out string payload)
        {
            lock (_gate)
            {
                if (_sentinelPayload is not null)
                {
                    payload = _sentinelPayload;
                    return true;
                }

                payload = string.Empty;
                return false;
            }
        }

        public string GetText()
        {
            lock (_gate) { return _output.ToString(); }
        }

        public void Feed(string chunk)
        {
            var completedNow = false;
            lock (_gate)
            {
                if (_completed)
                    return;

                var markerIdx = chunk.IndexOf(sentinelMarker, StringComparison.Ordinal);
                if (markerIdx >= 0)
                {
                    if (markerIdx > 0)
                        AppendBoundedLocked(chunk.AsSpan(0, markerIdx));

                    _sentinelPayload = chunk[(markerIdx + sentinelMarker.Length)..];
                    _completed = true;
                    completedNow = true;
                }
                else
                {
                    AppendBoundedLocked(chunk.AsSpan());
                }
            }

            if (completedNow)
                _completion.TrySetResult();
        }

        public void SignalEof()
        {
            lock (_gate)
            {
                if (_completed)
                    return;

                _completed = true;
            }

            _completion.TrySetResult();
        }

        private void AppendBoundedLocked(ReadOnlySpan<char> span)
        {
            if (span.IsEmpty)
                return;

            if (_bytesUsed >= maxOutputBytes)
            {
                _truncated = true;
                return;
            }

            var spanByteCount = Encoding.UTF8.GetByteCount(span);
            if (_bytesUsed + spanByteCount <= maxOutputBytes)
            {
                _output.Append(span);
                _bytesUsed += spanByteCount;
                return;
            }

            var remainingBytes = maxOutputBytes - _bytesUsed;
            var takeChars = FindMaxPrefixCharsForUtf8Bytes(span, remainingBytes);
            if (takeChars > 0)
            {
                _output.Append(span[..takeChars]);
                _bytesUsed += Encoding.UTF8.GetByteCount(span[..takeChars]);
            }

            _truncated = true;
        }

        private static int FindMaxPrefixCharsForUtf8Bytes(ReadOnlySpan<char> span, int maxBytes)
        {
            var lo = 0;
            var hi = span.Length;
            while (lo < hi)
            {
                var mid = lo + (hi - lo + 1) / 2;
                if (Encoding.UTF8.GetByteCount(span[..mid]) <= maxBytes)
                    lo = mid;
                else
                    hi = mid - 1;
            }

            // Avoid splitting a UTF-16 surrogate pair at the boundary.
            if (lo > 0 && lo < span.Length && char.IsHighSurrogate(span[lo - 1]) && char.IsLowSurrogate(span[lo]))
                lo--;

            return lo;
        }
    }
}
