using System.Collections;
using Dsh.Subagent.Core;

namespace Dsh.Subagent.External;

public static class ProcessScrubber
{
    private static readonly string[] SensitiveSuffixes =
    [
        "_API_KEY", "_SECRET", "_TOKEN", "_PASSWORD", "_CREDENTIAL", "_CREDENTIALS", "_PRIVATE_KEY"
    ];

    private static readonly HashSet<string> SensitiveExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DEEPSEEK_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY",
        "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "GITHUB_TOKEN", "GH_TOKEN"
    };

    /// <summary>Builds a scrubbed environment, removing DSH_* and credential-like keys.</summary>
    public static Dictionary<string, string> BuildScrubbedEnvironment(
        IReadOnlyDictionary<string, string>? overrides = null,
        IReadOnlySet<string>? passthroughEnv = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(comparer);

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key || entry.Value is not string value)
                continue;
            if (key.StartsWith("DSH_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (passthroughEnv is null || !passthroughEnv.Contains(key))
            {
                if (IsSensitiveKey(key)) continue;
            }
            env[key] = value;
        }

        if (overrides is not null)
            foreach (var (k, v) in overrides) env[k] = v;

        return env;
    }

    /// <summary>Resolves an executable: absolute paths verified, bare names via PATH, separators rejected.</summary>
    public static string ResolveExecutable(string command, IReadOnlyDictionary<string, string> env)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new SubagentException("Executable command must be non-empty.", SubagentErrorCodes.InvalidRequest);

        var hasSeparator = command.Contains(Path.DirectorySeparatorChar)
            || command.Contains(Path.AltDirectorySeparatorChar);

        if (Path.IsPathRooted(command))
        {
            if (!File.Exists(command))
                throw new SubagentException($"Executable not found at '{command}'.", SubagentErrorCodes.InvalidRequest);
            return Path.GetFullPath(command);
        }

        if (hasSeparator)
        {
            throw new SubagentException(
                $"Relative executable paths containing separators ('{command}') are not allowed; use an absolute path or bare PATH name.",
                SubagentErrorCodes.InvalidRequest);
        }

        var pathValue = env.TryGetValue("PATH", out var p)
            ? p
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];

        foreach (var dir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                var fileName = OperatingSystem.IsWindows() && !command.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                    ? command + ext
                    : command;
                var candidate = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }

        throw new SubagentException($"Executable '{command}' was not found on PATH.", SubagentErrorCodes.InvalidRequest);
    }

    private static bool IsSensitiveKey(string key)
    {
        if (SensitiveExactNames.Contains(key)) return true;
        foreach (var suffix in SensitiveSuffixes)
        {
            if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
