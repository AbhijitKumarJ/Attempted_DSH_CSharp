using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;

namespace Dsh.Sandbox.Local;

public enum LocalRunnerKind
{
    Bwrap,
    Landlock,
    Seatbelt,
    WindowsAcl
}

public sealed record LocalSandboxConfig(
    IReadOnlyList<string>? RunnerCommand = null,
    IReadOnlyList<string>? RunnerFailureSignatures = null,
    int ProbeTimeoutMs = 5_000,
    string? LandlockLauncherPath = null,
    string? SeatbeltExecutable = null,
    IReadOnlyList<string>? WindowsAclRunnerPrefix = null);

/// <summary>Test seams: platform/chain overrides and replaceable backend probes.</summary>
public sealed record LocalSandboxInternals(
    string? PlatformOverride = null,
    IReadOnlyList<LocalRunnerKind>? ChainOverride = null,
    Func<bool>? ProbeBwrap = null,
    Func<string, SandboxEnforcement?>? ProbeLandlock = null,
    Func<string, bool>? ProbeSeatbelt = null,
    Func<bool>? ProbeWindowsAcl = null);

public sealed class LocalSandboxPlugin : IPlugin
{
    public string Name => "@dsh/sandbox-local";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var provider = new LocalSandboxProvider(cfg);
        ctx.Provide(SandboxKeys.Sandbox, provider);

        ctx.On<Session>(
            SessionKeys.Disposed,
            session => _ = provider.ReleaseSessionAsync(session.Id),
            new EventOptions(Global: true));

        ctx.Effect(async () => await provider.DisposeAsync().ConfigureAwait(false), "dispose-local-sandbox");
        return ValueTask.CompletedTask;
    }

    private static LocalSandboxConfig ParseConfig(object? config)
    {
        if (config is LocalSandboxConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new LocalSandboxConfig();

        List<string>? cmd = null;
        if (map.TryGetValue("runnerCommand", out var rc) && rc is IEnumerable<object?> rcList)
            cmd = rcList.OfType<string>().Where(s => !string.IsNullOrEmpty(s)).ToList();

        List<string>? sigs = null;
        if (map.TryGetValue("runnerFailureSignatures", out var rfs) && rfs is IEnumerable<object?> rfsList)
            sigs = rfsList.OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).ToList();

        var timeout = map.TryGetValue("probeTimeoutMs", out var pt) && pt is not null
            ? Convert.ToInt32(pt)
            : 5_000;

        return new LocalSandboxConfig(
            RunnerCommand: cmd is { Count: > 0 } ? cmd : null,
            RunnerFailureSignatures: sigs is { Count: > 0 } ? sigs : null,
            ProbeTimeoutMs: timeout);
    }
}

public sealed class LocalSandboxProvider : ISandboxProvider
{
    private sealed record SelectedRunner(LocalRunnerKind Kind, SandboxEnforcement Enforcement);
    private sealed record WindowsTempLease(string TempDir, string TempSid);

    private static readonly IReadOnlyList<string> BwrapDenials = ["read-only file system"];
    private static readonly IReadOnlyList<string> LandlockDenials = ["permission denied"];
    private static readonly IReadOnlyList<string> SeatbeltDenials = ["operation not permitted"];
    private static readonly IReadOnlyList<string> WindowsAclDenials =
        ["access is denied", "access to the path", "permission denied", "operation not permitted"];
    private static readonly IReadOnlyList<string> CustomRunnerDenials =
        ["read-only file system", "permission denied"];

