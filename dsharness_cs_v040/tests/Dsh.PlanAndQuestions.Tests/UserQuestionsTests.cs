using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Tools;
using Dsh.Interaction.UserQuestions;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.PlanAndQuestions.Tests;

public sealed class UserQuestionsTests
{
    [Fact]
    public async Task AskUserQuestionTool_ValidatesAndReturnsStructuredAnswers()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        ctx.On<UserQuestionWaterfallPayload, SdkUserQuestionResult?>(
            SdkServerSeamKeys.UserQuestionRequest,
            (_, _) => ValueTask.FromResult<SdkUserQuestionResult?>(new SdkUserQuestionResult(
                Answers: [new SdkUserQuestionAnswerItem("fmt", ["JSON"])])),
            new EventOptions(Global: true));

        var args = JsonSerializer.Serialize(
            new AskUserQuestionToolArgs([new AskQuestionItemInput("fmt", "Output format?", Options: [new("JSON"), new("YAML")])]),
            UserQuestionsJsonContext.Default.AskUserQuestionToolArgs);

        var batch = await ctx.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("q1", "ask_user_question", args)], ScopeKey: agent.Id, Agent: agent));

        Assert.False(batch.Results[0].IsError, batch.Results[0].Error?.Message);
        Assert.Contains("fmt: JSON", Assert.IsType<TextBlock>(batch.Results[0].Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UserQuestionService_FailsClosedOnInvalidIntentsAnswersAndCancellation()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        var svc = ctx.Get(UserQuestionKeys.UserQuestions);

        var empty = await Assert.ThrowsAsync<HarnessException>(() =>
            svc.AskAsync(new UserQuestionAskRequest([], agent)).AsTask());
        Assert.Equal(UserQuestionErrorCodes.EmptyQuestions, empty.Code);

        var badIntent = await Assert.ThrowsAsync<HarnessException>(() =>
            svc.AskAsync(new UserQuestionAskRequest(
                [new SdkUserQuestionItem("q", "Pick?", Intent: new SdkUserQuestionIntent("bogus", "Yes"))],
                agent)).AsTask());
        Assert.Equal(UserQuestionErrorCodes.BadIntent, badIntent.Code);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var aborted = await Assert.ThrowsAsync<HarnessException>(() =>
            svc.AskAsync(new UserQuestionAskRequest([new SdkUserQuestionItem("q", "Pick?")], agent, cts.Token)).AsTask());
        Assert.Equal(UserQuestionErrorCodes.AskAborted, aborted.Code);

        ctx.On<UserQuestionWaterfallPayload, SdkUserQuestionResult?>(
            SdkServerSeamKeys.UserQuestionRequest,
            (_, _) => ValueTask.FromResult<SdkUserQuestionResult?>(new SdkUserQuestionResult(Cancelled: true)),
            new EventOptions(Global: true));
        var cancelled = await Assert.ThrowsAsync<HarnessException>(() =>
            svc.AskAsync(new UserQuestionAskRequest([new SdkUserQuestionItem("q", "Pick?")], agent)).AsTask());
        Assert.Equal(UserQuestionErrorCodes.AskCancelled, cancelled.Code);
    }
}
