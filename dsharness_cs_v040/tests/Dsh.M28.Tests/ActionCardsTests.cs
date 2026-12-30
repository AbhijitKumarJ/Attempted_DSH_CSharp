using System.Text.Json;
using Dsh.Cli;
using Dsh.Core.Session;
using Dsh.Interaction.ActionCards;
using Xunit;

namespace Dsh.M28.Tests;

public sealed class ActionCardsTests
{
    [Fact]
    public void FenceParser_ExtractsActionCardBlocks_HandlesTildesListItemsAndUnclosed()
    {
        var md = """
            Here is prose.
            ```action-card
            {"action":"open-doc","title":"Read","brief":"Open readme","details":{"path":"README.md"}}
            ```
            ```json
            {"ignored":true}
            ```
            ~~~ACTION-CARD
            {"action":"dismiss","title":"Skip","brief":"Skip item","details":{}}
            ~~~
            - ```action-card
              {"action":"nested","title":"Nested","brief":"In list","details":{}}
              ```
            """;

        var blocks = ActionCardFenceParser.ExtractFences(md);
        Assert.Equal(3, blocks.Count);
        Assert.Contains("\"open-doc\"", blocks[0]);
        Assert.Contains("\"dismiss\"", blocks[1]);
        Assert.Contains("\"nested\"", blocks[2]);

        var unclosed = ActionCardFenceParser.ExtractFences("```action-card\n{\"a\":1}");
        Assert.Single(unclosed);
        Assert.Equal("{\"a\":1}", unclosed[0]);
    }

    [Fact]
    public void ProjectionFold_AdmitsOneCardPerTurn_AppliesDecisions_AndRoundTripsLosslessJson()
    {
        var state = ActionCardProjection.CreateInitial(inheritedEventCount: 0, offers: true);
        var validProposal = """
            {"message":{"id":"msg-1","content":[{"type":"text","text":"```action-card\n{\"action\":\"install\",\"title\":\"Install\",\"brief\":\"Install plugin\",\"details\":{\"id\":\"p1\"}}\n```"}]},"turn":1,"step":1}
            """;
        var secondSameTurn = """
            {"message":{"id":"msg-2","content":[{"type":"text","text":"```action-card\n{\"action\":\"other\",\"title\":\"Other\",\"brief\":\"Ignored\",\"details\":{}}\n```"}]},"turn":1,"step":2}
            """;

        state = ActionCardProjection.Apply(state, new SessionEvent(0, 1, SessionEventTypes.AssistantMessage, JsonDocument.Parse(validProposal).RootElement.Clone()));
        state = ActionCardProjection.Apply(state, new SessionEvent(1, 2, SessionEventTypes.AssistantMessage, JsonDocument.Parse(secondSameTurn).RootElement.Clone()));

        Assert.Single(state.View.Proposals);
        var proposal = state.View.Proposals["msg-1"];
        Assert.Equal("install", proposal.Action);
        Assert.Equal("Install", proposal.Title);

        var decision = new ActionCardDecision("msg-1", "install", "dismissed", null);
        var decisionJson = JsonSerializer.Serialize(decision, ActionCardJsonContext.Default.ActionCardDecision);
        state = ActionCardProjection.Apply(state, new SessionEvent(2, 3, ActionCardEventTypes.Decision, JsonDocument.Parse(decisionJson).RootElement.Clone()));

        Assert.Equal("dismissed", state.View.Decisions["msg-1"].Phase);

        var roundTrip = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(state.View, ActionCardJsonContext.Default.ActionCardView),
            ActionCardJsonContext.Default.ActionCardView);
        Assert.NotNull(roundTrip);
        Assert.Single(roundTrip!.Proposals);
        Assert.Equal("dismissed", roundTrip.Decisions["msg-1"].Phase);
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersActionCardsOptIn()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-action-cards"));
    }
}
