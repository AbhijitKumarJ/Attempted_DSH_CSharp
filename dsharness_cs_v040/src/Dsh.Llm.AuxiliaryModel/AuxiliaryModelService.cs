using System.Collections.Concurrent;
using Cordis.Net;

namespace Dsh.Llm.AuxiliaryModel;

public static class AuxiliaryModelKeys
{
    public const string SlotPrefix = "auxiliary-model-";
    public static readonly ServiceKey<AuxiliaryModelService> AuxiliaryModel = new("auxiliaryModel");
}

/// <summary>
/// Live auxiliary-task model preferences over primary and shared auxiliary defaults.
/// Ported from <c>@deepseek-ai/dsh-auxiliary-model</c>.
/// </summary>
public sealed class AuxiliaryModelService(AuxiliaryModelConfig? config = null)
{
    private readonly AuxiliaryModelConfig _config = config ?? new AuxiliaryModelConfig();
    private readonly ConcurrentDictionary<string, AuxiliarySlotDescriptor> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AuxiliaryTaskPreference> _preferences = new(StringComparer.Ordinal);

    public IReadOnlyList<AuxiliarySlotDescriptor> ListSlots() => _slots.Values.OrderBy(s => s.Id, StringComparer.Ordinal).ToList();

    public void RegisterSlot(AuxiliarySlotDescriptor slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (!_slots.TryAdd(slot.Id, slot))
        {
            throw new AuxiliaryModelException(
                $"Conflicting declarations for auxiliary task \"{slot.Id}\"",
                AuxiliaryModelErrorCodes.TaskConflict);
        }
    }

    public bool UnregisterSlot(string taskId) => _slots.TryRemove(taskId, out _);

    public void SetPreference(string taskId, AuxiliaryTaskPreference preference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentNullException.ThrowIfNull(preference);
        _preferences[taskId] = preference;
    }

    public AuxiliarySelection Resolve(string taskId, AuxiliaryRoute? primary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        _slots.TryGetValue(taskId, out var slot);
        _preferences.TryGetValue(taskId, out var pref);

        AuxiliaryRoute? route = pref?.Model;
        if (route is null)
        {
            var usePrimary = pref?.FollowPrimary == true
                || (pref?.FollowAuxiliary != true && slot?.DefaultModel == AuxiliaryDefaultModel.Primary);

            if (usePrimary)
                route = primary ?? _config.SharedDefault ?? FirstCandidate();
            else
                route = _config.SharedDefault ?? FirstCandidate() ?? primary;
        }

        if (route is null)
        {
            throw new AuxiliaryModelException(
                "Select a primary model or set an auxiliary model.",
                AuxiliaryModelErrorCodes.Unavailable);
        }

        var effort = pref?.ReasoningEffort;
        if (effort is null && slot?.DefaultEffort == AuxiliaryDefaultEffort.Inherit)
            effort = _config.ReasoningEffort;

        return new AuxiliarySelection(route, effort);
    }

    private AuxiliaryRoute? FirstCandidate() =>
        _config.Candidates is { Count: > 0 } list ? list[0] : null;
}

public sealed class AuxiliaryModelPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-auxiliary-model";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var svc = new AuxiliaryModelService(ParseConfig(config));
        ctx.Provide(AuxiliaryModelKeys.AuxiliaryModel, svc);
        return ValueTask.CompletedTask;
    }

    private static AuxiliaryModelConfig ParseConfig(object? config)
    {
        if (config is AuxiliaryModelConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new AuxiliaryModelConfig();

        AuxiliaryRoute? sharedDefault = null;
        if (map.TryGetValue("provider", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            && map.TryGetValue("model", out var m) && m is string ms && !string.IsNullOrWhiteSpace(ms))
        {
            sharedDefault = new AuxiliaryRoute(ps, ms);
        }
        var effort = map.TryGetValue("reasoningEffort", out var re) ? re as string : null;
        return new AuxiliaryModelConfig(SharedDefault: sharedDefault, ReasoningEffort: effort);
    }
}

public sealed class AuxiliaryModelSlotPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-auxiliary-model/slot";
    public IReadOnlyList<string> Inject => ["auxiliaryModel"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (config is IReadOnlyDictionary<string, object?> map
            && map.TryGetValue("taskId", out var rawId)
            && rawId is string taskId
            && !string.IsNullOrWhiteSpace(taskId))
        {
            var svc = ctx.Get(AuxiliaryModelKeys.AuxiliaryModel);
            var effort = map.TryGetValue("reasoningEffort", out var rawEffort) ? rawEffort as string : null;
            svc.SetPreference(taskId, new AuxiliaryTaskPreference(ReasoningEffort: effort));
        }
        return ValueTask.CompletedTask;
    }
}
