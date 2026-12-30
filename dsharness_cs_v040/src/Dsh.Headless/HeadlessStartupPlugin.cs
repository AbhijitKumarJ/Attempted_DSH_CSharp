using Cordis.Net;

namespace Dsh.Headless;

public sealed class HeadlessStartupPlugin : IPlugin
{
    private static readonly HashSet<string> AllowedApprovalPolicies = new(StringComparer.Ordinal)
    {
        "on-request", "never", "on-failure", "untrusted", "auto"
    };

    private const string HelpText = """
        Usage: dsh --profile headless [options] [task...]

        Answer one task and exit; the answer goes to stdout and diagnostics to stderr.

        Arguments:
          task...                       the task text; multiple words are joined by spaces, and - reads stdin

        Options:
          -h, --help                    show this help
          --json                        write newline-delimited run events to stdout instead of the final message
          --session-id <id>             adopt the persisted Session with this id; an unknown id is an error
          --permission-mode <preset>    select a configured permission preset for this task, including on resume
          --approval-policy <policy>    set approval behavior after selecting the permission preset (on-request|never|on-failure|untrusted|auto)
          --add-dir <path>              allow an additional physical absolute directory under workspace-write (repeatable)

        Examples:
          dsh --profile headless "run the tests"          answer one task and exit
          echo "run the tests" | dsh --profile headless   read the task from stdin
          dsh --profile headless --json "run the tests"   emit machine-readable run events
          dsh --profile headless --session-id session-... "continue"   resume an existing Session
          dsh --profile headless --permission-mode workspace-write --add-dir /repo/.git "commit the fix"
        """;

    public string Name => "headless-startup";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var args = ctx.TryGet(HeadlessKeys.CmdlineArgs, out var rawArgs) ? rawArgs : [];
        var io = ResolveIo(ctx);
        var jsonHint = IsJsonRequested(args);

        if (!TryParse(args, io.StdinIsTty(), out var parsed, out var showHelp, out var errorMessage))
        {
            if (jsonHint)
                io.Stdout.WriteLine(JsonLineBounder.BoundErrorLine(errorMessage!));
            else
                io.Stderr.WriteLine($"dsh: {errorMessage}");

            io.Exit(1);
            return ValueTask.CompletedTask;
        }

        if (showHelp)
        {
            io.Stdout.WriteLine(HelpText);
            io.Exit(0);
            return ValueTask.CompletedTask;
        }

        ctx.Provide(HeadlessKeys.Startup, parsed!);
        return ValueTask.CompletedTask;
    }

    public static bool TryParse(
        IReadOnlyList<string> args,
        bool stdinIsTty,
        out HeadlessStartupValues? result,
        out bool showHelp,
        out string? error)
    {
        result = null;
        showHelp = false;
        error = null;

        var json = false;
        string? sessionId = null;
        string? permissionMode = null;
        string? approvalPolicy = null;
        List<string>? addDirs = null;
        HashSet<string>? seenDirs = null;
        var positionals = new List<string>();

        var endOfOptions = false;
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (!endOfOptions && token == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && token is "-h" or "--help")
            {
                showHelp = true;
                return true;
            }

            if (!endOfOptions && token == "--json")
            {
                json = true;
                continue;
            }

            if (!endOfOptions && TryConsumeOption(args, ref i, "--session-id", out var sidVal, out error))
            {
                if (error is not null) return false;
                sessionId = sidVal;
                continue;
            }

            if (!endOfOptions && TryConsumeOption(args, ref i, "--permission-mode", out var pmVal, out error))
            {
                if (error is not null) return false;
                permissionMode = pmVal;
                continue;
            }

            if (!endOfOptions && TryConsumeOption(args, ref i, "--approval-policy", out var apVal, out error))
            {
                if (error is not null) return false;
                if (!AllowedApprovalPolicies.Contains(apVal!))
                {
                    error = $"option '--approval-policy <policy>' argument '{apVal}' is invalid. Allowed choices are {string.Join(", ", AllowedApprovalPolicies)}.";
                    return false;
                }
                approvalPolicy = apVal;
                continue;
            }

            if (!endOfOptions && TryConsumeOption(args, ref i, "--add-dir", out var dirVal, out error))
            {
                if (error is not null) return false;
                addDirs ??= [];
                seenDirs ??= new HashSet<string>(StringComparer.Ordinal);
                if (seenDirs.Add(dirVal!))
                    addDirs.Add(dirVal!);
                continue;
            }

            if (!endOfOptions && token.Length > 1 && token.StartsWith('-'))
            {
                error = $"unknown option '{token}'";
                return false;
            }

            positionals.Add(token);
        }

        if (positionals.Count > 1 && positionals.Contains("-", StringComparer.Ordinal))
        {
            error = "- must be the only task argument";
            return false;
        }

        var joined = string.Join(' ', positionals);
        if (positionals.Count > 0 && string.IsNullOrWhiteSpace(joined))
        {
            error = "a task is required, for example: dsh --profile headless \"run the tests\"";
            return false;
        }

        var task = positionals.Count == 0 ? null : joined;
        if (task is null && stdinIsTty)
        {
            error = "a task is required, for example: dsh --profile headless \"run the tests\"";
            return false;
        }

        if (sessionId is not null && string.IsNullOrWhiteSpace(sessionId))
        {
            error = "--session-id requires a non-empty session id";
            return false;
        }

        if (permissionMode is not null && string.IsNullOrWhiteSpace(permissionMode))
        {
            error = "--permission-mode requires a non-empty preset name";
            return false;
        }

        if (addDirs is not null)
        {
            foreach (var path in addDirs)
            {
                if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
                {
                    error = "--add-dir requires an absolute directory path in the execution environment";
                    return false;
                }
            }
        }

        result = new HeadlessStartupValues(
            Task: task,
            SessionId: sessionId,
            Json: json,
            PermissionMode: permissionMode?.Trim(),
            ApprovalPolicy: approvalPolicy,
            AdditionalWritableRoots: addDirs);
        return true;
    }

    private static bool TryConsumeOption(
        IReadOnlyList<string> args,
        ref int index,
        string flag,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;
        var token = args[index];

        if (token == flag)
        {
            if (index + 1 >= args.Count)
            {
                error = $"option '{flag}' argument missing";
                return true;
            }
            value = args[++index];
            return true;
        }

        if (token.StartsWith(flag + "=", StringComparison.Ordinal))
        {
            value = token[(flag.Length + 1)..];
            return true;
        }

        return false;
    }

    private static bool IsJsonRequested(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg == "--") break;
            if (arg == "--json") return true;
        }
        return false;
    }

    internal static HeadlessIo ResolveIo(HarnessContext ctx)
    {
        if (ctx.TryGet(HeadlessKeys.Io, out var io))
            return io;

        var exit = ctx.TryGet(HeadlessKeys.AppExit, out var appExit)
            ? appExit
            : throw new InvalidOperationException("headless-runner: the launcher must provide appExit before the tree mounts.");

        return new HeadlessIo(
            Stdout: Console.Out,
            Stderr: Console.Error,
            ReadStdinAsync: async ct =>
            {
                using var reader = new StreamReader(Console.OpenStandardInput(), leaveOpen: true);
                return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            },
            StdinIsTty: () => !Console.IsInputRedirected,
            Exit: exit);
    }
}
