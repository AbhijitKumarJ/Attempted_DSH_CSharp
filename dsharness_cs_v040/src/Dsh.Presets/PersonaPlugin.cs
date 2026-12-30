using Cordis.Net;
using Dsh.Core.SystemPrompt;

namespace Dsh.Presets;

public sealed record PersonaConfig(
    string Prefix = "",
    string Suffix = "",
    bool Complete = false,
    bool IncludeRuntimeContext = true);

/// <summary>
/// Scoped persona prefix/suffix override plugin. Disposing restores inherited persona definitions.
/// </summary>
public sealed class PersonaPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-persona";
    public IReadOnlyList<string> Inject => ["systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var prompt = ctx.Get(SystemPromptKeys.SystemPrompt);

        if (cfg.Complete)
        {
            ctx.On<PromptAssembly, PromptAssembly>(
                SystemPromptKeys.Assemble,
                async (assembly, next) =>
                {
                    var result = await next().ConfigureAwait(false);
                    return result with
                    {
                        HarnessIdentity = null,
                        PersonaPrefix = cfg.Prefix,
                        PersonaSuffix = null,
                        Sections = [],
                        ContextSections = cfg.IncludeRuntimeContext ? result.ContextSections : []
                    };
                });
        }
        else
        {
            prompt.OverrideConfig(prompt.BaseConfig with
            {
                PersonaPrefix = cfg.Prefix,
                PersonaSuffix = string.IsNullOrEmpty(cfg.Suffix) ? null : cfg.Suffix,
                IncludeRuntimeContext = cfg.IncludeRuntimeContext
            });
        }

        return ValueTask.CompletedTask;
    }

    private static PersonaConfig ParseConfig(object? config)
    {
        if (config is PersonaConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new PersonaConfig();

        return new PersonaConfig(
            Prefix: map.TryGetValue("prefix", out var p) && p is string sP ? sP : string.Empty,
            Suffix: map.TryGetValue("suffix", out var s) && s is string sS ? sS : string.Empty,
            Complete: map.TryGetValue("complete", out var c) && c is bool bC && bC,
            IncludeRuntimeContext: !map.TryGetValue("includeRuntimeContext", out var r) || r is not bool bR || bR);
    }
}
