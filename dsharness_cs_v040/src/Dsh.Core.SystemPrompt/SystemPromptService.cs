using System.Text.RegularExpressions;
using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Llm.Core;

namespace Dsh.Core.SystemPrompt;

public static class SystemPromptKeys
{
    public static readonly ServiceKey<SystemPromptService> SystemPrompt = new("systemPrompt");
    public static readonly EventKey<PromptAssembly, PromptAssembly> Assemble = new("system-prompt/assemble");
}

public sealed class SystemPromptPlugin : IPlugin
{
    public string Name => "@dsh/system-prompt";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var parsed = ParseConfig(config);
        ctx.Provide(SystemPromptKeys.SystemPrompt, new SystemPromptService(ctx, parsed));
        return ValueTask.CompletedTask;
    }

    private static SystemPromptConfig ParseConfig(object? config)
    {
        if (config is SystemPromptConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SystemPromptConfig();

        return new SystemPromptConfig(
            IncludeHarnessIdentity: map.TryGetValue("includeHarnessIdentity", out var id) && id is bool bId ? bId : true,
            IncludeRuntimeContext: map.TryGetValue("includeRuntimeContext", out var rc) && rc is bool bRc ? bRc : true,
            PersonaPrefix: map.TryGetValue("personaPrefix", out var pre) ? pre as string : null,
            PersonaSuffix: map.TryGetValue("personaSuffix", out var suf) ? suf as string : null);
    }
}

