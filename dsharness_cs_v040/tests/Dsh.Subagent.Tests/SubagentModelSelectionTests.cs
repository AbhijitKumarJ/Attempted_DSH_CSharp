using Dsh.Subagent.Core;
using Xunit;

namespace Dsh.Subagent.Tests;

public sealed class SubagentModelSelectionTests
{
    [Fact]
    public void RequireInitialModel_ReturnsSelectionOrThrowsModelUnavailable()
    {
        var sel = SubagentModelSelection.RequireInitialModel("deepseek", "deepseek-chat");
        Assert.Equal("deepseek", sel.Provider);
        Assert.Equal("deepseek-chat", sel.Model);

        var ex = Assert.Throws<SubagentException>(() => SubagentModelSelection.RequireInitialModel("", "deepseek-chat"));
        Assert.Equal(SubagentModelSelection.ModelUnavailableCode, ex.Code);
    }

    [Fact]
    public void ResolveRestoration_PrefersDescriptorOverSelecting_AndThrowsWhenMissing()
    {
        var fromDescriptor = SubagentModelSelection.ResolveRestoration("p1", "m1", recorded: null, selecting: new("p2", "m2"));
        Assert.Equal("p1", fromDescriptor.Provider);
        Assert.Equal("m1", fromDescriptor.Model);

        var fromSelecting = SubagentModelSelection.ResolveRestoration(null, null, recorded: null, selecting: new("p2", "m2"));
        Assert.Equal("p2", fromSelecting.Provider);
        Assert.Equal("m2", fromSelecting.Model);

        var ex = Assert.Throws<SubagentException>(() =>
            SubagentModelSelection.ResolveRestoration(null, null, recorded: null, selecting: null));
        Assert.Equal(SubagentErrorCodes.NotResumable, ex.Code);
    }

    [Fact]
    public void SubagentErrorCodes_IncludeV040ClosedCatalog()
    {
        Assert.Equal("DUPLICATE_PROVIDER", SubagentErrorCodes.DuplicateProvider);
        Assert.Equal("PROVIDER_CHANGED", SubagentErrorCodes.ProviderChanged);
        Assert.Equal("PRESET_UNAVAILABLE", SubagentErrorCodes.PresetUnavailable);
        Assert.Equal("MODEL_SELECTION_DISABLED", SubagentErrorCodes.ModelSelectionDisabled);
        Assert.Equal("MODEL_ROUTE_NOT_ALLOWED", SubagentErrorCodes.ModelRouteNotAllowed);
        Assert.Equal("MODEL_UNAVAILABLE", SubagentErrorCodes.ModelUnavailable);
        Assert.Equal("LLM_PROVIDER_NOT_FOUND", SubagentErrorCodes.LlmProviderNotFound);
        Assert.Equal("MODEL_DOES_NOT_SUPPORT_IMAGES", SubagentErrorCodes.ModelDoesNotSupportImages);
        Assert.Equal("INVALID_DEPTH", SubagentErrorCodes.InvalidDepth);
        Assert.Equal("INVALID_CWD", SubagentErrorCodes.InvalidCwd);
        Assert.Equal("DUPLICATE_CHILD", SubagentErrorCodes.DuplicateChild);
        Assert.Equal("DRAINING", SubagentErrorCodes.Draining);
        Assert.Equal("CANCELLED", SubagentErrorCodes.Cancelled);
        Assert.Equal("NOT_CONTINUABLE", SubagentErrorCodes.NotContinuable);
        Assert.Equal("CONTINUATION_UNAVAILABLE", SubagentErrorCodes.ContinuationUnavailable);
        Assert.Equal("PERSISTENCE_UNAVAILABLE", SubagentErrorCodes.PersistenceUnavailable);
        Assert.Equal("INVALID_AGENT_NAME", SubagentErrorCodes.InvalidAgentName);
        Assert.Equal("DUPLICATE_AGENT_NAME", SubagentErrorCodes.DuplicateAgentName);
    }
}
