using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.SystemPrompt;

namespace Dsh.Presets;

public sealed record AgentInstructionsConfig(
    int MaxBytes = 32_768,
    int MaxSourceBytes = 1_048_576,
    IReadOnlyList<string>? ProjectRootMarkers = null,
    IReadOnlyList<string>? InstructionFileCandidates = null,
    IReadOnlyList<string>? LocalInstructionFileCandidates = null,
    string? DshHome = null,
    string? AgentsHome = null);

public sealed record LoadedInstructionFile(string FilePath, string DisplayPath, string Scope, string Content);

public sealed record LoadedAgentInstructions(
    IReadOnlyList<LoadedInstructionFile> Files,
    IReadOnlyList<string> OmittedPaths,
    IReadOnlyList<string> TruncatedPaths,
    string RenderedText);

public static class AgentInstructionsLoader
{
    public static readonly IReadOnlyList<string> DefaultProjectRootMarkers = [".git"];
    public static readonly IReadOnlyList<string> DefaultCandidates = ["AGENTS.md", "CLAUDE.md"];
    public static readonly IReadOnlyList<string> DefaultLocalCandidates = ["AGENTS.local.md", "CLAUDE.local.md"];

    public static LoadedAgentInstructions Load(string cwd, AgentInstructionsConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cwd);
        ArgumentNullException.ThrowIfNull(config);

        if (config.MaxBytes <= 0 || config.MaxSourceBytes <= 0)
            return new LoadedAgentInstructions([], [], [], string.Empty);

        var markers = config.ProjectRootMarkers is { Count: > 0 } m ? m : DefaultProjectRootMarkers;
        var baseCandidates = SanitizeCandidates(config.InstructionFileCandidates ?? DefaultCandidates);
        var localCandidates = SanitizeCandidates(config.LocalInstructionFileCandidates ?? DefaultLocalCandidates);
        var allCandidates = baseCandidates.Concat(localCandidates).ToArray();

        var dshHome = ResolveHome(config.DshHome, "DSH_HOME", ".dsh");
        var agentsHome = ResolveHome(config.AgentsHome, "DSH_AGENTS_HOME", ".agents");

        var userFiles = new List<LoadedInstructionFile>();
        LoadFromDirectory(dshHome, "user-dsh", dshHome, baseCandidates, config.MaxSourceBytes, userFiles);
        LoadFromDirectory(agentsHome, "user-agents", agentsHome, baseCandidates, config.MaxSourceBytes, userFiles);

        var fullCwd = Path.GetFullPath(cwd);
        var projectRoot = FindProjectRoot(fullCwd, markers);
        var projectDirs = BuildDirectoryChain(projectRoot, fullCwd);

        var projectFiles = new List<LoadedInstructionFile>();
        foreach (var dir in projectDirs)
            LoadFromDirectory(dir, "project", projectRoot, allCandidates, config.MaxSourceBytes, projectFiles);

        var allLoaded = new List<LoadedInstructionFile>(userFiles.Count + projectFiles.Count);
        var omitted = new List<string>();
        var truncated = new List<string>();
        var sections = new List<string>();

        RenderChain(userFiles, config.MaxBytes, allLoaded, omitted, truncated, sections);
        RenderChain(projectFiles, config.MaxBytes, allLoaded, omitted, truncated, sections);

        if (sections.Count == 0)
            return new LoadedAgentInstructions(allLoaded, omitted, truncated, string.Empty);

