using System.Diagnostics;
using System.Text;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;

namespace Dsh.Tool.ShellPersistent;

internal static class ConfinedShellRunner
{
    /// <summary>Builds the raw shell argv before sandbox wrapping.</summary>
    public static IReadOnlyList<string> BuildRawPersistentArgv(
        ShellKind kind,
        string? executableOverride = null)
    {
        var exe = !string.IsNullOrWhiteSpace(executableOverride)
            ? executableOverride
            : kind == ShellKind.Bash
                ? !OperatingSystem.IsWindows() && File.Exists("/bin/bash") ? "/bin/bash" : "bash"
                : OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";

        return kind == ShellKind.Bash
            ? [exe, "--norc", "--noprofile"]
            : [exe, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "-"];
    }

    /// <summary>Runs one isolated command (used for one-time sandbox_permissions escalations).</summary>
    public static async Task<ShellExecutionResult> RunEphemeralAsync(
        ShellKind kind,
        string command,
        string cwd,
        int timeoutMs,
        SandboxExecutionPolicy policy,
        ISandboxProvider? sandbox,
        string? sessionId,
        string? executableOverride,
        CancellationToken ct)
    {
        IReadOnlyList<string> rawArgv = kind == ShellKind.Bash
            ? [.. BuildRawPersistentArgv(kind, executableOverride).Take(3), "-c", command]
            : [.. BuildRawPersistentArgv(kind, executableOverride).Take(5), command];

        ConfinedArgv? confined = null;
        if (sandbox is not null && policy.Mode != SandboxMode.DangerFullAccess)
        {
            confined = await sandbox.ConfineAsync(
                rawArgv,
                new SandboxWrapContext(policy, sessionId),
                ct).ConfigureAwait(false);
        }
        else if (sandbox is null && policy.Mode != SandboxMode.DangerFullAccess)
        {
            throw new HarnessException(
                SandboxOutcomeClassifier.BuildUnavailableMessage(policy.Mode),
                SandboxErrorCodes.Unavailable);
        }

        var spawnArgv = confined?.Argv ?? rawArgv;
        var psi = new ProcessStartInfo
        {
            FileName = spawnArgv[0],
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Directory.GetCurrentDirectory(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        for (var i = 1; i < spawnArgv.Count; i++) psi.ArgumentList.Add(spawnArgv[i]);
        if (confined?.EnvironmentOverrides is { } envs)
        {
            foreach (var (k, v) in envs) psi.Environment[k] = v;
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{spawnArgv[0]}'.");

        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var reg = linkedCts.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        proc.StandardInput.Close();

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        var timedOut = timeoutCts.IsCancellationRequested;
        var exitCode = timedOut ? 124 : proc.ExitCode;

        var denied = false;
        if (confined is not null)
        {
            var assessment = SandboxOutcomeClassifier.Assess(confined, exitCode, stderr);
            if (assessment.Classification == SandboxStderrClassification.RunnerFailed)
            {
                throw new HarnessException(
                    SandboxOutcomeClassifier.BuildUnavailableMessage(policy.Mode, assessment.FailureDetail),
                    SandboxErrorCodes.Unavailable);
            }
            denied = assessment.Classification == SandboxStderrClassification.Denied;
        }

        return new ShellExecutionResult(
            ExitCode: exitCode,
            Stdout: stdout,
            Stderr: stderr,
            WorkingDirectory: cwd,
            TimedOut: timedOut,
            Truncated: false,
            SandboxMode: SandboxModeParser.Format(policy.Mode),
            SandboxDenied: denied,
            SandboxEnforcement: confined is null ? null : SandboxOutcomeClassifier.FormatEnforcement(confined.Enforcement));
    }
}
