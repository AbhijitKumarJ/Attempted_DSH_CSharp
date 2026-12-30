using Cordis.Net;
using Dsh.Cli;
using Dsh.Llm.AuxiliaryModel;
using Xunit;

namespace Dsh.M28.Tests;

public sealed class AuxiliaryModelTests
{
    [Fact]
    public void Resolve_FollowsTaskOverride_ThenSharedDefault_ThenPrimary_AndRejectsConflicts()
    {
        var svc = new AuxiliaryModelService(
            new AuxiliaryModelConfig(SharedDefault: new AuxiliaryRoute("aux-p", "aux-m"), ReasoningEffort: "low"));

        var taskPrimary = new AuxiliarySlotDescriptor("session-title", "auxiliary-model-session-title", AuxiliaryDefaultModel.Primary, AuxiliaryDefaultEffort.Lowest);
        var taskAux = new AuxiliarySlotDescriptor("translation", "auxiliary-model-translation", AuxiliaryDefaultModel.Auxiliary, AuxiliaryDefaultEffort.Inherit);

        svc.RegisterSlot(taskPrimary);
        svc.RegisterSlot(taskAux);

        var dupEx = Assert.Throws<AuxiliaryModelException>(() => svc.RegisterSlot(taskPrimary));
        Assert.Equal(AuxiliaryModelErrorCodes.TaskConflict, dupEx.Code);

        var fromPrimary = svc.Resolve("session-title", primary: new AuxiliaryRoute("p1", "m1"));
        Assert.Equal(new AuxiliaryRoute("p1", "m1"), fromPrimary.Route);

        var fromAux = svc.Resolve("translation", primary: new AuxiliaryRoute("p1", "m1"));
        Assert.Equal(new AuxiliaryRoute("aux-p", "aux-m"), fromAux.Route);
        Assert.Equal("low", fromAux.RequestedEffort);

        svc.SetPreference("translation", new AuxiliaryTaskPreference(new AuxiliaryRoute("ov-p", "ov-m"), "high"));
        var fromOverride = svc.Resolve("translation", primary: new AuxiliaryRoute("p1", "m1"));
        Assert.Equal(new AuxiliaryRoute("ov-p", "ov-m"), fromOverride.Route);
        Assert.Equal("high", fromOverride.RequestedEffort);

        var missing = new AuxiliaryModelService(new AuxiliaryModelConfig());
        missing.RegisterSlot(taskPrimary);
        var unavailEx = Assert.Throws<AuxiliaryModelException>(() => missing.Resolve("session-title", primary: null));
        Assert.Equal(AuxiliaryModelErrorCodes.Unavailable, unavailEx.Code);
    }

    [Fact]
    public async Task AuxiliaryModelPlugin_ParsesYamlConfigMap()
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new AuxiliaryModelPlugin(), new Dictionary<string, object?>
        {
            ["provider"] = "yaml-p",
            ["model"] = "yaml-m",
            ["reasoningEffort"] = "medium",
        }).AwaitAsync();

        var svc = ctx.Get(AuxiliaryModelKeys.AuxiliaryModel);
        svc.RegisterSlot(new AuxiliarySlotDescriptor("t1", "auxiliary-model-t1", AuxiliaryDefaultModel.Auxiliary, AuxiliaryDefaultEffort.Inherit));
        var resolved = svc.Resolve("t1", primary: null);
        Assert.Equal(new AuxiliaryRoute("yaml-p", "yaml-m"), resolved.Route);
        Assert.Equal("medium", resolved.RequestedEffort);
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersAuxiliaryModelOptIn()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-auxiliary-model"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-auxiliary-model/slot"));
    }
}
