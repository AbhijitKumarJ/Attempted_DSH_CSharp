using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;

namespace Dsh.Acp.Server;

/// <summary>Serving plugin: claims stdio only after the zero-option startup guard accepted the invocation.</summary>
public sealed class AcpServerPlugin : IPlugin
{
    public string Name => "@dsh/acp-server";

    public IReadOnlyList<string> Inject =>
    [
        SessionKeys.Sessions.Name,
        AgentKeys.Agents.Name,
        AcpAppKeys.StartupReady.Name
    ];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var hooks = ctx.TryGet(AcpAppKeys.LauncherHooks);

        var input = hooks?.InputOverride ?? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var output = hooks?.OutputOverride ?? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        var bridge = new AcpServerBridge(ctx, cfg);
        var transport = new AcpStdioTransport(
            input,
            output,
            bridge.HandleRequestAsync,
            bridge.HandleNotification,
            async () =>
            {
                if (hooks is not null)
                    await hooks.RequestExitAsync(0).ConfigureAwait(false);
            });

        bridge.AttachTransport(transport);
        transport.Start();

        ctx.Effect(async () =>
        {
            await bridge.DisposeAsync().ConfigureAwait(false);
            await transport.DisposeAsync().ConfigureAwait(false);
        }, "acp.serve");

        return ValueTask.CompletedTask;
    }

    private static AcpServerConfig ParseConfig(object? config)
    {
        if (config is AcpServerConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new AcpServerConfig();

        var provider = map.TryGetValue("provider", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            && !string.Equals(ps, "unconfigured", StringComparison.OrdinalIgnoreCase)
            ? ps : string.Empty;
        var model = map.TryGetValue("model", out var m) && m is string ms && !string.IsNullOrWhiteSpace(ms)
            ? ms : string.Empty;
        var effort = map.TryGetValue("reasoningEffort", out var r) && r is string rs && !string.IsNullOrWhiteSpace(rs)
            ? rs : null;
        IReadOnlyList<string>? models = map.TryGetValue("advertisedModels", out var am) && am is IEnumerable<object?> ml
            ? ml.Select(x => x?.ToString() ?? string.Empty).Where(s => s.Length > 0).ToList()
            : null;

        return new AcpServerConfig(provider, model, effort, models);
    }
}
