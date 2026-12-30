using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Goal;
using Xunit;

namespace Dsh.Goal.Tests;

public sealed class GoalProjectionHelpersTests
{
    private static SessionEvent MakeEvent(int seq, string type, string json) =>
        new(seq, seq * 10, type, JsonDocument.Parse(json).RootElement.Clone());

    [Fact]
    public void FoldOpenTurnAuthority_TracksHumanAndDistinctGoalRounds_ResetsOnTurnBoundaries()
    {
        GoalToolTurnState? state = null;

        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(0, SessionEventTypes.UserMessage, """{"source":{"kind":"user"}}"""));
        Assert.Null(state);

        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(1, SessionEventTypes.TurnStart, """{"turn":1}"""));
        Assert.NotNull(state);
        Assert.False(state!.DirectHuman);
        Assert.Empty(state.GoalRounds);

        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(2, SessionEventTypes.UserMessage, """{"source":{"kind":"user"}}"""));
        Assert.True(state!.DirectHuman);

        var goalEvt = """{"source":{"kind":"goal-round","goalId":"g1","revision":2,"round":1}}""";
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(3, SessionEventTypes.UserMessage, goalEvt));
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(4, SessionEventTypes.UserMessage, goalEvt));
        Assert.Single(state!.GoalRounds);
        Assert.Equal(new GoalRoundIdentity("g1", 2, 1), state.GoalRounds[0]);

        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(5, SessionEventTypes.UserMessage, """{"source":{"kind":"goal","goalId":"g2","revision":1,"round":3}}"""));
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(6, SessionEventTypes.UserMessage, """{"source":{"kind":"goal","goalId":"bad"}}"""));
        Assert.Equal(2, state!.GoalRounds.Count);

        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(7, SessionEventTypes.TurnEnd, """{"turn":1}"""));
        Assert.Null(state);
    }

    [Fact]
    public void FoldOpenTurnAuthority_ReadsNestedBaselineMessageSource_AndGoalRoundIdAttribution()
    {
        GoalToolTurnState? state = null;
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(0, SessionEventTypes.TurnStart, """{"turn":1}"""));

        var nestedHuman = """{"message":{"id":"u1","source":{"kind":"user"}}}""";
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(1, SessionEventTypes.UserMessage, nestedHuman));
        Assert.True(state!.DirectHuman);

        var nestedGoalId = """{"message":{"id":"goal-round:g9:3:2:deadbeef","source":{"kind":"goal-round"}}}""";
        state = GoalProjectionHelpers.ApplyGoalToolTurn(state, MakeEvent(2, SessionEventTypes.UserMessage, nestedGoalId));
        Assert.Single(state!.GoalRounds);
        Assert.Equal(new GoalRoundIdentity("g9", 3, 2), state.GoalRounds[0]);
    }
}
