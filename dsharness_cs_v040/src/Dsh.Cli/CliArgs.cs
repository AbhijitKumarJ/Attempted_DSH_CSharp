namespace Dsh.Cli;

public enum CliMode
{
    Help,
    Version,
    Profile,
    DumpConfig,
    DumpConfigSchema
}

public sealed record CliInvocation(
    CliMode Mode,
    string Profile,
    bool DefaultOnly,
    string? FromDefaultProfile,
    IReadOnlyList<string> Patches,
    IReadOnlyList<string> AppArgs,
    string? Provider = null);

public static class CliArgs
{
    public const string LauncherHelpText = """
        Usage: dsh [--profile] <name> [options] [app-args...]

        Boot a DeepSeek Harness profile — an ordered stack of plugin-bundle patch layers under your own overrides.

        Options:
          -V, --version                     output the version number
          --profile <name>                  the profile under $DSH_HOME/profiles to boot
          --provider <name>                 explicit LLM provider overlay (openai, anthropic, deepseek; or $DSH_PROVIDER)
          --from-default-profile <name>     replace a custom profile with a fresh copy of a shipped template
          --patch <path>                    extra patch-list overlay applied after the profile layer (repeatable)
          --dump-config                     print the composed profile tree and exit
          --dump-default-config             print the profile tree without user or --patch layers and exit
          --dump-config-schema              print JSON Schema for profile entries and patches without mounting
          -h, --help                        display help for launcher (when no profile is selected)

        Examples:
          dsh --profile acp                 serve automation clients over ACP stdio
          dsh --profile acp --help          show the ACP app's own help
          dsh --profile sdk-minimal         serve SDK clients with the minimal standalone tree
          dsh --profile headless "run tests"
        """;

    public static CliInvocation Parse(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0)
            throw new ArgumentException("error: --profile <name> is required");

        string? profile = null;
        string? provider = null;
        string? fromDefault = null;
        var dumpConfig = false;
        var dumpDefault = false;
        var dumpSchema = false;
        var patches = new List<string>();
        var appArgs = new List<string>();

        var i = 0;
        if (!argv[0].StartsWith('-') && !string.Equals(argv[0], "plugin", StringComparison.Ordinal))
        {
            profile = argv[0];
            i = 1;
        }

        while (i < argv.Count)
        {
            var token = argv[i];

            if (token == "--")
            {
                for (var j = i + 1; j < argv.Count; j++)
                    appArgs.Add(argv[j]);
                break;
            }

            if (token is "-V" or "--version")
                return new CliInvocation(CliMode.Version, string.Empty, false, null, [], []);

            if ((token is "-h" or "--help") && profile is null)
                return new CliInvocation(CliMode.Help, string.Empty, false, null, [], []);

            switch (token)
            {
                case "--profile":
                    var nextProfile = RequireValue(argv, ref i, "--profile");
                    if (profile is not null)
                        throw new ArgumentException("error: --profile cannot be specified more than once");
                    profile = nextProfile;
                    break;

                case "--from-default-profile":
                    fromDefault = RequireValue(argv, ref i, "--from-default-profile");
                    break;

                case "--provider":
                    provider = RequireValue(argv, ref i, "--provider");
                    break;

                case "--patch":
                    patches.Add(RequireValue(argv, ref i, "--patch"));
                    break;

                case "--dump-config":
                    dumpConfig = true;
                    break;

                case "--dump-default-config":
                    dumpDefault = true;
                    break;

                case "--dump-config-schema":
                    dumpSchema = true;
                    break;

                default:
                    for (var j = i; j < argv.Count; j++)
                        appArgs.Add(argv[j]);
                    i = argv.Count;
                    continue;
            }

            i++;
        }

        if (profile is null)
        {
            if (appArgs.Any(a => a is "-h" or "--help"))
                return new CliInvocation(CliMode.Help, string.Empty, false, null, [], []);
            throw new ArgumentException("error: --profile <name> is required");
        }

        if (string.IsNullOrWhiteSpace(profile))
            throw new ArgumentException("error: --profile needs a name");

        if (string.Equals(profile, "desktop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(profile, "electron", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"error: profile '{profile}' is reserved");
        }

        var dumpModes = (dumpConfig ? 1 : 0) + (dumpDefault ? 1 : 0) + (dumpSchema ? 1 : 0);
        if (dumpModes > 1)
            throw new ArgumentException("error: --dump-config, --dump-default-config, and --dump-config-schema are mutually exclusive");

        if (dumpModes > 0 && appArgs.Count > 0)
            throw new ArgumentException("error: config dump modes do not accept app arguments");

        var mode = dumpSchema
            ? CliMode.DumpConfigSchema
            : (dumpConfig || dumpDefault) ? CliMode.DumpConfig : CliMode.Profile;

        return new CliInvocation(
            Mode: mode,
            Profile: profile,
            DefaultOnly: dumpDefault,
            FromDefaultProfile: fromDefault,
            Patches: patches,
            AppArgs: appArgs,
            Provider: provider);
    }

    private static string RequireValue(IReadOnlyList<string> argv, ref int i, string flag)
    {
        if (i + 1 >= argv.Count)
            throw new ArgumentException($"error: option '{flag}' argument missing");
        return argv[++i];
    }
}
