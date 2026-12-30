using Cordis.Net;

namespace Dsh.Acp.Server;

/// <summary>Zero-option CLI gate: never claims stdio unless the invocation is accepted.</summary>
public sealed class AcpAppStartupPlugin : IPlugin
{
    public string Name => "@dsh/acp-app-startup";
    public IReadOnlyList<string> Inject => [AcpAppKeys.LauncherHooks.Name];

    private const string HelpText = """
        Usage: dsh --profile acp [options]

        Serve automation clients over Agent Client Protocol (ACP v1) stdio.

        Options:
          -h, --help  show this help

        Example:
          dsh --profile acp     serve ACP until the client disconnects
        """;

    public async ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var hooks = ctx.Get(AcpAppKeys.LauncherHooks);
        var args = hooks.Args;

        if (args.Any(a => a is "-h" or "--help"))
        {
            hooks.WriteHelpOut(HelpText);
            await hooks.RequestExitAsync(0).ConfigureAwait(false);
            return;
        }

        if (args.Count > 0)
        {
            hooks.WriteErr($"dsh --profile acp: unexpected argument '{args[0]}'. Run with --help for usage.");
            await hooks.RequestExitAsync(2).ConfigureAwait(false);
            return;
        }

        ctx.Provide(AcpAppKeys.StartupReady, new AcpAppStartupReady(Accepted: true));
    }
}
