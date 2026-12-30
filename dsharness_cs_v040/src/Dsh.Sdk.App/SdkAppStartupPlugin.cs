using System.Globalization;
using Cordis.Net;
using Cordis.Net.Loader;
using Dsh.Core.Agent;
using Dsh.Sdk.Server;

namespace Dsh.Sdk.App;

public interface ICmdlineArgs
{
    IReadOnlyList<string> Args { get; }
    void RequestExit(int exitCode);
}

public sealed record SdkAppStartupInfo(
    string? Model,
    int? MaxTokens,
    string? ReasoningEffort,
    bool ExitedEarly) : ISdkStartupDefaults, IExpressionServiceReader
{
    public object? ReadProperty(string propertyName)
    {
        if (string.Equals(propertyName, "exitedEarly", StringComparison.OrdinalIgnoreCase)) return ExitedEarly;
        if (string.Equals(propertyName, "model", StringComparison.OrdinalIgnoreCase)) return Model;
        if (string.Equals(propertyName, "maxTokens", StringComparison.OrdinalIgnoreCase)) return MaxTokens;
        if (string.Equals(propertyName, "reasoningEffort", StringComparison.OrdinalIgnoreCase)) return ReasoningEffort;
        return null;
    }
}

public sealed record SdkAppStartupConfig(
    string Profile = "sdk-minimal",
    string Version = "dsh 0.1.0",
    TextWriter? Output = null,
    int StartupWaitMs = StartupWaiter.DefaultWaitMs);

public static class SdkAppKeys
{
    public static readonly ServiceKey<ICmdlineArgs> CmdlineArgs = new("cmdlineArgs");
    public static readonly ServiceKey<SdkAppStartupInfo> Startup = new("sdkAppStartup");
}

public sealed class SdkAppStartupPlugin : IPlugin
{
    public const string DefaultVersion = "dsh 0.1.0";

    public string Name => "@dsh/sdk-app";
    public IReadOnlyList<string> Inject => ["cmdlineArgs"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var output = cfg.Output ?? Console.Out;
        var cmdline = ctx.Get(SdkAppKeys.CmdlineArgs);

        string? model = null;
        int? maxTokens = null;
        string? reasoningEffort = null;

        var args = cmdline.Args;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    WriteUsage(output, cfg.Profile);
                    cmdline.RequestExit(0);
                    ctx.Provide(SdkAppKeys.Startup, new SdkAppStartupInfo(model, maxTokens, reasoningEffort, ExitedEarly: true));
                    return ValueTask.CompletedTask;

                case "--version":
                    output.WriteLine(cfg.Version);
                    cmdline.RequestExit(0);
                    ctx.Provide(SdkAppKeys.Startup, new SdkAppStartupInfo(model, maxTokens, reasoningEffort, ExitedEarly: true));
                    return ValueTask.CompletedTask;

                case "--model":
                    model = RequireNonEmptyValue(args, ref i, "--model");
                    break;

                case "--max-tokens":
                {
                    var raw = RequireNonEmptyValue(args, ref i, "--max-tokens");
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                        throw new ArgumentException($"dsh: --max-tokens must be a positive integer (got '{raw}').");
                    maxTokens = parsed;
                    break;
                }

                case "--reasoning-effort":
                    reasoningEffort = RequireNonEmptyValue(args, ref i, "--reasoning-effort");
                    break;

                default:
                    throw new ArgumentException($"dsh: unknown option '{arg}' for profile '{cfg.Profile}'.");
            }
        }

        var startup = new SdkAppStartupInfo(model, maxTokens, reasoningEffort, ExitedEarly: false);
        ctx.Provide(SdkAppKeys.Startup, startup);

        if (model is not null || reasoningEffort is not null)
        {
            ctx.On<IAgent, object?>(
                AgentKeys.Created,
                agent =>
                {
                    if (model is not null && agent.CurrentModel() is null)
                    {
                        var provider = string.IsNullOrWhiteSpace(agent.Options.Provider)
                            ? "deepseek"
                            : agent.Options.Provider;
                        agent.SelectModel(new ModelSelection(
                            provider,
                            model,
                            reasoningEffort ?? agent.Options.ReasoningEffort));
                    }
                    else if (reasoningEffort is not null && agent.CurrentModel() is { ReasoningEffort: null } current)
                    {
                        agent.SelectModel(current with { ReasoningEffort = reasoningEffort });
                    }
                    return ValueTask.FromResult<object?>(null);
                },
                new EventOptions(Global: true));
        }

        return ValueTask.CompletedTask;
    }

    private static SdkAppStartupConfig ParseConfig(object? config)
    {
        if (config is SdkAppStartupConfig typed)
            return typed;

        if (config is null)
            return new SdkAppStartupConfig();

        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new ArgumentException("SdkAppStartupConfig or YAML config map is required.", nameof(config));

        var profile = map.TryGetValue("profile", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            ? ps
            : "sdk-minimal";
        var version = map.TryGetValue("version", out var v) && v is string vs && !string.IsNullOrWhiteSpace(vs)
            ? vs
            : DefaultVersion;
        var startupWaitMs = map.TryGetValue("startupWaitMs", out var sw) && sw is not null
            ? Convert.ToInt32(sw, CultureInfo.InvariantCulture)
            : StartupWaiter.DefaultWaitMs;

        return new SdkAppStartupConfig(Profile: profile, Version: version, StartupWaitMs: startupWaitMs);
    }

    private static string RequireNonEmptyValue(IReadOnlyList<string> args, ref int index, string flag)
    {
        if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
            throw new ArgumentException($"dsh: {flag} requires a non-empty value.");
        return args[++index];
    }

    private static void WriteUsage(TextWriter output, string profile)
    {
        output.WriteLine($"Usage: dsh {profile} [launcher options] [-- [app options]]");
        output.WriteLine();
        output.WriteLine("App options:");
        output.WriteLine("  -h, --help                     Show this help message and exit");
        output.WriteLine("      --version                  Print version and exit");
        output.WriteLine("      --model <name>             Default model name when not set by client");
        output.WriteLine("      --max-tokens <int>         Default max output tokens (> 0)");
        output.WriteLine("      --reasoning-effort <level> Default reasoning effort level");
    }
}
