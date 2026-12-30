using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Server;

namespace Dsh.Tool.FsSearch;

/// <summary>
/// Parallel-safe <c>glob</c> and <c>grep</c> tools with a 30-second cooperative timeout.
/// <c>grep</c> uses ripgrep when available and otherwise falls back to a managed scanner.
/// </summary>
public sealed class FsSearchToolsPlugin : IPlugin
{
    private const int DefaultSearchTimeoutMs = 30_000;

    private static readonly HashSet<string> DefaultIgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "__pycache__"
    };

    public string Name => "@dsh/tool-fs-search";
    public IReadOnlyList<string> Inject => ["tools"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var tools = ctx.Get(ToolsKeys.Tools);

        var globTool = ToolBuilder.DefineTool<GlobArgs, GlobOutput>(
            name: "glob",
            description: "Find files matching a glob pattern (supports *, **, ?) sorted by most recently modified.",
            timeoutMs: DefaultSearchTimeoutMs,
            isConcurrencySafe: _ => true,
            execute: async (args, runCtx) =>
            {
                if (string.IsNullOrWhiteSpace(args.Pattern))
                    throw new HarnessException("'pattern' must be non-empty.", ToolErrorCodes.InvalidArguments);

                var root = await ResolveSearchRootAsync(ctx, runCtx, args.Path).ConfigureAwait(false);
                if (!Directory.Exists(root))
                    throw new HarnessException($"Directory not found: '{root}'.", ToolErrorCodes.ExecutionFailed);

                var cap = Math.Clamp(args.MaxResults ?? 200, 1, 2000);
                var matcher = CompileGlobRegex(args.Pattern);

                var candidates = new List<(string RelPath, long MtimeTicks)>();
                foreach (var fullFile in EnumerateWorkspaceFiles(root, runCtx.CancellationToken))
                {
                    var rel = Path.GetRelativePath(root, fullFile).Replace('\\', '/');
                    if (!matcher.IsMatch(rel)) continue;
                    candidates.Add((rel, File.GetLastWriteTimeUtc(fullFile).Ticks));
                }

                var ordered = candidates
                    .OrderByDescending(x => x.MtimeTicks)
                    .ThenBy(x => x.RelPath, StringComparer.Ordinal)
                    .ToList();

                var truncated = ordered.Count > cap;
                var matches = ordered.Take(cap).Select(x => x.RelPath).ToList();
                return new GlobOutput(root, matches, truncated);
            },
            render: (_, o) =>
            {
                if (o.Matches.Count == 0) return [new TextBlock("No files matched.")];
                var body = string.Join('\n', o.Matches);
                if (o.Truncated) body += $"\n[Truncated to first {o.Matches.Count} matches]";
                return [new TextBlock(body)];
            });

        var grepTool = ToolBuilder.DefineTool<GrepArgs, GrepOutput>(
            name: "grep",
            description: "Search file contents with a regular expression. Uses ripgrep when available with a built-in managed fallback.",
            timeoutMs: DefaultSearchTimeoutMs,
            isConcurrencySafe: _ => true,
            execute: async (args, runCtx) =>
            {
                if (string.IsNullOrWhiteSpace(args.Pattern))
                    throw new HarnessException("'pattern' must be non-empty.", ToolErrorCodes.InvalidArguments);

                var target = await ResolveSearchRootAsync(ctx, runCtx, args.Path).ConfigureAwait(false);
                if (!Directory.Exists(target) && !File.Exists(target))
                    throw new HarnessException($"Path not found: '{target}'.", ToolErrorCodes.ExecutionFailed);

                var cap = Math.Clamp(args.MaxMatches ?? 200, 1, 2000);
                var rgPath = FindRipgrep();
                if (rgPath is not null)
                    return await RunRipgrepAsync(rgPath, target, args, cap, runCtx.CancellationToken).ConfigureAwait(false);

                return await RunManagedGrepAsync(target, args, cap, runCtx.CancellationToken).ConfigureAwait(false);
            },
            render: (_, o) =>
            {
                if (o.MatchingFiles.Count == 0 && o.Matches.Count == 0)
                    return [new TextBlock("No matches found.")];

                var text = o.Matches.Count > 0
                    ? string.Join('\n', o.Matches.Select(m => $"{m.File}:{m.Line}: {m.Text}"))
                    : string.Join('\n', o.MatchingFiles);

                if (o.Truncated) text += "\n[Output truncated to max_matches]";
                return [new TextBlock(text)];
            });

        tools.Register(globTool);
        tools.Register(grepTool);
        return ValueTask.CompletedTask;
    }

    internal static async Task<GrepOutput> RunManagedGrepAsync(
        string target,
        GrepArgs args,
        int cap,
        CancellationToken ct)
    {
        Regex regex;
        try
        {
            var opts = RegexOptions.CultureInvariant | (args.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            regex = new Regex(args.Pattern, opts, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new HarnessException($"Invalid regex pattern: {ex.Message}", ToolErrorCodes.InvalidArguments, ex);
        }

        var globRegex = string.IsNullOrWhiteSpace(args.Glob) ? null : CompileGlobRegex(args.Glob);
        var rootDir = File.Exists(target) ? Path.GetDirectoryName(target) ?? "." : target;
        IEnumerable<string> files = File.Exists(target) ? [target] : EnumerateWorkspaceFiles(target, ct);

        var matches = new List<GrepMatch>();
        var filesSet = new List<string>();
        var truncated = false;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            if (globRegex is not null && !globRegex.IsMatch(rel) && !globRegex.IsMatch(Path.GetFileName(file)))
                continue;

            if (IsLikelyBinary(file)) continue;

            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lineNo = 0;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                lineNo++;
                if (!regex.IsMatch(line)) continue;

                if (!filesSet.Contains(rel, StringComparer.Ordinal))
                    filesSet.Add(rel);

                if (args.FilesOnly)
                {
                    if (filesSet.Count >= cap) { truncated = true; break; }
                    break;
                }

                if (matches.Count >= cap) { truncated = true; break; }
                matches.Add(new GrepMatch(rel, lineNo, line.Length > 500 ? line[..500] + "..." : line));
            }

            if (truncated) break;
        }

        return new GrepOutput(rootDir, matches, filesSet, truncated, Engine: "managed");
    }

    internal static async Task<GrepOutput> RunRipgrepAsync(
        string rgPath,
        string target,
        GrepArgs args,
        int cap,
        CancellationToken ct)
    {
        var rootDir = File.Exists(target) ? Path.GetDirectoryName(target) ?? "." : target;
        var psi = new ProcessStartInfo
        {
            FileName = rgPath,
            WorkingDirectory = rootDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--no-heading");
        psi.ArgumentList.Add("--color=never");
        if (args.IgnoreCase) psi.ArgumentList.Add("-i");
        if (args.FilesOnly)
            psi.ArgumentList.Add("-l");
        else
        {
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("--with-filename");
        }
        if (!string.IsNullOrWhiteSpace(args.Glob))
        {
            psi.ArgumentList.Add("--glob");
            psi.ArgumentList.Add(args.Glob);
        }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(args.Pattern);
        psi.ArgumentList.Add(File.Exists(target) ? Path.GetFileName(target) : ".");

        using var proc = Process.Start(psi)
            ?? throw new HarnessException("Failed to start ripgrep.", ToolErrorCodes.ExecutionFailed);

        // Drain stderr concurrently so a chatty invalid-pattern diagnostic cannot deadlock stdout.
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        var matches = new List<GrepMatch>();
        var filesSet = new HashSet<string>(StringComparer.Ordinal);
        var orderedFiles = new List<string>();
        var truncated = false;

        try
        {
            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (args.FilesOnly)
                {
                    var norm = line.Replace('\\', '/').TrimStart('.', '/');
                    if (filesSet.Add(norm)) orderedFiles.Add(norm);
                    if (orderedFiles.Count >= cap) { truncated = true; break; }
                    continue;
                }

                var firstColon = line.IndexOf(':');
                var secondColon = firstColon > 0 ? line.IndexOf(':', firstColon + 1) : -1;
                if (firstColon <= 0 || secondColon <= firstColon) continue;

                var file = line[..firstColon].Replace('\\', '/').TrimStart('.', '/');
                if (!int.TryParse(line.AsSpan(firstColon + 1, secondColon - firstColon - 1), out var lineNo))
                    continue;
                var text = line[(secondColon + 1)..];
                if (filesSet.Add(file)) orderedFiles.Add(file);
                matches.Add(new GrepMatch(file, lineNo, text.Length > 500 ? text[..500] + "..." : text));
                if (matches.Count >= cap) { truncated = true; break; }
            }

            if (!truncated && !ct.IsCancellationRequested)
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                if (proc.ExitCode >= 2)
                {
                    var snippet = stderr.Trim();
                    var isPatternError = snippet.Contains("regex", StringComparison.OrdinalIgnoreCase)
                        || snippet.Contains("pattern", StringComparison.OrdinalIgnoreCase);
                    throw new HarnessException(
                        $"ripgrep failed (exit {proc.ExitCode}): {snippet}",
                        isPatternError ? ToolErrorCodes.InvalidArguments : ToolErrorCodes.ExecutionFailed);
                }
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { _ = await stderrTask.ConfigureAwait(false); } catch { }
        }

        return new GrepOutput(rootDir, matches, orderedFiles, truncated, Engine: "rg");
    }

    private static IEnumerable<string> EnumerateWorkspaceFiles(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            string[] files;
            string[] subdirs;
            try
            {
                files = Directory.GetFiles(dir);
                subdirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var f in files) yield return f;
            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (DefaultIgnoredDirs.Contains(name)) continue;
                if (new DirectoryInfo(sub).LinkTarget is not null) continue; // Avoid symlink cycles.
                stack.Push(sub);
            }
        }
    }

    private static bool IsLikelyBinary(string filePath)
    {
        try
        {
            Span<byte> probe = stackalloc byte[512];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(probe);
            return probe[..read].Contains((byte)0);
        }
        catch
        {
            return true;
        }
    }

    internal static string? FindRipgrep()
    {
        var exeName = OperatingSystem.IsWindows() ? "rg.exe" : "rg";
        var sidecar = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(sidecar)) return sidecar;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async ValueTask<string> ResolveSearchRootAsync(
        HarnessContext ctx,
        ToolRunContext runCtx,
        string? rawPath)
    {
        var baseDir = Directory.GetCurrentDirectory();
        if (runCtx.Agent is IAgent agent)
        {
            if (ctx.Root.TryGet(SdkServerSeamKeys.WorkingDirectory, out var wd))
                baseDir = await wd.GetAsync(agent.Session.Id, runCtx.CancellationToken).ConfigureAwait(false);
            else if (!string.IsNullOrWhiteSpace(agent.Session.Header.Cwd) &&
                     !string.Equals(agent.Session.Header.Cwd, "/", StringComparison.Ordinal) &&
                     Directory.Exists(agent.Session.Header.Cwd))
                baseDir = agent.Session.Header.Cwd;
        }

        if (string.IsNullOrWhiteSpace(rawPath))
            return baseDir;

        try
        {
            return Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(baseDir, rawPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new HarnessException($"Invalid path '{rawPath}': {ex.Message}", ToolErrorCodes.InvalidArguments, ex);
        }
    }

    internal static Regex CompileGlobRegex(string pattern)
    {
        var normalized = pattern.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*')
            {
                if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < normalized.Length && normalized[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');

        var opts = RegexOptions.CultureInvariant
            | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
        return new Regex(sb.ToString(), opts, TimeSpan.FromSeconds(1));
    }
}
