using Cordis.Net;

namespace Dsh.Presets;

public sealed record PresetDescriptor(
    string Id,
    int Order,
    string Description,
    IReadOnlyList<string> Plugins);

public static class PresetKeys
{
    public static readonly ServiceKey<PresetCatalogService> Presets = new("sdkPresets");
}

public sealed class PresetCatalogService(HarnessContext defContext) : HarnessService(defContext)
{
    private readonly List<PresetDescriptor> _presets =
    [
        new(
            Id: "minimal",
            Order: 1,
            Description: "Minimal local coding assistant with persona, read-image, compaction, and persistent shell.",
            Plugins:
            [
                "@deepseek-ai/dsh-persona",
                "@dsh/tool-fs",
                "@dsh/compaction-basic",
                "@deepseek-ai/dsh-command-compact",
                "@dsh/tool-shell-persistent"
            ]),
        new(
            Id: "standard",
            Order: 2,
            Description: "Standard vendor-neutral local harness preset with instructions, skills, planning, compaction, and subagents.",
            Plugins:
            [
                "@deepseek-ai/dsh-persona",
                "@deepseek-ai/dsh-agent-instructions",
                "@deepseek-ai/dsh-skill-filesystem",
                "@dsh/tool-fs",
                "@dsh/tool-fs-search",
                "@dsh/tool-shell-persistent",
                "@dsh/plan-mode",
                "@dsh/compaction-basic",
                "@deepseek-ai/dsh-command-compact",
                "@dsh/subagent",
                "@dsh/tool-subagent",
                "@dsh/tool-ask-user",
                "@deepseek-ai/dsh-goal",
                "@deepseek-ai/dsh-tool-goal"
            ])
    ];

    public IReadOnlyList<PresetDescriptor> List() =>
        _presets.OrderBy(p => p.Order).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();

    public PresetDescriptor? Get(string id) =>
        _presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
}

/// <summary>
/// Minimal vendor-neutral SDK preset catalog composed strictly from ported local plugins.
/// </summary>
public sealed class SdkPresetPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-sdk-preset";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Provide(PresetKeys.Presets, new PresetCatalogService(ctx));
        return ValueTask.CompletedTask;
    }
}
