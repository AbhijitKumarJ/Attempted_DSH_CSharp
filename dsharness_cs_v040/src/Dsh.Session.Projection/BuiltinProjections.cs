using Dsh.Core.Session;

namespace Dsh.Session.Projection;

public sealed record TurnBoundaryState(
    int? OpenTurn,
    int? OpenStep,
    int LastTurn);

/// <summary>Host-only pure fold tracking open turn and step boundaries.</summary>
public sealed class TurnBoundaryProjection : IProjectionDefinition<TurnBoundaryState>
{
    public static readonly TurnBoundaryProjection Instance = new();

    public string Key => "turnBoundary";
    public int StateVersion => 1;

    public TurnBoundaryState Init(SessionHeader header, int inheritedEventCount) =>
        new(OpenTurn: null, OpenStep: null, LastTurn: 0);

    public TurnBoundaryState Apply(TurnBoundaryState state, SessionEvent ev) => ev.Type switch
    {
        SessionEventTypes.TurnStart => ApplyTurnStart(state, LosslessJson.Deserialize<TurnStartData>(ev.Data)),
        SessionEventTypes.StepStart => state with { OpenStep = LosslessJson.Deserialize<StepStartData>(ev.Data).Step },
        SessionEventTypes.StepEnd => state with { OpenStep = null },
        SessionEventTypes.TurnEnd => state with { OpenTurn = null, OpenStep = null },
        _ => state // Same reference -> zero downstream work.
    };

    private static TurnBoundaryState ApplyTurnStart(TurnBoundaryState state, TurnStartData data) =>
        new(OpenTurn: data.Turn, OpenStep: null, LastTurn: Math.Max(state.LastTurn, data.Turn));
}
