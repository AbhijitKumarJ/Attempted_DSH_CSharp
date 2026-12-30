using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;
using Dsh.Session.WorkingDirectory;

namespace Dsh.Tool.ShellPersistent;

public sealed class PersistentShellServicePlugin : IPlugin
{
    public string Name => "@dsh/tool-shell-persistent";
    public IReadOnlyList<string> Inject => ["sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var defaultConfig = ShellPersistentConfigParser.Parse(config);
        var service = new PersistentShellService(ctx, defaultConfig);
        ctx.Provide(ShellKeys.Shell, service);

        ctx.On<Dsh.Core.Session.Session>(
            SessionKeys.Disposed,
            session => service.TrackDisposeSession(session),
            new EventOptions(Global: true));

        ctx.Effect(async () => await service.DisposeAsync().ConfigureAwait(false), "dispose-persistent-shells");
        return ValueTask.CompletedTask;
    }
}

public sealed class PersistentShellService(HarnessContext defContext, ShellPersistentConfig? defaultConfig = null)
    : HarnessService(defContext), IAsyncDisposable
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ShellPersistentConfig _defaultConfig = ShellPersistentConfigParser.Parse(defaultConfig);
    private readonly ConcurrentDictionary<(string SessionId, ShellKind Kind), PersistentShellProcess> _shells = new();
    private readonly ConcurrentDictionary<string, Task> _disposingTasks = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public Task<ShellExecutionResult> ExecuteAsync(
        Dsh.Core.Session.Session session,
        ShellKind kind,
        string command,
        int? timeoutMs = null,
        CancellationToken ct = default) =>
        ExecuteAsync(session, kind, command, timeoutMs, configOverride: null, ct);

    public async Task<ShellExecutionResult> ExecuteAsync(
        Dsh.Core.Session.Session session,
        ShellKind kind,
        string command,
        int? timeoutMs,
        ShellPersistentConfig? configOverride,
        CancellationToken ct) =>
        await ExecuteAsync(session, kind, command, timeoutMs, configOverride, ct, null, null, null).ConfigureAwait(false);

    public async Task<ShellExecutionResult> ExecuteAsync(
        Dsh.Core.Session.Session session,
        ShellKind kind,
        string command,
        int? timeoutMs,
        ShellPersistentConfig? configOverride,
        CancellationToken ct,
        ConfinedArgv? confinement,
        string? confinementKey,
        SandboxExecutionPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var effectiveConfig = configOverride ?? _defaultConfig;
        var hasWd = DefContext.Root.TryGet(WorkingDirectoryKeys.WorkingDirectory, out var wd);
        var initialCwd = ResolveDesiredWorkingDirectory(session, hasWd ? wd : null);

        var shell = _shells.GetOrAdd(
            (session.Id, kind),
            _ => new PersistentShellProcess(kind, initialCwd, effectiveConfig));

        shell.ApplyConfinement(confinement, confinementKey);

        if (_disposed)
        {
            if (_shells.TryRemove((session.Id, kind), out var racedShell))
                await racedShell.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(PersistentShellService));
        }

        // Preserve shell `cd` state across commands when WorkingDirectoryService is not mounted.
        var desiredCwd = hasWd ? initialCwd : string.Empty;
        var result = await shell.ExecuteAsync(command, desiredCwd, timeoutMs, ct).ConfigureAwait(false);

        if (confinement is not null)
        {
            var assessment = SandboxOutcomeClassifier.Assess(confinement, result.ExitCode, result.Stderr);
            if (assessment.Classification == SandboxStderrClassification.RunnerFailed)
            {
                throw new HarnessException(
                    SandboxOutcomeClassifier.BuildUnavailableMessage(policy?.Mode ?? SandboxMode.ReadOnly, assessment.FailureDetail),
                    SandboxErrorCodes.Unavailable);
            }

            result = result with
            {
                SandboxMode = policy is null ? null : SandboxModeParser.Format(policy.Mode),
                SandboxDenied = assessment.Classification == SandboxStderrClassification.Denied,
                SandboxEnforcement = SandboxOutcomeClassifier.FormatEnforcement(confinement.Enforcement)
            };
        }

        if (hasWd
            && wd is not null
            && !string.IsNullOrWhiteSpace(result.WorkingDirectory)
            && Directory.Exists(result.WorkingDirectory))
        {
            var normalizedEnded = PersistentShellProcess.NormalizeDirectory(result.WorkingDirectory);
            if (!string.Equals(normalizedEnded, initialCwd, PathComparison))
            {
                await wd.SetAsync(session, normalizedEnded, "shell").ConfigureAwait(false);
            }
        }

        return result;
    }

    public void TrackDisposeSession(Dsh.Core.Session.Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var task = DisposeSessionAsync(session.Id).AsTask();
        if (task.IsCompleted)
            return;

        var token = $"{session.Id}:{Guid.NewGuid():N}";
        _disposingTasks[token] = task;
        _ = task.ContinueWith(
            static (t, state) =>
            {
                var (dict, key) = ((ConcurrentDictionary<string, Task>, string))state!;
                dict.TryRemove(new KeyValuePair<string, Task>(key, t));
            },
            (_disposingTasks, token),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async ValueTask DisposeSessionAsync(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        var toDispose = new List<PersistentShellProcess>();
        foreach (var key in _shells.Keys.Where(k => string.Equals(k.SessionId, sessionId, StringComparison.Ordinal)).ToArray())
        {
            if (_shells.TryRemove(key, out var shell))
                toDispose.Add(shell);
        }

        foreach (var shell in toDispose)
            await shell.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        await AwaitDisposingTasksAsync().ConfigureAwait(false);

        foreach (var key in _shells.Keys.ToArray())
        {
            if (_shells.TryRemove(key, out var shell))
                await shell.DisposeAsync().ConfigureAwait(false);
        }

        await AwaitDisposingTasksAsync().ConfigureAwait(false);
    }

    private async Task AwaitDisposingTasksAsync()
    {
        var pending = _disposingTasks.Values.ToArray();
        if (pending.Length > 0)
            await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private static string ResolveDesiredWorkingDirectory(Dsh.Core.Session.Session session, WorkingDirectoryService? wd)
    {
        if (wd is not null)
            return wd.Get(session);

        if (!string.IsNullOrWhiteSpace(session.Header.Cwd)
            && !string.Equals(session.Header.Cwd, "/", StringComparison.Ordinal))
        {
            var headerCwd = PersistentShellProcess.NormalizeDirectory(session.Header.Cwd);
            if (Directory.Exists(headerCwd))
                return headerCwd;
        }

        return PersistentShellProcess.NormalizeDirectory(Environment.CurrentDirectory);
    }
}