public sealed partial class SystemPromptService(HarnessContext defContext, SystemPromptConfig config)
    : HarnessService(defContext)
{
    public const string DefaultHarnessIdentity = "You are an AI agent running inside DSH.";

    private sealed class PromptLayer : IScopeLayer
    {
        public NamedEntries<PromptSection> Sections { get; } = new();
        public NamedEntries<ContextSection> ContextSections { get; } = new();
        public NamedEntries<string> Variables { get; } = new();
        public AnonymousEntries<ToolProviderDelegate> ToolProviders { get; } = new();
        public NamedEntries<SystemPromptConfig> ConfigOverrides { get; } = new();

        public bool IsEmpty =>
            Sections.IsEmpty && ContextSections.IsEmpty && Variables.IsEmpty
            && ToolProviders.IsEmpty && ConfigOverrides.IsEmpty;
    }

    private readonly ScopedLayers<PromptLayer> _layers = new(() => new PromptLayer());

    public SystemPromptConfig BaseConfig { get; } = config ?? throw new ArgumentNullException(nameof(config));

    public EffectHandle RegisterSection(PromptSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.Sections.Set(UseContext, section.Id, section, () => _layers.PruneIfEmpty(scopeKey));
    }

    public EffectHandle RegisterContextSection(ContextSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.ContextSections.Set(UseContext, section.Id, section, () => _layers.PruneIfEmpty(scopeKey));
    }

    public EffectHandle SetVariable(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.Variables.Set(UseContext, name, value, () => _layers.PruneIfEmpty(scopeKey));
    }

    public EffectHandle RegisterToolProvider(ToolProviderDelegate provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.ToolProviders.Add(UseContext, provider, () => _layers.PruneIfEmpty(scopeKey));
    }

    public EffectHandle OverrideConfig(SystemPromptConfig overrideConfig)
    {
        ArgumentNullException.ThrowIfNull(overrideConfig);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.ConfigOverrides.Set(UseContext, "config", overrideConfig, () => _layers.PruneIfEmpty(scopeKey));
    }

    public async ValueTask<PromptAssembly> AssembleAsync(AssembleRequest? request = null)
    {
        request ??= new AssembleRequest();
        request.CancellationToken.ThrowIfCancellationRequested();

        var activeLayers = _layers.LayersFor(request.ScopeKey);

        var effectiveConfig = BaseConfig;
        var mergedSections = new Dictionary<string, (PromptSection Section, int Order)>(StringComparer.Ordinal);
        var mergedContexts = new Dictionary<string, (ContextSection Section, int Order)>(StringComparer.Ordinal);
        var mergedVars = new Dictionary<string, string>(StringComparer.Ordinal);
        var providers = new List<ToolProviderDelegate>();
        var orderSeq = 0;

        foreach (var layer in activeLayers)
        {
            foreach (var (_, cfg) in layer.ConfigOverrides.Snapshot())
                effectiveConfig = cfg;

            foreach (var (id, sec) in layer.Sections.Snapshot())
                mergedSections[id] = (sec, mergedSections.TryGetValue(id, out var existing) ? existing.Order : orderSeq++);

            foreach (var (id, ctxSec) in layer.ContextSections.Snapshot())
                mergedContexts[id] = (ctxSec, mergedContexts.TryGetValue(id, out var existing) ? existing.Order : orderSeq++);

            foreach (var (k, v) in layer.Variables.Snapshot())
                mergedVars[k] = v;

            providers.AddRange(layer.ToolProviders.Snapshot());
        }

        var schemas = new List<ToolSchema>();
        foreach (var provider in providers)
        {
            var contribution = await provider(request).ConfigureAwait(false);
            schemas.AddRange(contribution.Schemas);
            foreach (var sec in contribution.Sections)
                mergedSections[sec.Id] = (sec, mergedSections.TryGetValue(sec.Id, out var existing) ? existing.Order : orderSeq++);
        }

        var orderedSections = mergedSections.Values
            .OrderBy(x => x.Section.Priority)
            .ThenBy(x => x.Order)
            .Select(x => x.Section)
            .ToList();

        var orderedContexts = mergedContexts.Values
            .Where(x => effectiveConfig.IncludeRuntimeContext || x.Section.Required)
            .OrderBy(x => x.Section.Priority)
            .ThenBy(x => x.Order)
            .Select(x => x.Section)
            .ToList();

        var initial = new PromptAssembly(
            HarnessIdentity: effectiveConfig.IncludeHarnessIdentity ? DefaultHarnessIdentity : null,
            PersonaPrefix: effectiveConfig.PersonaPrefix,
            PersonaSuffix: effectiveConfig.PersonaSuffix,
            Variables: mergedVars,
            Sections: orderedSections,
            ContextSections: orderedContexts,
            Tools: schemas);

        var carrier = ScopeRuntime.Target<object>(request.ScopeKey);
        return await DefContext.Root.Events.WaterfallAsync(
            SystemPromptKeys.Assemble,
            initial,
            () => ValueTask.FromResult(initial),
            carrier).ConfigureAwait(false);
    }

    public static string RenderPrompt(PromptAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(assembly.HarnessIdentity))
            parts.Add(assembly.HarnessIdentity.Trim());

        if (!string.IsNullOrWhiteSpace(assembly.PersonaPrefix))
            parts.Add(SubstituteVariables(assembly.PersonaPrefix.Trim(), assembly.Variables));

        foreach (var sec in assembly.Sections)
        {
            var rendered = sec.Interpolate
                ? SubstituteVariables(sec.Content.Trim(), assembly.Variables)
                : sec.Content.Trim();
            if (!string.IsNullOrWhiteSpace(rendered))
                parts.Add(rendered);
        }

        if (!string.IsNullOrWhiteSpace(assembly.PersonaSuffix))
            parts.Add(SubstituteVariables(assembly.PersonaSuffix.Trim(), assembly.Variables));

        return string.Join("\n\n", parts);
    }

    public static string RenderContextSections(PromptAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var parts = new List<string>();
        foreach (var sec in assembly.ContextSections)
        {
            var rendered = sec.Interpolate
                ? SubstituteVariables(sec.Content.Trim(), assembly.Variables)
                : sec.Content.Trim();
            if (!string.IsNullOrWhiteSpace(rendered))
                parts.Add(rendered);
        }
        return string.Join("\n\n", parts);
    }

    private static string SubstituteVariables(string template, IReadOnlyDictionary<string, string> variables)
    {
        if (variables.Count == 0 || !template.Contains("{{", StringComparison.Ordinal))
            return template;

        return VarTokenRegex().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });
    }

    [GeneratedRegex(@"\{\{([A-Za-z0-9_.-]+)\}\}")]
    private static partial Regex VarTokenRegex();
}