    private readonly LocalSandboxConfig _config;
    private readonly LocalSandboxInternals _internals;
    private readonly Lock _selectLock = new();
    private readonly ConcurrentDictionary<string, string> _grantedWorkspaceSids = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string SessionId, string Workspace), WindowsTempLease> _sessionTemps = new();

    private bool _selectionResolved;
    private SelectedRunner? _selected;

    public LocalSandboxProvider(LocalSandboxConfig? config = null, LocalSandboxInternals? internals = null)
    {
        _config = config ?? new LocalSandboxConfig();
        _internals = internals ?? new LocalSandboxInternals();

        if (_config.ProbeTimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "probeTimeoutMs must be a positive integer.");

        var hasCustomCmd = _config.RunnerCommand is { Count: > 0 };
        var hasCustomSigs = _config.RunnerFailureSignatures is { Count: > 0 };
        if (hasCustomCmd && !hasCustomSigs)
            throw new ArgumentException("runnerFailureSignatures is required and must be non-empty when runnerCommand is configured.");
        if (!hasCustomCmd && hasCustomSigs)
            throw new ArgumentException("runnerFailureSignatures cannot be configured without runnerCommand.");
    }

    public ValueTask<ConfinedArgv> ConfineAsync(
        IReadOnlyList<string> argv,
        SandboxWrapContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (argv.Count == 0)
            throw new ArgumentException("argv must contain at least one element.", nameof(argv));

        var policy = context.Policy;
        if (policy.Mode == SandboxMode.DangerFullAccess)
        {
            return ValueTask.FromResult(new ConfinedArgv(
                Argv: [.. argv],
                Enforcement: SandboxEnforcement.Full,
                DenialSignatures: [],
                RunnerFailureRules: []));
        }

        if (_config.RunnerCommand is { Count: > 0 } customCmd)
        {
            var wrapped = new List<string>(customCmd);
            wrapped.AddRange(SandboxProfiles.BuildBwrapArgs(policy));
            wrapped.Add("--");
            wrapped.AddRange(argv);

            return ValueTask.FromResult(new ConfinedArgv(
                Argv: wrapped,
                Enforcement: SandboxEnforcement.Full,
                DenialSignatures: CustomRunnerDenials,
                RunnerFailureRules: [new RunnerFailureRule(_config.RunnerFailureSignatures!)]));
        }

        var runner = ResolveRunner();
        if (runner is null)
        {
            throw new HarnessException(
                SandboxOutcomeClassifier.BuildUnavailableMessage(policy.Mode),
                SandboxErrorCodes.Unavailable);
        }

        return ValueTask.FromResult(BuildConfinedArgv(runner, argv, context));
    }

    private SelectedRunner? ResolveRunner()
    {
        lock (_selectLock)
        {
            if (_selectionResolved) return _selected;
            _selectionResolved = true;

            var chain = _internals.ChainOverride ?? GetPlatformChain();
            if (chain.Count == 0)
            {
                _selected = null;
                return null;
            }

            if (chain.Count == 1)
            {
                var sole = chain[0];
                _selected = new SelectedRunner(
                    sole,
                    sole == LocalRunnerKind.WindowsAcl ? SandboxEnforcement.Partial : SandboxEnforcement.Full);
                return _selected;
            }

            foreach (var candidate in chain)
            {
                var verdict = ProbeCandidate(candidate);
                if (verdict is { } enforcement)
                {
                    _selected = new SelectedRunner(candidate, enforcement);
                    return _selected;
                }
            }

            _selected = null;
            return null;
        }
    }

    private IReadOnlyList<LocalRunnerKind> GetPlatformChain()
    {
        var plat = _internals.PlatformOverride ?? (
            OperatingSystem.IsLinux() ? "linux" :
            OperatingSystem.IsMacOS() ? "darwin" :
            OperatingSystem.IsWindows() ? "win32" :
            "other");

        return plat switch
        {
            "linux" => [LocalRunnerKind.Bwrap, LocalRunnerKind.Landlock],
            "darwin" => [LocalRunnerKind.Seatbelt],
            "win32" => [LocalRunnerKind.WindowsAcl],
            _ => []
        };
    }

    private SandboxEnforcement? ProbeCandidate(LocalRunnerKind kind) => kind switch
    {
        LocalRunnerKind.Bwrap => (_internals.ProbeBwrap ?? DefaultProbeBwrap)() ? SandboxEnforcement.Full : null,
        LocalRunnerKind.Landlock => (_internals.ProbeLandlock ?? DefaultProbeLandlock)(LandlockLauncher()),
        LocalRunnerKind.Seatbelt => (_internals.ProbeSeatbelt ?? DefaultProbeSeatbelt)(SeatbeltExec()) ? SandboxEnforcement.Full : null,
        LocalRunnerKind.WindowsAcl => (_internals.ProbeWindowsAcl ?? DefaultProbeWindowsAcl)() ? SandboxEnforcement.Partial : null,
        _ => null
    };

    private ConfinedArgv BuildConfinedArgv(
        SelectedRunner runner,
        IReadOnlyList<string> argv,
        SandboxWrapContext context)
    {
        var policy = context.Policy;
        var wrapped = new List<string>();
        Dictionary<string, string>? envOverrides = null;

        switch (runner.Kind)
        {
            case LocalRunnerKind.Bwrap:
                wrapped.Add("bwrap");
                wrapped.AddRange(SandboxProfiles.BuildBwrapArgs(policy));
                wrapped.Add("--");
                wrapped.AddRange(argv);
                return new ConfinedArgv(
                    wrapped,
                    runner.Enforcement,
                    BwrapDenials,
                    [new RunnerFailureRule(["bwrap: "])]);

            case LocalRunnerKind.Landlock:
                wrapped.Add(LandlockLauncher());
                wrapped.AddRange(SandboxProfiles.BuildLandlockArgs(policy));
                wrapped.Add("--");
                wrapped.AddRange(argv);
                return new ConfinedArgv(
                    wrapped,
                    runner.Enforcement,
                    LandlockDenials,
                    [new RunnerFailureRule(
                        FatalSignatures: ["landlock-run: "],
                        AllowedExitCodes: [SandboxProfiles.LandlockFailureExitCode],
                        InformationalLines: ["landlock-run: partial enforcement (older Landlock ABI)"])]);

            case LocalRunnerKind.Seatbelt:
                wrapped.Add(SeatbeltExec());
                wrapped.AddRange(SandboxProfiles.BuildSeatbeltArgs(policy));
                wrapped.Add("--");
                wrapped.AddRange(argv);
                return new ConfinedArgv(
                    wrapped,
                    runner.Enforcement,
                    SeatbeltDenials,
                    [new RunnerFailureRule(["sandbox-exec: "])]);

            case LocalRunnerKind.WindowsAcl:
            {
                var (prefix, tempDir, workspaceSid, tempSid) = PrepareWindowsAcl(policy, context.SessionId);
                wrapped.AddRange(prefix);
                wrapped.Add("--workspace");
                wrapped.Add(policy.WorkspaceRoot);
                wrapped.Add("--temp");
                wrapped.Add(tempDir);
                wrapped.Add("--mode");
                wrapped.Add(SandboxModeParser.Format(policy.Mode));

                if (policy.Mode == SandboxMode.WorkspaceWrite)
                {
                    if (workspaceSid is not null) { wrapped.Add("--write-sid"); wrapped.Add(workspaceSid); }
                    if (tempSid is not null) { wrapped.Add("--temp-sid"); wrapped.Add(tempSid); }
                    envOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["TEMP"] = tempDir,
                        ["TMP"] = tempDir
                    };
                }

                wrapped.Add("--");
                wrapped.AddRange(argv);

                return new ConfinedArgv(
                    wrapped,
                    SandboxEnforcement.Partial,
                    WindowsAclDenials,
                    [new RunnerFailureRule(
                        FatalSignatures: ["windows-acl-run: "],
                        AllowedExitCodes: [SandboxProfiles.WindowsAclFailureExitCode])],
                    envOverrides);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(runner));
        }
    }

    private (IReadOnlyList<string> Prefix, string TempDir, string? WorkspaceSid, string? TempSid) PrepareWindowsAcl(
        SandboxExecutionPolicy policy,
        string? sessionId)
    {
        var prefix = _config.WindowsAclRunnerPrefix is { Count: > 0 } p
            ? p
            : [Environment.ProcessPath ?? "dsh.exe", WindowsAclTrampoline.Flag];

        var hostTemp = Path.GetTempPath();
        if (WindowsAclSidHelper.IsPathInside(hostTemp, policy.WorkspaceRoot))
        {
            throw new HarnessException(
                $"Host temp root '{hostTemp}' lies inside workspace '{policy.WorkspaceRoot}'.",
                SandboxPreparationErrorCodes.InvalidTempRoot);
        }

        if (policy.Mode == SandboxMode.ReadOnly)
            return (prefix, hostTemp, null, null);

        var canonWorkspace = Path.GetFullPath(policy.WorkspaceRoot);
        var workspaceSid = _grantedWorkspaceSids.GetOrAdd(canonWorkspace, ws =>
        {
            var sid = WindowsAclSidHelper.DerivePathSid(ws, "dsh-workspace");
            if (OperatingSystem.IsWindows())
                WindowsAclSidHelper.EnsureDirectoryGrant(ws, sid);
            return sid;
        });

        var sessionKey = sessionId ?? "__ephemeral__";
        var lease = _sessionTemps.GetOrAdd((sessionKey, canonWorkspace), _ =>
        {
            var privateTemp = Path.Combine(hostTemp, $"dsh-sandbox-{Guid.NewGuid():N}");
            Directory.CreateDirectory(privateTemp);
            var tempSid = WindowsAclSidHelper.DerivePathSid(privateTemp, "dsh-temp");
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    WindowsAclSidHelper.EnsureDirectoryGrant(privateTemp, tempSid);
                }
                catch
                {
                    try { Directory.Delete(privateTemp, recursive: true); } catch { }
                    throw;
                }
            }
            return new WindowsTempLease(privateTemp, tempSid);
        });

        return (prefix, lease.TempDir, workspaceSid, lease.TempSid);
    }

    private bool DefaultProbeBwrap() =>
        RunProbe("bwrap", [.. SandboxProfiles.BuildBwrapArgs(new SandboxExecutionPolicy(SandboxMode.ReadOnly, "/", [])), "--", "true"]) == 0;

    private SandboxEnforcement? DefaultProbeLandlock(string launcher) =>
        RunProbe(launcher, ["--probe"]) == 0 ? SandboxEnforcement.Full : null;

    private bool DefaultProbeSeatbelt(string exec) =>
        RunProbe(exec, [.. SandboxProfiles.BuildSeatbeltArgs(new SandboxExecutionPolicy(SandboxMode.ReadOnly, "/", [])), "--", "true"]) == 0;

    private bool DefaultProbeWindowsAcl()
    {
        var prefix = _config.WindowsAclRunnerPrefix ?? [Environment.ProcessPath ?? "dsh.exe", WindowsAclTrampoline.Flag];
        var args = new List<string>(prefix.Skip(1))
        {
            "--workspace", Path.GetTempPath(),
            "--temp", Path.GetTempPath(),
            "--mode", "read-only",
            "--", "cmd.exe", "/c", "exit", "0"
        };
        return RunProbe(prefix[0], args) == 0;
    }

    private int RunProbe(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return -1;
            if (!proc.WaitForExit(_config.ProbeTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return -1;
            }
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private string LandlockLauncher() => _config.LandlockLauncherPath ?? "landlock-run";
    private string SeatbeltExec() => _config.SeatbeltExecutable ?? "/usr/bin/sandbox-exec";

    public ValueTask ReleaseSessionAsync(string sessionId)
    {
        foreach (var key in _sessionTemps.Keys.Where(k => k.SessionId == sessionId).ToArray())
        {
            if (_sessionTemps.TryRemove(key, out var lease))
                CleanupTempLease(lease);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var key in _sessionTemps.Keys.ToArray())
        {
            if (_sessionTemps.TryRemove(key, out var lease))
                CleanupTempLease(lease);
        }
        return ValueTask.CompletedTask;
    }

    private static void CleanupTempLease(WindowsTempLease lease)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                WindowsAclSidHelper.RevokeDirectoryGrant(lease.TempDir, lease.TempSid);
        }
        catch { }

        try
        {
            if (Directory.Exists(lease.TempDir))
                Directory.Delete(lease.TempDir, recursive: true);
        }
        catch { }
    }
}
