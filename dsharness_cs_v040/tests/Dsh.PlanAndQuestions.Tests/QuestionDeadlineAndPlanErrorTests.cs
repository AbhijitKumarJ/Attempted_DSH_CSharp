using Dsh.Interaction.UserQuestions;
using Dsh.Llm.Core;
using Dsh.Plan.Mode;
using Xunit;

namespace Dsh.PlanAndQuestions.Tests;

public sealed class QuestionDeadlineAndPlanErrorTests
{
    [Fact]
    public async Task QuestionDeadline_ExpiresAfterTimeout_AndCancelsToken()
    {
        var expired = new TimeoutException("question timed out");
        using var deadline = new QuestionDeadline(TimeSpan.FromMilliseconds(40), expired);
        Assert.False(deadline.Token.IsCancellationRequested);

        var tcs = new TaskCompletionSource();
        using var reg = deadline.Token.Register(() => tcs.TrySetResult());
        var finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(tcs.Task, finished);
        Assert.True(deadline.Token.IsCancellationRequested);
        Assert.Same(expired, deadline.CloseReason);
    }

    [Fact]
    public async Task QuestionDeadline_HoldDisablesExpiry_AndReturnsFalseAfterClose()
    {
        using var deadline = new QuestionDeadline(TimeSpan.FromMilliseconds(60), new TimeoutException("expired"));
        Assert.True(deadline.Hold());
        Assert.True(deadline.IsHeld);

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(deadline.Token.IsCancellationRequested);

        deadline.Close(new OperationCanceledException("done"));
        Assert.True(deadline.Token.IsCancellationRequested);
        Assert.False(deadline.Hold());
    }

    [Fact]
    public void PlanModeException_CarriesClosedErrorCodes()
    {
        var ex = new PlanModeException("not active", PlanModeErrorCodes.NotActive);
        Assert.IsAssignableFrom<HarnessException>(ex);
        Assert.Equal("PLAN_NOT_ACTIVE", ex.Code);
        Assert.Equal("PLAN_REVIEW_INTERRUPTED", PlanModeErrorCodes.ReviewInterrupted);
        Assert.Equal("PLAN_REVISION_REQUESTED", PlanModeErrorCodes.RevisionRequested);
        Assert.Equal("PLAN_STATE_UNAVAILABLE", PlanModeErrorCodes.StateUnavailable);
    }
}
