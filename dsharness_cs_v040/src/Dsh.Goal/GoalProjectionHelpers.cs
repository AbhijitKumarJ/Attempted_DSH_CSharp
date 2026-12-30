using System.Text.Json;
using Dsh.Core.Session;

namespace Dsh.Goal;

public sealed record GoalRoundIdentity(string GoalId, int Revision, int Round);

public sealed record GoalToolTurnState(bool DirectHuman, IReadOnlyList<GoalRoundIdentity> GoalRounds);

/// <summary>
/// Read-only open-turn authority projection ported from <c>@deepseek-ai/dsh-tool-goal/projection</c>.
/// </summary>
public static class GoalProjectionHelpers
{
    private static readonly GoalToolTurnState TurnStarted = new(DirectHuman: false, GoalRounds: []);

    public static GoalToolTurnState? ApplyGoalToolTurn(GoalToolTurnState? state, SessionEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        switch (ev.Type)
        {
            case SessionEventTypes.TurnStart:
                return TurnStarted;

            case SessionEventTypes.TurnEnd:
                return null;

            case SessionEventTypes.UserMessage:
                if (state is null)
                    return null;
                if (ev.Data.ValueKind != JsonValueKind.Object)
                    return state;

                // Support both real baseline ev.Data.message.source and flat ev.Data.source.
                var msgObj = ev.Data.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : ev.Data;

                if (!msgObj.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
                    return state;
                if (!source.TryGetProperty("kind", out var kindEl) || kindEl.ValueKind != JsonValueKind.String)
                    return state;

                var kind = kindEl.GetString();
                if (string.Equals(kind, "user", StringComparison.Ordinal))
                    return state.DirectHuman ? state : state with { DirectHuman = true };

                if (!string.Equals(kind, GoalEventTypes.RoundMessageSourceKind, StringComparison.Ordinal)
                    && !string.Equals(kind, "goal", StringComparison.Ordinal))
                {
                    return state;
                }

                GoalRoundIdentity? identity = null;
                if (GoalProjection.TryExtractGoalRoundAttribution(ev.Data, out var attr))
                {
                    identity = new GoalRoundIdentity(attr.GoalId, attr.Revision, attr.Round);
                }
                else if (source.TryGetProperty("goalId", out var goalIdEl) && goalIdEl.ValueKind == JsonValueKind.String
                    && source.TryGetProperty("revision", out var revEl) && revEl.TryGetInt32(out var rev)
                    && source.TryGetProperty("round", out var roundEl) && roundEl.TryGetInt32(out var round))
                {
                    identity = new GoalRoundIdentity(goalIdEl.GetString()!, rev, round);
                }

                if (identity is null || state.GoalRounds.Contains(identity))
                    return state;

                var nextRounds = new List<GoalRoundIdentity>(state.GoalRounds.Count + 1);
                nextRounds.AddRange(state.GoalRounds);
                nextRounds.Add(identity);
                return state with { GoalRounds = nextRounds };

            default:
                return state;
        }
    }
}
