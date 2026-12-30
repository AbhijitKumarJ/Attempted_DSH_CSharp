using Dsh.Llm.Core;

namespace Dsh.Sandbox.Policy;

public static class WritableRoots
{
    private const int MaxSymlinkHops = 64;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    /// <summary>
    /// Shared canonical writable allow-list: workspace root + explicit additional dirs + platform temp dir.
    /// Rejects missing, non-directory, or symlinked explicit grants fail-closed.
    /// </summary>
    public static IReadOnlyList<string> Resolve(SandboxExecutionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (policy.Mode != SandboxMode.WorkspaceWrite)
            return [];

        var roots = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        void AddRoot(string raw, string subject, bool rejectSymlink)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathRooted(raw))
                throw new HarnessException($"Invalid {subject} \"{raw}\": path must be absolute.", SandboxErrorCodes.InvalidRoot);

            if (rejectSymlink)
            {
                var fullTrimmed = TrimTrailingSeparators(Path.GetFullPath(raw));
                if (GetLinkTarget(fullTrimmed) is not null)
                    throw new HarnessException($"Invalid {subject} \"{raw}\": symlinked root is not permitted.", SandboxErrorCodes.InvalidRoot);
            }

            var canonical = CanonicalizeInternal(raw, out var targetWasSymlink);
            if (rejectSymlink && targetWasSymlink)
                throw new HarnessException($"Invalid {subject} \"{raw}\": symlinked root is not permitted.", SandboxErrorCodes.InvalidRoot);

            if (!Directory.Exists(canonical))
                throw new HarnessException($"Invalid {subject} \"{raw}\": directory does not exist.", SandboxErrorCodes.InvalidRoot);