        var header = "Instructions loaded from local project and user configuration files:";
        var rendered = $"{header}\n\n{string.Join("\n\n", sections)}";
        return new LoadedAgentInstructions(allLoaded, omitted, truncated, rendered);
    }

    internal static string ResolveHome(string? configured, string envVar, string defaultLeaf)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        var fromEnv = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return Path.GetFullPath(fromEnv);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(home) ? "." : home, defaultLeaf);
    }

    internal static string FindProjectRoot(string fullCwd, IReadOnlyList<string> markers)
    {
        var current = fullCwd;
        while (true)
        {
            foreach (var marker in markers)
            {
                if (string.IsNullOrWhiteSpace(marker)) continue;
                var candidate = Path.Combine(current, marker);
                if (File.Exists(candidate) || Directory.Exists(candidate))
                    return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.Ordinal))
                return fullCwd;
            current = parent;
        }
    }

    private static List<string> BuildDirectoryChain(string root, string cwd)
    {
        var dirs = new List<string>();
        var current = cwd;
        while (true)
        {
            dirs.Add(current);
            if (string.Equals(current, root, StringComparison.Ordinal))
                break;
            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
        dirs.Reverse();
        return dirs;
    }

    private static string[] SanitizeCandidates(IReadOnlyList<string> raw) =>
        raw.Where(c => !string.IsNullOrWhiteSpace(c)
                       && c is not "." and not ".."
                       && !c.Contains(Path.DirectorySeparatorChar)
                       && !c.Contains(Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static void LoadFromDirectory(
        string dir,
        string scope,
        string displayRoot,
        IReadOnlyList<string> candidates,
        int maxSourceBytes,
        List<LoadedInstructionFile> target)
    {
        if (!Directory.Exists(dir)) return;

        var seenTrimmed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            var path = Path.Combine(dir, candidate);
            if (!File.Exists(path)) continue;

            var info = new FileInfo(path);
            if (info.Length > maxSourceBytes) continue;

            var text = File.ReadAllText(path, Encoding.UTF8);
            var trimmed = text.Trim();
            if (trimmed.Length == 0) continue;
            if (!seenTrimmed.Add(trimmed)) continue;

            var displayPath = scope == "project"
                ? Path.GetRelativePath(displayRoot, path).Replace('\\', '/')
                : $"{scope}:{candidate}";

            target.Add(new LoadedInstructionFile(path, displayPath, scope, trimmed));
        }
    }

    private static void RenderChain(
        List<LoadedInstructionFile> files,
        int maxBytes,
        List<LoadedInstructionFile> included,
        List<string> omitted,
        List<string> truncated,
        List<string> sections)
    {
        var remaining = maxBytes;
        foreach (var file in files)
        {
            var heading = $"## {file.DisplayPath}\n";
            var full = heading + file.Content;
            var fullBytes = Encoding.UTF8.GetByteCount(full);

            if (fullBytes <= remaining)
            {
                included.Add(file);
                sections.Add(full);
                remaining -= fullBytes;
                continue;
            }

            var headingBytes = Encoding.UTF8.GetByteCount(heading);
            if (remaining <= headingBytes + 16)
            {
                omitted.Add(file.DisplayPath);
                continue;
            }

            var bodyBudget = remaining - headingBytes;
            var sliced = TruncateUtf8(file.Content, bodyBudget);
            included.Add(file);
            truncated.Add(file.DisplayPath);
            sections.Add(heading + sliced);
            remaining = 0;
        }
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (maxBytes <= 0) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes) return value;

        var count = maxBytes;
        while (count > 0 && (bytes[count] & 0b1100_0000) == 0b1000_0000)
            count--;
        return Encoding.UTF8.GetString(bytes, 0, count);
    }
}

/// <summary>
/// Vendor-neutral local loader for AGENTS.md / CLAUDE.md project and user instruction chains.
/// </summary>
public sealed class AgentInstructionsPlugin : IPlugin
{
    public const string SectionId = "agent-instructions";

    public string Name => "@deepseek-ai/dsh-agent-instructions";
    public IReadOnlyList<string> Inject => ["systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var gate = new Lock();
        var handles = new Dictionary<string, EffectHandle>(StringComparer.Ordinal);

        ctx.On<IAgent, object?>(
            AgentKeys.Created,
            agent =>
            {
                EffectHandle? previous = null;
                var loaded = AgentInstructionsLoader.Load(agent.Session.Header.Cwd, cfg);
                lock (gate)
                {
                    if (handles.TryGetValue(agent.Session.Id, out previous))
                        handles.Remove(agent.Session.Id);

                    if (loaded.RenderedText.Length > 0
                        && agent.Context.Fiber.State == FiberState.Active
                        && agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var scopedPrompt))
                    {
                        handles[agent.Session.Id] = scopedPrompt.RegisterContextSection(new ContextSection(
                            Id: SectionId,
                            Content: loaded.RenderedText,
                            Priority: 5,
                            Required: false,
                            Interpolate: false));
                    }
                }
                if (previous is not null)
                    previous.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return ValueTask.FromResult<object?>(null);
            },
            new EventOptions(Global: true));

        ctx.On<AgentDisposedPayload>(
            AgentKeys.Disposed,
            ev =>
            {
                EffectHandle? handle = null;
                lock (gate)
                {
                    if (handles.TryGetValue(ev.Agent.Session.Id, out handle))
                        handles.Remove(ev.Agent.Session.Id);
                }
                if (handle is not null)
                    handle.DisposeAsync().AsTask().GetAwaiter().GetResult();
            },
            new EventOptions(Global: true));

        return ValueTask.CompletedTask;
    }

    private static AgentInstructionsConfig ParseConfig(object? config)
    {
        if (config is AgentInstructionsConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new AgentInstructionsConfig();

        var maxBytes = map.TryGetValue("maxBytes", out var mb) && mb is int iMb ? iMb
            : map.TryGetValue("maxBytes", out var mbL) && mbL is long lMb ? (int)Math.Min(lMb, int.MaxValue)
            : 32_768;
        var maxSourceBytes = map.TryGetValue("maxSourceBytes", out var msb) && msb is int iMsb ? iMsb
            : map.TryGetValue("maxSourceBytes", out var msbL) && msbL is long lMsb ? (int)Math.Min(lMsb, int.MaxValue)
            : 1_048_576;

        return new AgentInstructionsConfig(
            MaxBytes: maxBytes,
            MaxSourceBytes: maxSourceBytes,
            ProjectRootMarkers: ReadStringList(map, "projectRootMarkers"),
            InstructionFileCandidates: ReadStringList(map, "instructionFileCandidates"),
            LocalInstructionFileCandidates: ReadStringList(map, "localInstructionFileCandidates"));
    }

    private static IReadOnlyList<string>? ReadStringList(IReadOnlyDictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var raw) || raw is not IEnumerable<object?> items) return null;
        return items.OfType<string>().ToArray();
    }
}
