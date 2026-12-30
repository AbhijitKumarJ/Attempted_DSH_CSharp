using System.Text;
using Dsh.Sandbox.Policy;

namespace Dsh.Sandbox.Local;

public static class SandboxProfiles
{
    public const int LandlockFailureExitCode = 125;
    public const int WindowsAclFailureExitCode = 127;

    /// <summary>
    /// Linux bubblewrap profile: read-only host root, fresh /dev, isolated PID namespace + /proc
    /// (preventing /proc/PID/root escapes), plus ephemeral /tmp and writable binds under workspace-write.
    /// </summary>
    public static IReadOnlyList<string> BuildBwrapArgs(SandboxExecutionPolicy policy)
    {
        var args = new List<string>
        {
            "--ro-bind", "/", "/",
            "--dev", "/dev",
            "--unshare-pid",
            "--proc", "/proc",
            "--die-with-parent"
        };

        if (policy.Mode == SandboxMode.WorkspaceWrite)
        {
            args.Add("--tmpfs");
            args.Add("/tmp");

            foreach (var root in SandboxOutcomeClassifier.DeriveWorkspaceWritableRoots(policy))
            {
                args.Add("--bind");
                args.Add(root);
                args.Add(root);
            }
        }

        return args;
    }

    /// <summary>
    /// Linux Landlock launcher grant args: read-only '/', read-write '/dev/null', plus '/tmp' and
    /// workspace/extra roots under workspace-write.
    /// </summary>
    public static IReadOnlyList<string> BuildLandlockArgs(SandboxExecutionPolicy policy)
    {
        var args = new List<string>
        {
            "--ro", "/",
            "--rw", "/dev/null"
        };

        if (policy.Mode == SandboxMode.WorkspaceWrite)
        {
            args.Add("--rw");
            args.Add("/tmp");

            foreach (var root in SandboxOutcomeClassifier.DeriveWorkspaceWritableRoots(policy))
            {
                args.Add("--rw");
                args.Add(root);
            }
        }

        return args;
    }

    /// <summary>
    /// macOS Seatbelt SBPL profile: allow-default + deny file-write* + allow /dev/null
    /// + canonicalized writable root subpaths (e.g. /tmp -> /private/tmp).
    /// </summary>
    public static IReadOnlyList<string> BuildSeatbeltArgs(SandboxExecutionPolicy policy)
    {
        var forms = new List<string>
        {
            "(version 1)",
            "(allow default)",
            "(deny file-write*)",
            $"(allow file-write* (literal {EscapeSbpl("/dev/null")}))"
        };

        var roots = SandboxOutcomeClassifier.DeriveAllWritableRoots(policy);
        if (roots.Count > 0)
        {
            var sb = new StringBuilder("(allow file-write*");
            foreach (var root in roots)
            {
                sb.Append(" (subpath ");
                sb.Append(EscapeSbpl(root));
                sb.Append(')');
            }
            sb.Append(')');
            forms.Add(sb.ToString());
        }

        return ["-p", string.Join(" ", forms)];
    }

    private static string EscapeSbpl(string path) =>
        $"\"{path.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
}
