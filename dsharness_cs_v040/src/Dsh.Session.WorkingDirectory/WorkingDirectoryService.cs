using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Sdk.Server;

namespace Dsh.Session.WorkingDirectory;

public sealed record WorkingDirectoryConfig(string? DefaultWorkingDirectory = null);

public static class WorkingDirectoryEventTypes
{
    public const string Changed = "working-directory/changed";
}

public sealed record WorkingDirectoryChangedData(string Path, string Source);

public static class WorkingDirectoryKeys
{
    public static readonly ServiceKey<WorkingDirectoryService> WorkingDirectory = new("workingDirectory");
    public static readonly EventKey<(Dsh.Core.Session.Session Session, string Path)> Changed = new("working-directory/changed");
}

public sealed class WorkingDirectoryServicePlugin : IPlugin
{
    public string Name => "@dsh/working-directory";
    public IReadOnlyList<string> Inject => ["sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var defaultDir = ResolveDefaultDirectory(config);
        var svc = new WorkingDirectoryService(ctx, defaultDir);
        ctx.Provide(WorkingDirectoryKeys.WorkingDirectory, svc);

        ctx.On<Dsh.Core.Session.Session>(
            SessionKeys.Disposed,
            session => svc.UntrackSession(session),
            new EventOptions(Global: true));

        return ValueTask.CompletedTask;
    }

    private static string ResolveDefaultDirectory(object? config)
    {
        string? configured = null;
        if (config is WorkingDirectoryConfig typed)
        {
            configured = typed.DefaultWorkingDirectory;
        }
        else if (config is IReadOnlyDictionary<string, object?> map)
        {
            configured = ReadNonEmptyString(map, "defaultDirectory")
                ?? ReadNonEmptyString(map, "defaultWorkingDirectory");
        }
        else if (config is not null)
        {
            throw new ArgumentException("WorkingDirectoryConfig or YAML config map is required.", nameof(config));
        }

        if (string.IsNullOrWhiteSpace(configured))
            return WorkingDirectoryService.NormalizeDirectory(Environment.CurrentDirectory);

        var normalized = WorkingDirectoryService.NormalizeDirectory(configured);
        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"Configured default working directory does not exist: '{normalized}'.");

        return normalized;
    }

    private static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;
}

public sealed class WorkingDirectoryService(HarnessContext defContext, string defaultWorkingDirectory)
    : HarnessService(defContext), IWorkingDirectoryService
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ConcurrentDictionary<string, string> _sessionDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);
    private readonly Lock _initGate = new();

    public string DefaultWorkingDirectory { get; } = NormalizeDirectory(defaultWorkingDirectory);

    public string? ResolveLoggedDirectory(Dsh.Core.Session.Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var events = session.SnapshotEvents();
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (string.Equals(events[i].Type, WorkingDirectoryEventTypes.Changed, StringComparison.Ordinal))
            {
                var data = LosslessJson.Deserialize<WorkingDirectoryChangedData>(events[i].Data);
                if (!string.IsNullOrWhiteSpace(data.Path))
                    return NormalizeDirectory(data.Path);
            }
        }
        return null;
    }

    public string Get(Dsh.Core.Session.Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_sessionDirs.TryGetValue(session.Id, out var existing))
            return existing;

        lock (_initGate)
        {
            if (_sessionDirs.TryGetValue(session.Id, out existing))
                return existing;

            var initial = ResolveInitialDirectory(session);
            _sessionDirs[session.Id] = initial;
            return initial;
        }
    }

    public async Task<string> SetAsync(Dsh.Core.Session.Session session, string targetPath, string source = "user")
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("Target directory path cannot be empty.", nameof(targetPath));

        var gate = _sessionGates.GetOrAdd(session.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await SetForSessionLockedAsync(session, targetPath, source).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public void UntrackSession(Dsh.Core.Session.Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessionDirs.TryRemove(session.Id, out _);
        _pendingDirs.TryRemove(session.Id, out _);
        _sessionGates.TryRemove(session.Id, out _);
    }

    ValueTask<string> IWorkingDirectoryService.GetAsync(string sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = DefContext.Get(SessionKeys.Sessions).Get(sessionId);
        if (session is not null)
            return ValueTask.FromResult(Get(session));

        if (_pendingDirs.TryGetValue(sessionId, out var pending))
            return ValueTask.FromResult(pending);

        return ValueTask.FromResult(DefaultWorkingDirectory);
    }

    async ValueTask<string> IWorkingDirectoryService.SetAsync(string sessionId, string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Target directory path cannot be empty.", nameof(directory));

        var gate = _sessionGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = DefContext.Get(SessionKeys.Sessions).Get(sessionId);
            if (session is not null)
                return await SetForSessionLockedAsync(session, directory, "rpc").ConfigureAwait(false);

            var baseDir = _pendingDirs.TryGetValue(sessionId, out var pending) ? pending : DefaultWorkingDirectory;
            var fullPath = NormalizeDirectory(Path.GetFullPath(directory, baseDir));
            if (!Directory.Exists(fullPath))
                throw new DirectoryNotFoundException($"Directory does not exist: '{fullPath}'.");

            _pendingDirs[sessionId] = fullPath;
            return fullPath;
        }
        finally
        {
            gate.Release();
        }
    }

    internal static string NormalizeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.TrimEndingDirectorySeparator(full);
    }

    private async Task<string> SetForSessionLockedAsync(Dsh.Core.Session.Session session, string targetPath, string source)
    {
        var baseDir = Get(session);
        var fullPath = NormalizeDirectory(Path.GetFullPath(targetPath, baseDir));
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Directory does not exist: '{fullPath}'.");

        session.Append(WorkingDirectoryEventTypes.Changed, new WorkingDirectoryChangedData(fullPath, source));
        _sessionDirs[session.Id] = fullPath;
        await DefContext.Root.Events.ParallelAsync(SessionKeys.Flush, session).ConfigureAwait(false);
        DefContext.Root.Events.Emit(WorkingDirectoryKeys.Changed, (session, fullPath));
        return fullPath;
    }

    private string ResolveInitialDirectory(Dsh.Core.Session.Session session)
    {
        var logged = ResolveLoggedDirectory(session);
        if (logged is not null && Directory.Exists(logged))
            return logged;

        if (_pendingDirs.TryRemove(session.Id, out var pending) && Directory.Exists(pending))
        {
            var normalizedHeaderCwd = !string.IsNullOrWhiteSpace(session.Header.Cwd)
                ? NormalizeDirectory(session.Header.Cwd)
                : null;
            if (normalizedHeaderCwd is null || !string.Equals(pending, normalizedHeaderCwd, PathComparison))
            {
                session.Append(WorkingDirectoryEventTypes.Changed, new WorkingDirectoryChangedData(pending, "rpc"));
            }

            return pending;
        }

        if (!string.IsNullOrWhiteSpace(session.Header.Cwd)
            && !string.Equals(session.Header.Cwd, "/", StringComparison.Ordinal))
        {
            var headerCwd = NormalizeDirectory(session.Header.Cwd);
            if (Directory.Exists(headerCwd))
                return headerCwd;
        }

        return DefaultWorkingDirectory;
    }
}
