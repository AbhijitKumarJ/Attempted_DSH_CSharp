using System.Text.Json;
using Dsh.Ptc.Runtime;
using Dsh.Ptc.Runtime.Node;
using Xunit;

namespace Dsh.Ptc.Tests;

public sealed class PtcImageAndInspectableValueTests
{
    [Fact]
    public void PtcImage_And_InspectableValue_PreserveImmutableFields()
    {
        var img = new PtcImage("/tmp/a.png", "att-1", "image/png");
        Assert.Equal("/tmp/a.png", img.Path);
        Assert.Equal("att-1", img.AttachmentId);
        Assert.Equal("image/png", img.MediaType);

        var json = JsonDocument.Parse("""{"ok":true}""").RootElement.Clone();
        var inspectable = new PtcInspectableValue(json, "Summary: OK");
        Assert.True(inspectable.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("Summary: OK", inspectable.Text);
    }

    [Fact]
    public void NodeApiPolicy_DefaultsOpenForBackCompat_AndRestrictsGlobalsWhenDisabled()
    {
        var defaultConfig = new NodePtcRuntimeConfig();
        Assert.False(defaultConfig.DisableNodeApi);

        Assert.Equal(["setTimeout", "clearTimeout", "setInterval", "clearInterval"], NodeApiPolicy.SafeTimerGlobals);
        Assert.Contains("disableNodeApi", NodeApiPolicy.DisabledImportMessage("node:fs"));
        Assert.Contains("node:fs", NodeApiPolicy.DisabledImportMessage("node:fs"));

        var open = NodeApiPolicy.AllowedGlobals(disableNodeApi: false);
        Assert.Null(open); // null = inherit full host globals

        var sealedGlobals = NodeApiPolicy.AllowedGlobals(disableNodeApi: true);
        Assert.NotNull(sealedGlobals);
        Assert.Equal(NodeApiPolicy.SafeTimerGlobals, sealedGlobals!);
    }
}
