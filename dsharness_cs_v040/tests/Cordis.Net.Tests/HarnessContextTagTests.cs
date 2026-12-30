using Cordis.Net;
using Xunit;

namespace Cordis.Net.Tests;

public sealed class HarnessContextTagTests
{
    [Fact]
    public void WithTag_ReturnsNewContextWithoutMutatingParent()
    {
        var root = new HarnessContext();
        var key = new object();

        var tagged = root.WithTag(key, "alpha");
        var overridden = tagged.WithTag(key, "beta");

        Assert.NotSame(root, tagged);
        Assert.NotSame(tagged, overridden);

        Assert.False(root.TryGetTag<string>(key, out var rootVal));
        Assert.Null(rootVal);

        Assert.True(tagged.TryGetTag<string>(key, out var taggedVal));
        Assert.Equal("alpha", taggedVal);

        Assert.True(overridden.TryGetTag<string>(key, out var overriddenVal));
        Assert.Equal("beta", overriddenVal);
    }

    [Fact]
    public void WithTag_PreservesTagsAcrossIsolate()
    {
        var key1 = new object();
        var key2 = new object();
        var tagged = new HarnessContext()
            .WithTag(key1, 42)
            .WithTag(key2, "scope-a");

        var isolated = tagged.Isolate("svc");
        var furtherTagged = isolated.WithTag(key2, "scope-b");

        Assert.True(isolated.TryGetTag<int>(key1, out var v1));
        Assert.Equal(42, v1);
        Assert.True(isolated.TryGetTag<string>(key2, out var v2));
        Assert.Equal("scope-a", v2);

        Assert.True(furtherTagged.TryGetTag<string>(key2, out var v3));
        Assert.Equal("scope-b", v3);
        Assert.True(tagged.TryGetTag<string>(key2, out var origV2));
        Assert.Equal("scope-a", origV2);
    }

    [Fact]
    public async Task WithTag_PreservesTagsAcrossMountedChildPluginContext()
    {
        var key = new object();
        var tagged = new HarnessContext().WithTag(key, "parent-scope");
        HarnessContext? childCtx = null;

        var fiber = tagged.Plugin("child", [], ctx =>
        {
            childCtx = ctx;
        });

        await fiber.AwaitAsync();

        Assert.NotNull(childCtx);
        Assert.True(childCtx!.TryGetTag<string>(key, out var val));
        Assert.Equal("parent-scope", val);

        var childTagged = childCtx.WithTag(key, "child-scope");
        Assert.True(childTagged.TryGetTag<string>(key, out var childVal));
        Assert.Equal("child-scope", childVal);
        Assert.True(tagged.TryGetTag<string>(key, out var parentVal));
        Assert.Equal("parent-scope", parentVal);
    }

    [Fact]
    public void TryGetTag_ReturnsFalseForMissingOrMismatchedType()
    {
        var missingKey = new object();
        var presentKey = new object();
        var tagged = new HarnessContext().WithTag(presentKey, 123);

        Assert.False(tagged.TryGetTag<int>(missingKey, out var missingVal));
        Assert.Equal(0, missingVal);

        Assert.False(tagged.TryGetTag<string>(presentKey, out var mismatchedVal));
        Assert.Null(mismatchedVal);
    }

    private sealed class DummyOptionalService(string id)
    {
        public string Id { get; } = id;
    }

    [Fact]
    public async Task TryGet_ReturnsNullWhenAbsentOrInactive_AndResolvesWhenActive()
    {
        var svcKey = new ServiceKey<DummyOptionalService>("optSvc");
        var root = new HarnessContext();

        Assert.Null(root.TryGet(svcKey));

        var available = false;
        var providerFiber = root.Plugin("provider", [], ctx =>
        {
            ctx.Provide(svcKey, new DummyOptionalService("main"), () => available);
        });
        await providerFiber.AwaitAsync();

        // Unavailable according to availabilityCheck -> TryGet returns null.
        Assert.Null(root.TryGet(svcKey));

        available = true;
        var resolved = root.TryGet(svcKey);
        Assert.NotNull(resolved);
        Assert.Equal("main", resolved!.Id);

        // Consumer fiber without Inject can use TryGet, while Get still enforces Inject.
        DummyOptionalService? fromConsumer = null;
        var consumerFiber = root.Plugin("consumer", [], ctx =>
        {
            fromConsumer = ctx.TryGet(svcKey);
            Assert.Throws<CordisException>(() => ctx.Get(svcKey));
        });
        await consumerFiber.AwaitAsync();
        Assert.Same(resolved, fromConsumer);

        await providerFiber.DisposeAsync();
        Assert.Null(root.TryGet(svcKey));
    }

    [Fact]
    public async Task TryGet_RespectsIsolate_AndResolvesOwnProvisionsDuringLoad()
    {
        var svcKey = new ServiceKey<DummyOptionalService>("optSvc");
        var root = new HarnessContext();

        await root.Plugin("global-provider", [], ctx =>
        {
            ctx.Provide(svcKey, new DummyOptionalService("global"));
        }).AwaitAsync();

        var isolatedScope = root.Isolate("optSvc");
        Assert.Null(isolatedScope.TryGet(svcKey));

        await isolatedScope.Plugin("isolated-provider", [], ctx =>
        {
            ctx.Provide(svcKey, new DummyOptionalService("isolated"));
            // Own provision is visible via TryGet even while Loading.
            Assert.Equal("isolated", ctx.TryGet(svcKey)?.Id);
        }).AwaitAsync();

        Assert.Equal("global", root.TryGet(svcKey)?.Id);
        Assert.Equal("isolated", isolatedScope.TryGet(svcKey)?.Id);

        await root.Fiber.DisposeAsync();
    }
}
