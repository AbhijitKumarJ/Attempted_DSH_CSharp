using System.Text;
using Cordis.Net;

namespace Dsh.Presets;

public sealed record SkillFilesystemConfig(
    string ProviderName = "filesystem",
    bool IncludeDefaultRoots = true,
    string? DshHome = null,
    string? AgentsHome = null,
    IReadOnlyList<string>? CustomSkillDirs = null,
    int MaxSourceBytes = 262_144);

public sealed record SkillCandidate(
    string Name,
    string Description,
    string Source,
    int Rank,
    string FilePath);

public sealed record SkillDefinition(
    string Name,
    string Description,
    string Source,
    int Rank,
    string FilePath,
    string Body);

public static class SkillKeys
{
    public static readonly ServiceKey<SkillRegistryService> Skills = new("skills");
}

public sealed class SkillRegistryService(HarnessContext defContext, SkillFilesystemConfig config)
    : HarnessService(defContext)
{
    public const int ProjectDshRank = 100;
    public const int ProjectAgentsRank = 200;
    public const int CustomRank = 300;
    public const int UserDshRank = 400;
    public const int UserAgentsRank = 500;

    public IReadOnlyList<SkillCandidate> ListCandidates(string? projectCwd = null)
    {
        var winners = new Dictionary<string, SkillCandidate>(StringComparer.Ordinal);
        foreach (var (source, rank, rootDir, skipSystem) in BuildRoots(projectCwd))
        {
            if (!Directory.Exists(rootDir)) continue;
            var resolvedRoot = ResolveRealPath(rootDir);

            foreach (var entry in Directory.EnumerateDirectories(rootDir).OrderBy(static d => d, StringComparer.Ordinal))
            {
                var leaf = Path.GetFileName(entry);
                if (skipSystem && string.Equals(leaf, ".system", StringComparison.Ordinal))
                    continue;

                var resolvedEntry = ResolveRealPath(entry);
                if (!IsWithinRoot(resolvedEntry, resolvedRoot))
                    continue;

                var skillFile = Path.Combine(resolvedEntry, "SKILL.md");
                if (!File.Exists(skillFile)) continue;

                var resolvedFile = ResolveRealPath(skillFile);
                if (!IsWithinRoot(resolvedFile, resolvedRoot))
                    continue;

                var parsed = TryReadSkill(resolvedFile, config.MaxSourceBytes);
                if (parsed is null || string.IsNullOrWhiteSpace(parsed.Value.Name))
                    continue;

                var candidate = new SkillCandidate(
                    parsed.Value.Name,
                    parsed.Value.Description,
                    source,
                    rank,
                    resolvedFile);

                if (!winners.TryGetValue(candidate.Name, out var existing) || candidate.Rank < existing.Rank)
                    winners[candidate.Name] = candidate;
            }
        }

        return winners.Values.OrderBy(c => c.Rank).ThenBy(c => c.Name, StringComparer.Ordinal).ToArray();
    }

    public SkillDefinition? LoadSkill(string name, string? projectCwd = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var match = ListCandidates(projectCwd)
            .FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        if (match is null) return null;

        var parsed = TryReadSkill(match.FilePath, config.MaxSourceBytes);
        if (parsed is null) return null;

        return new SkillDefinition(match.Name, match.Description, match.Source, match.Rank, match.FilePath, parsed.Value.Body);
    }

    private List<(string Source, int Rank, string RootDir, bool SkipSystem)> BuildRoots(string? projectCwd)
    {
        var roots = new List<(string, int, string, bool)>();
        if (config.IncludeDefaultRoots && !string.IsNullOrWhiteSpace(projectCwd))
        {
            var projectRoot = AgentInstructionsLoader.FindProjectRoot(
                Path.GetFullPath(projectCwd),
                AgentInstructionsLoader.DefaultProjectRootMarkers);
            roots.Add(("project-dsh", ProjectDshRank, Path.Combine(projectRoot, ".dsh", "skills"), false));
            roots.Add(("project-agents", ProjectAgentsRank, Path.Combine(projectRoot, ".agents", "skills"), false));
        }

        if (config.CustomSkillDirs is { Count: > 0 } custom)
        {
            foreach (var dir in custom.Where(d => !string.IsNullOrWhiteSpace(d)))
                roots.Add(("custom", CustomRank, Path.GetFullPath(dir), false));
        }

        if (config.IncludeDefaultRoots)
        {
            var dshHome = AgentInstructionsLoader.ResolveHome(config.DshHome, "DSH_HOME", ".dsh");
            var agentsHome = AgentInstructionsLoader.ResolveHome(config.AgentsHome, "DSH_AGENTS_HOME", ".agents");
            roots.Add(("user-dsh", UserDshRank, Path.Combine(dshHome, "skills"), true));
            roots.Add(("user-agents", UserAgentsRank, Path.Combine(agentsHome, "skills"), false));
        }

        return roots;
    }

    private static string ResolveRealPath(string path)
    {
        var info = File.Exists(path)
            ? (FileSystemInfo)new FileInfo(path)
            : new DirectoryInfo(path);
        var target = info.ResolveLinkTarget(returnFinalTarget: true);
        return Path.GetFullPath(target?.FullName ?? path);
    }

    private static bool IsWithinRoot(string candidatePath, string rootPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootWithSep = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
        return string.Equals(candidatePath, rootPath, comparison)
               || candidatePath.StartsWith(rootWithSep, comparison);
    }

    private static (string Name, string Description, string Body)? TryReadSkill(string filePath, int maxSourceBytes)
    {
        var info = new FileInfo(filePath);
        if (info.Length > maxSourceBytes) return null;

        var content = File.ReadAllText(filePath, Encoding.UTF8);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return null;

        var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        var bodyStart = endIdx + 5;
        if (endIdx < 0)
        {
            if (normalized.EndsWith("\n---", StringComparison.Ordinal))
            {
                endIdx = normalized.Length - 4;
                bodyStart = normalized.Length;
            }
            else
            {
                return null;
            }
        }

        var frontmatter = normalized[4..endIdx];
        var body = normalized[bodyStart..].Trim();

        string? name = null;
        var description = string.Empty;
        foreach (var rawLine in frontmatter.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var sep = line.IndexOf(':');
            if (sep <= 0) continue;

            var key = line[..sep].Trim();
            var value = line[(sep + 1)..].Trim().Trim('"', '\'');
            if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                name = value;
            else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
                description = value;
        }

        if (string.IsNullOrWhiteSpace(name)) return null;
        return (name, description, body);
    }
}

/// <summary>
/// Pure local .NET filesystem skill discovery (zero chokidar, zero remote exec-host, symlink-confined).
/// </summary>
public sealed class SkillFilesystemPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-skill-filesystem";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        ctx.Provide(SkillKeys.Skills, new SkillRegistryService(ctx, cfg));
        return ValueTask.CompletedTask;
    }

    private static SkillFilesystemConfig ParseConfig(object? config)
    {
        if (config is SkillFilesystemConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SkillFilesystemConfig();

        var custom = map.TryGetValue("customSkillDirs", out var c) && c is IEnumerable<object?> list
            ? list.OfType<string>().ToArray()
            : null;

        return new SkillFilesystemConfig(
            ProviderName: map.TryGetValue("providerName", out var pn) && pn is string sPn ? sPn : "filesystem",
            IncludeDefaultRoots: !map.TryGetValue("includeDefaultRoots", out var idr) || idr is not bool bIdr || bIdr,
            DshHome: map.TryGetValue("dshHome", out var dh) ? dh as string : null,
            AgentsHome: map.TryGetValue("agentsHome", out var ah) ? ah as string : null,
            CustomSkillDirs: custom);
    }
}
