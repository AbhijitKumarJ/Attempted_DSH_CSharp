using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Sandbox.Policy;

public static class SandboxKeys
{
    public static readonly ServiceKey<ISandboxProvider> Sandbox = new("sandbox");
}

public static class SandboxPreparationErrorCodes
{
    public const string PreparationFailed = "SANDBOX_PREPARATION_FAILED";
    public const string InvalidTempRoot = "SANDBOX_INVALID_TEMP_ROOT";
}

public enum SandboxEnforcement
{
    Full,
    Partial
}

public sealed record RunnerFailureRule(
    IReadOnlyList<string> FatalSignatures,
    IReadOnlyList<int>? AllowedExitCodes = null,
    IReadOnlyList<string>? InformationalLines = null);

public sealed record ConfinedArgv(
    IReadOnlyList<string> Argv,
    SandboxEnforcement Enforcement,
    IReadOnlyList<string> DenialSignatures,
    IReadOnlyList<RunnerFailureRule> RunnerFailureRules,
    IReadOnlyDictionary<string, string>? EnvironmentOverrides = null);

public sealed record SandboxWrapContext(
    SandboxExecutionPolicy Policy,
    string? SessionId = null);

/// <summary>
/// Dependency-light capability seam: consumers depend only on Dsh.Sandbox.Policy, never on
/// platform-specific runners.
/// </summary>
public interface ISandboxProvider : IAsyncDisposable
{
    /// <summary>
    /// Wraps an exact argv (program + arguments) so it executes confined under policy.
    /// Fails closed with SANDBOX_UNAVAILABLE when no backend can enforce a confined mode.
    /// </summary>
    ValueTask<ConfinedArgv> ConfineAsync(
        IReadOnlyList<string> argv,
        SandboxWrapContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Release any session-scoped sandbox state (e.g. Windows private temp ACLs).</summary>
    ValueTask ReleaseSessionAsync(string sessionId) => ValueTask.CompletedTask;
}

public enum SandboxStderrClassification
{
    None,
    Denied,
    RunnerFailed
}

public sealed record SandboxOutcomeAssessment(
    SandboxStderrClassification Classification,
    string? FailureDetail = null);

public static class SandboxOutcomeClassifier
{
    public static string FormatEnforcement(SandboxEnforcement enforcement) =>
        enforcement == SandboxEnforcement.Full ? "full" : "partial";

    /// <summary>
    /// Evaluates runner-failure rules BEFORE denial signatures so a broken sandbox runner
    /// (which prevented the command from running) is never mistaken for a policy denial.
    /// </summary>
    public static SandboxOutcomeAssessment Assess(
        ConfinedArgv confined,
        int exitCode,
        string stderrText)
    {
        if (string.IsNullOrWhiteSpace(stderrText))
            return new SandboxOutcomeAssessment(SandboxStderrClassification.None);

        var lines = stderrText
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rule in confined.RunnerFailureRules)
        {
            if (rule.AllowedExitCodes is { Count: > 0 } codes && !codes.Contains(exitCode))
                continue;

            foreach (var line in lines)
            {
                if (rule.InformationalLines is { Count: > 0 } infos
                    && infos.Any(info => line.Contains(info, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (rule.FatalSignatures.Any(sig => line.Contains(sig, StringComparison.OrdinalIgnoreCase)))
                    return new SandboxOutcomeAssessment(SandboxStderrClassification.RunnerFailed, line);
            }
        }

        if (exitCode != 0)
        {
            foreach (var sig in confined.DenialSignatures)
            {
                if (stderrText.Contains(sig, StringComparison.OrdinalIgnoreCase))
                    return new SandboxOutcomeAssessment(SandboxStderrClassification.Denied);
            }
        }

        return new SandboxOutcomeAssessment(SandboxStderrClassification.None);
    }

    public static string BuildUnavailableMessage(SandboxMode mode, string? runnerDetail = null)
    {
        var baseMsg =
            $"sandbox mode \"{SandboxModeParser.Format(mode)}\" is requested but no sandbox backend is usable on this host; " +
            "refusing to run the command unconfined. Install bubblewrap or run a Landlock-enforcing kernel (Linux), " +
            "ensure sandbox-exec is usable (macOS), or ensure the ACL restricted-token runner can start (Windows) — " +
            "otherwise switch the consumer to danger-full-access.";

        return string.IsNullOrWhiteSpace(runnerDetail)
            ? baseMsg
            : $"{baseMsg} Runner failure: {runnerDetail}";
    }

    /// <summary>Deduplicated workspace + extra writable roots for POSIX backends.</summary>
    public static IReadOnlyList<string> DeriveWorkspaceWritableRoots(SandboxExecutionPolicy policy)
    {
        if (policy.Mode != SandboxMode.WorkspaceWrite)
            return [];

        var comparison = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparison);
        var roots = new List<string>();

        var workspace = CanonicalizeDirectory(policy.WorkspaceRoot, rejectSymlink: false);
        if (seen.Add(workspace)) roots.Add(workspace);

        foreach (var extra in policy.AdditionalWritableRoots)
        {
            var resolved = CanonicalizeDirectory(extra, rejectSymlink: true);
            if (seen.Add(resolved)) roots.Add(resolved);
        }

        return roots;
    }

    /// <summary>Workspace + extra roots + canonical platform temp areas.</summary>
    public static IReadOnlyList<string> DeriveAllWritableRoots(SandboxExecutionPolicy policy)
    {
        if (policy.Mode != SandboxMode.WorkspaceWrite)
            return [];

        var roots = new List<string>(DeriveWorkspaceWritableRoots(policy));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(roots, comparison);

        foreach (var candidate in GetPlatformTempCandidates())
        {
            if (Directory.Exists(candidate))
            {
                var canon = CanonicalizeDirectory(candidate, rejectSymlink: false);
                if (seen.Add(canon)) roots.Add(canon);
            }
        }

        return roots;
    }

    public static string CanonicalizeDirectory(string path, bool rejectSymlink)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new HarnessException("Writable root path cannot be empty.", SandboxErrorCodes.InvalidRoot);

        var full = Path.GetFullPath(path);
        var info = new DirectoryInfo(full);
        if (!info.Exists)
            throw new HarnessException($"Writable root '{full}' does not exist or is not a directory.", SandboxErrorCodes.InvalidRoot);

        if (rejectSymlink && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new HarnessException($"Additional writable root '{full}' must not be a symlink.", SandboxErrorCodes.InvalidRoot);

        var target = info.ResolveLinkTarget(returnFinalTarget: true);
        var resolved = target is not null ? Path.GetFullPath(target.FullName) : full;
        var trimmed = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (rejectSymlink && !string.Equals(
                trimmed,
                full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new HarnessException(
                $"Additional writable root '{full}' traverses a symlink (resolves to '{resolved}').",
                SandboxErrorCodes.InvalidRoot);
        }

        return trimmed.Length > 0 ? trimmed : Path.GetPathRoot(resolved) ?? resolved;
    }

    private static IEnumerable<string> GetPlatformTempCandidates()
    {
        yield return Path.GetTempPath();
        if (OperatingSystem.IsMacOS())
        {
            yield return "/tmp";
            yield return "/private/tmp";
            yield return "/var/folders";
            yield return "/private/var/folders";
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/tmp";
        }
    }
}
