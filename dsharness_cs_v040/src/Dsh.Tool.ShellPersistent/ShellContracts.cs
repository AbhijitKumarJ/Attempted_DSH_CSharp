using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Cordis.Net;

namespace Dsh.Tool.ShellPersistent;

public enum ShellKind
{
    Bash,
    Pwsh
}

public sealed record ShellPersistentConfig(
    int TimeoutMs = 300_000,
    int MaxOutputBytes = 256 * 1024,
    string? ShellExecutable = null);

public sealed record ShellExecutionResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    string WorkingDirectory,
    bool TimedOut = false,
    bool Truncated = false,
    string? SandboxMode = null,
    bool SandboxDenied = false,
    string? SandboxEnforcement = null);

public sealed record ShellCommandArgs(
    [property: Description("Shell command to execute in the session's persistent shell.")]
    string Command,
    [property: Description("Optional timeout override in milliseconds.")]
    int? TimeoutMs = null,
    [property: Description("Optional strictly-wider sandbox escalation target: 'workspace-write' or 'danger-full-access'.")]
    [property: JsonPropertyName("sandbox_permissions")]
    string? SandboxPermissions = null,
    [property: Description("Required non-empty justification when requesting wider sandbox_permissions.")]
    string? Justification = null);

public static class ShellKeys
{
    public static readonly ServiceKey<PersistentShellService> Shell = new("persistentShell");
}

public static class ShellPersistentConfigParser
{
    public static ShellPersistentConfig Parse(object? config)
    {
        if (config is ShellPersistentConfig typed)
        {
            Validate(typed);
            return typed with
            {
                ShellExecutable = string.IsNullOrWhiteSpace(typed.ShellExecutable)
                    ? null
                    : typed.ShellExecutable.Trim()
            };
        }

        if (config is null)
            return new ShellPersistentConfig();

        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new ArgumentException("ShellPersistentConfig or YAML config map is required.", nameof(config));

        var defaults = new ShellPersistentConfig();

        var timeoutMs = ReadInt(map, "timeoutMs") ?? defaults.TimeoutMs;
        var maxOutputBytes = ReadInt(map, "maxOutputBytes") ?? defaults.MaxOutputBytes;
        var shellExecutable = ReadNonEmptyString(map, "shellExecutable");

        var parsed = new ShellPersistentConfig(timeoutMs, maxOutputBytes, shellExecutable);
        Validate(parsed);
        return parsed;
    }

    private static void Validate(ShellPersistentConfig config)
    {
        if (config.TimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "TimeoutMs must be positive.");

        if (config.MaxOutputBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "MaxOutputBytes must be positive.");
    }

    private static int? ReadInt(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is not null
            ? Convert.ToInt32(raw, CultureInfo.InvariantCulture)
            : null;

    private static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;
}
