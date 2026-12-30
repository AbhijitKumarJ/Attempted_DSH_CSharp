using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.AgentLoop.Tests;

public sealed class OutputCapAndRequestImagesTests
{
    [Fact]
    public void OutputCap_FitsWithinContextWindowMargin_AndRespectsFloor()
    {
        Assert.Equal(8192, OutputCap.Fit(8192, contextWindow: 100_000, inputTokens: 10_000));
        // room = 10_000, margin = min(32768, 2500) = 2500 -> fitted = 7500
        Assert.Equal(7500, OutputCap.Fit(16_384, contextWindow: 20_000, inputTokens: 10_000));
        // room tiny -> floor = min(1024, maxTokens)
        Assert.Equal(1024, OutputCap.Fit(8192, contextWindow: 2_000, inputTokens: 1_900));
        Assert.Equal(512, OutputCap.Fit(512, contextWindow: 2_000, inputTokens: 1_900));
    }

    [Fact]
    public void RequestImages_ComputesOffloadPrefixCountForBase64AndCountBudgets()
    {
        // 300 raw bytes -> 400 base64 bytes each
        var lengths = new[] { 300, 300, 300 };
        Assert.Equal(0, RequestImages.RequiredOffloadCount(lengths, maxImages: 3, maxBytes: null, isBase64: false));
        Assert.Equal(2, RequestImages.RequiredOffloadCount(lengths, maxImages: 1, maxBytes: null, isBase64: false));
        // base64 total = 1200, budget = 800 -> excess = 400 -> drop 1 (400 bytes)
        Assert.Equal(1, RequestImages.RequiredOffloadCount(lengths, maxImages: null, maxBytes: 800, isBase64: true));
    }
}