            if (seen.Add(canonical))
                roots.Add(canonical);
        }

        AddRoot(policy.WorkspaceRoot, "workspace root", rejectSymlink: false);
        foreach (var extra in policy.AdditionalWritableRoots)
            AddRoot(extra, "additional writable directory", rejectSymlink: true);

        var temp = TrimTrailingSeparators(Path.GetTempPath());
        if (Directory.Exists(temp))
        {
            var canonicalTemp = CanonicalizeTargetPath(temp);
            if (seen.Add(canonicalTemp))
                roots.Add(canonicalTemp);
        }

        return roots;
    }

    /// <summary>
    /// Checks whether a target file or directory path resolves inside one of the canonical roots.
    /// Resolves symlinks component-wise (including dangling symlinks) so a symlink inside the workspace cannot escape it.
    /// </summary>
    public static bool IsWithinRoots(string targetPath, IReadOnlyList<string> canonicalRoots)
    {
        ArgumentNullException.ThrowIfNull(targetPath);
        ArgumentNullException.ThrowIfNull(canonicalRoots);

        var canonicalTarget = CanonicalizeTargetPath(targetPath);

        foreach (var root in canonicalRoots)
        {
            if (string.Equals(canonicalTarget, root, PathComparison))
                return true;

            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;

            if (canonicalTarget.StartsWith(prefix, PathComparison))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Canonicalizes a target path component-by-component from the filesystem root without
    /// lexically pre-collapsing '..' before symlink resolution, expanding every symlink
    /// (including dangling symlinks) and preserving unmaterialized tail segments.
    /// </summary>
    public static string CanonicalizeTargetPath(string path) =>
        CanonicalizeInternal(path, out _);

    private static string CanonicalizeInternal(string path, out bool targetWasSymlink)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var anchored = AnchorToRoot(path);
        var root = Path.GetPathRoot(anchored);
        if (string.IsNullOrEmpty(root))
        {
            targetWasSymlink = false;
            return TrimTrailingSeparators(anchored);
        }

        var currentRoot = NormalizeRoot(root);
        var current = currentRoot;
        var remaining = new Queue<(string Segment, bool FromSymlink)>();
        foreach (var seg in SplitSegments(anchored[root.Length..]))
            remaining.Enqueue((seg, false));

        var symlinkStack = new Stack<bool>();
        var hops = 0;

        while (remaining.Count > 0)
        {
            var item = remaining.Dequeue();
            var segment = item.Segment;
            if (segment.Length == 0 || segment == ".")
                continue;

            if (segment == "..")
            {
                var parent = Path.GetDirectoryName(current);
                var rootMin = TrimTrailingSeparators(currentRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                current = string.IsNullOrEmpty(parent) || parent.Length <= rootMin.Length
                    ? currentRoot
                    : parent;
                if (symlinkStack.Count > 0)
                    symlinkStack.Pop();
                continue;
            }

            var candidate = Path.Combine(current, segment);
            var linkTarget = GetLinkTarget(candidate);
            if (linkTarget is not null)
            {
                hops++;
                if (hops > MaxSymlinkHops)
                    throw new IOException($"Too many levels of symbolic links while resolving '{path}'.");

                string segmentSource;
                if (Path.IsPathFullyQualified(linkTarget))
                {
                    var targetRoot = Path.GetPathRoot(linkTarget);
                    if (string.IsNullOrEmpty(targetRoot))
                        throw new IOException($"Unable to determine root for symlink target '{linkTarget}'.");

                    currentRoot = NormalizeRoot(targetRoot);
                    current = currentRoot;
                    symlinkStack.Clear();
                    segmentSource = linkTarget[targetRoot.Length..];
                }
                else if (Path.IsPathRooted(linkTarget))
                {
                    var anchoredTarget = AnchorToRoot(linkTarget, currentRoot);
                    var targetRoot = Path.GetPathRoot(anchoredTarget);
                    if (string.IsNullOrEmpty(targetRoot))
                        throw new IOException($"Unable to determine root for symlink target '{linkTarget}'.");

                    currentRoot = NormalizeRoot(targetRoot);
                    current = currentRoot;
                    symlinkStack.Clear();
                    segmentSource = anchoredTarget[targetRoot.Length..];
                }
                else
                {
                    segmentSource = linkTarget;
                }

                var targetSegments = SplitSegments(segmentSource);
                var lastNonDot = Array.FindLastIndex(targetSegments, static s => s != ".");
                var nextRemaining = new Queue<(string Segment, bool FromSymlink)>();
                if (lastNonDot < 0)
                {
                    symlinkStack.Push(true);
                }
                else
                {
                    for (var i = 0; i < targetSegments.Length; i++)
                        nextRemaining.Enqueue((targetSegments[i], i == lastNonDot));
                }

                while (remaining.Count > 0)
                    nextRemaining.Enqueue(remaining.Dequeue());
                remaining = nextRemaining;
                continue;
            }

            current = candidate;
            symlinkStack.Push(item.FromSymlink);
        }

        targetWasSymlink = symlinkStack.Count > 0 && symlinkStack.Peek();
        return TrimTrailingSeparators(current);
    }

    private static string AnchorToRoot(string path, string? fallbackRoot = null)
    {
        if (Path.IsPathFullyQualified(path))
            return path;

        if (Path.IsPathRooted(path))
        {
            var hasDrive = path.Length >= 2 && path[1] == ':';
            var driveRoot = hasDrive
                ? NormalizeRoot(Path.GetFullPath(path[..2]))
                : NormalizeRoot(fallbackRoot ?? Path.GetPathRoot(Directory.GetCurrentDirectory()) ?? Path.DirectorySeparatorChar.ToString());
            var rest = hasDrive
                ? path[2..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : path.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return rest.Length == 0 ? driveRoot : Path.Combine(driveRoot, rest);
        }

        return Path.Combine(Directory.GetCurrentDirectory(), path);
    }

    private static string? GetLinkTarget(string candidate)
    {
        try
        {
            return new FileInfo(candidate).LinkTarget ?? new DirectoryInfo(candidate).LinkTarget;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string[] SplitSegments(string relativePart) =>
        relativePart.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    internal static string NormalizeRoot(string root) =>
        NormalizeRoot(root, Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static string NormalizeRoot(string root, char dirSep, char altSep)
    {
        var normalized = altSep == dirSep ? root : root.Replace(altSep, dirSep);
        if (normalized.Length > 1 && normalized.All(c => c == dirSep))
            return dirSep.ToString();

        return normalized.Length > 1 && !normalized.EndsWith(dirSep)
            ? normalized + dirSep
            : normalized;
    }

    private static string TrimTrailingSeparators(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root))
        {
            var normalizedRoot = NormalizeRoot(root);
            var rootWithoutTrail = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar);
            var pathNormalized = Path.AltDirectorySeparatorChar == Path.DirectorySeparatorChar
                ? fullPath
                : fullPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var pathTrimmed = pathNormalized.TrimEnd(Path.DirectorySeparatorChar);

            return string.Equals(pathTrimmed, rootWithoutTrail, PathComparison)
                ? normalizedRoot
                : pathTrimmed;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
