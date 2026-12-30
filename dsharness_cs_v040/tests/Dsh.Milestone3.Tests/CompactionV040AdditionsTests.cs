using System.Text.Json;
using Cordis.Net;
using Dsh.Compaction.Basic;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class CompactionV040AdditionsTests
{
    [Fact]
    public void AnsweredRoute_FoldsLatestAssistantSource_AndIgnoresOtherEvents()
    {
        AnsweredRoute? route = null;
        route = AnsweredRouteProjection.Apply(route, new SessionEvent(0, 1, SessionEventTypes.UserMessage, JsonDocument.Parse("{}").RootElement.Clone()));
        Assert.Null(route);

        var a1 = """{"message":{"source":{"provider":"deepseek","model":"deepseek-chat"}}}""";
        route = AnsweredRouteProjection.Apply(route, new SessionEvent(1, 2, SessionEventTypes.AssistantMessage, JsonDocument.Parse(a1).RootElement.Clone()));
        Assert.Equal(new AnsweredRoute("deepseek", "deepseek-chat"), route);

        var a2 = """{"message":{"source":{"provider":"deepseek","model":"deepseek-reasoner"}}}""";
        route = AnsweredRouteProjection.Apply(route, new SessionEvent(2, 3, SessionEventTypes.AssistantMessage, JsonDocument.Parse(a2).RootElement.Clone()));
        Assert.Equal(new AnsweredRoute("deepseek", "deepseek-reasoner"), route);

        var ms = """{"provider":"openai","model":"gpt-4o-mini"}""";
        route = AnsweredRouteProjection.Apply(route, new SessionEvent(3, 4, "model/selection", JsonDocument.Parse(ms).RootElement.Clone()));
        Assert.Equal(new AnsweredRoute("openai", "gpt-4o-mini"), route);
    }

    [Fact]
    public void CompactionOutputCap_FitsSummaryCapAndComputesInputBudget()
    {
        Assert.Equal(7500, CompactionOutputCap.FittedOutputCap(maxTokens: 16_384, contextWindow: 20_000, inputTokens: 10_000));
        var budget = CompactionOutputCap.InputBudget(minSummaryTokens: 3_000, contextWindow: 20_000);
        Assert.Equal(16_000, budget);
        Assert.True(CompactionOutputCap.FittedOutputCap(16_384, 20_000, budget) >= 3_000);
    }

    [Fact]
    public void RecentMessages_FormatsNewestDialogueWithinBudget_SkipsFailedCallsByDefault()
    {
        var messages = new Message[]
        {
            new UserMessage("u1", [new TextBlock("older question")], new UserMessageSource("user")),
            new AssistantMessage("a1", [new TextBlock("older answer")]),
            new UserMessage("u2", [new TextBlock("latest question")], new UserMessageSource("user")),
            new AssistantMessage("a2", [
                new TextBlock("checking"),
                new ToolCallBlock("c1", "read", "{\"path\":\"a.txt\"}"),
                new ToolCallBlock("c2", "fail", "{}"),
            ]),
            new ToolResultMessage("tr1", new ToolResultSource("c1", "read"), [new TextBlock("file contents")], IsError: false),
            new ToolResultMessage("tr2", new ToolResultSource("c2", "fail"), [new TextBlock("boom")], IsError: true),
        };

        var rendered = RecentMessagesFormatter.Format(
            messages,
            budgetTokens: 200,
            price: m => m.ToString()!.Length / 4 + 4,
            limits: new RecentToolResultLimits(ThresholdChars: 100, HeadChars: 20, TailChars: 20),
            includeFailedToolCalls: false);

        Assert.NotNull(rendered);
        Assert.Contains("[User] latest question", rendered);
        Assert.Contains("[Tool call] read(", rendered);
        Assert.Contains("[Tool result] file contents", rendered);
        Assert.DoesNotContain("[Tool error] boom", rendered);
    }

    [Fact]
    public async Task PrunerConfig_DefaultsOverflowOnlyToFalse_AndSkipsProactivePruningWhenTrue()
    {
        var cfg = new ToolResultPrunerConfig();
        Assert.False(cfg.OverflowOnlyPruning);

        var ctx = new HarnessContext();
        var pruner = new ToolResultPruner(ctx, new ToolResultPrunerConfig(ThresholdChars: 10, HeadChars: 3, TailChars: 3, OverflowOnlyPruning: true));
        Assert.Null(pruner.PruneContent([new TextBlock("this is much longer than ten characters")]));

        var normalPruner = new ToolResultPruner(ctx, new ToolResultPrunerConfig(ThresholdChars: 10, HeadChars: 3, TailChars: 3, OverflowOnlyPruning: false));
        Assert.NotNull(normalPruner.PruneContent([new TextBlock("this is much longer than ten characters")]));
        await Task.CompletedTask;
    }

    [Fact]
    public void SummaryErrors_ClassifySizeAndInputFailures()
    {
        var tooLarge = new SummaryTooLargeException("too big", inputBudgetTokens: 12_000);
        Assert.Equal("COMPACTION_SUMMARY_TOO_LARGE", tooLarge.Code);
        Assert.Equal(12_000, tooLarge.InputBudgetTokens);
        Assert.True(CompactionSummaryErrors.IsSummarySizeFailure(tooLarge));
        Assert.True(CompactionSummaryErrors.IsSummaryInputFailure(tooLarge));

        var ctxExceeded = new LlmException(new LlmFailure(LlmFailureCodes.ContextWindowExceeded, "overflow"));
        Assert.True(CompactionSummaryErrors.IsSummarySizeFailure(ctxExceeded));
        Assert.True(CompactionSummaryErrors.IsSummaryInputFailure(ctxExceeded));

        var imgOffload = new LlmException(new LlmFailure(LlmFailureCodes.ImageOffloadRequired, "offload image"));
        Assert.False(CompactionSummaryErrors.IsSummarySizeFailure(imgOffload));
        Assert.True(CompactionSummaryErrors.IsSummaryInputFailure(imgOffload));

        var transient = new InvalidOperationException("network reset");
        Assert.False(CompactionSummaryErrors.IsSummarySizeFailure(transient));
        Assert.False(CompactionSummaryErrors.IsSummaryInputFailure(transient));
    }
}
