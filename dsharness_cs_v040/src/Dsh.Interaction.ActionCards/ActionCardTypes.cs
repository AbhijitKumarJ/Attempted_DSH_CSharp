using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;

namespace Dsh.Interaction.ActionCards;

public static class ActionCardEventTypes
{
    public const string Decision = "action-cards/decision";
}

public sealed record ActionCardProposal(
    string CardId,
    int Turn,
    string Action,
    string Title,
    string Brief,
    JsonElement Details);

public sealed record ActionCardDecision(
    string CardId,
    string Action,
    string Phase,
    JsonElement? Data = null);

public sealed record ActionCardView(
    IReadOnlyDictionary<string, ActionCardProposal> Proposals,
    IReadOnlyDictionary<string, ActionCardDecision> Decisions);

public sealed record ActionCardState(
    int InheritedEventCount,
    bool Offers,
    ActionCardView View,
    int? AdmittedTurn,
    IReadOnlyDictionary<string, int> PendingStatus);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(ActionCardProposal))]
[JsonSerializable(typeof(ActionCardDecision))]
[JsonSerializable(typeof(ActionCardView))]
[JsonSerializable(typeof(ActionCardState))]
public sealed partial class ActionCardJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

/// <summary>
/// Opt-in plugin registration for <c>@deepseek-ai/dsh-action-cards</c>.
/// No SDK/ACP/Headless RPC endpoints are mutated until a recommendation producer exists.
/// </summary>
public sealed class ActionCardsPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-action-cards";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ValueTask.CompletedTask;
    }
}
