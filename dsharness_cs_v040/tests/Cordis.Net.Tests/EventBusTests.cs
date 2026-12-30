using Cordis.Net;
using Xunit;

namespace Cordis.Net.Tests;

public sealed class EventBusTests
{
    private sealed record ScopeCarrier(string Tag) : IFilterCarrier
    {
        public bool Matches(HarnessContext listenerContext) => listenerContext.Fiber.Name == Tag;
    }

    [Fact]
    public async Task Emit_IsolatesListenerExceptions()
    {
        var root = new HarnessContext();
        var evt = new EventKey<string>("demo/emit");
        var seen = new List<string>();
        var errors = new List<Exception>();

        await root.Plugin("p1", [], ctx =>
        {
            ctx.On(evt, (Action<string>)(_ => throw new InvalidOperationException("listener-1-failed")));
            ctx.On(evt, msg => seen.Add($"p1:{msg}"));
        }).AwaitAsync();

        root.Events.Emit(evt, "hello", onError: errors.Add);

        Assert.Single(errors);
        Assert.Equal("listener-1-failed", errors[0].Message);
        Assert.Equal(["p1:hello"], seen);
    }

    [Fact]
    public async Task ParallelAsync_AwaitsAllAndAggregatesMultipleFailures()
    {
        var root = new HarnessContext();
        var evt = new EventKey<int>("demo/parallel");
        var sum = 0;

        await root.Plugin("p1", [], ctx =>
        {
            ctx.On(evt, async n => { await Task.Yield(); Interlocked.Add(ref sum, n); });
            ctx.On(evt, async _ => { await Task.Yield(); throw new InvalidOperationException("f1"); });
            ctx.On(evt, async _ => { await Task.Yield(); throw new ArgumentException("f2"); });
        }).AwaitAsync();

        var agg = await Assert.ThrowsAsync<AggregateException>(() => root.Events.ParallelAsync(evt, 5));
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Equal(5, sum);
    }

    [Fact]
    public async Task ParallelAsync_ContinuesFanOutAndAggregatesSynchronousListenerExceptions()
    {
        var root = new HarnessContext();
        var evt = new EventKey<int>("demo/parallel-sync");
        var sum = 0;

        await root.Plugin("p1", [], ctx =>
        {
            ctx.On(evt, (Action<int>)(_ => throw new InvalidOperationException("sync-1")));
            ctx.On(evt, (Action<int>)(n => Interlocked.Add(ref sum, n)));
            ctx.On(evt, (Action<int>)(_ => throw new ArgumentException("sync-2")));
        }).AwaitAsync();

        var agg = await Assert.ThrowsAsync<AggregateException>(() => root.Events.ParallelAsync(evt, 5));
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Equal(5, sum);
    }

    [Fact]
    public async Task SerialAsync_And_Bail_ShortCircuitOnFirstTruthyResult()
    {
        var root = new HarnessContext();
        var asyncKey = new EventKey<string, string>("demo/serial");
        var syncKey = new EventKey<string, bool>("demo/bail");
        var calls = new List<string>();

        await root.Plugin("p1", [], ctx =>
        {
            ctx.On(asyncKey, s => { calls.Add("first"); return ValueTask.FromResult<string?>(null); });
            ctx.On(asyncKey, s => { calls.Add("second"); return ValueTask.FromResult<string?>($"hit:{s}"); });
            ctx.On(asyncKey, s => { calls.Add("third"); return ValueTask.FromResult<string?>("unreachable"); });

            ctx.OnBail(syncKey, _ => false);
            ctx.OnBail(syncKey, s => s == "ok");
            ctx.OnBail(syncKey, _ => throw new InvalidOperationException("should not run"));
        }).AwaitAsync();

        var serialResult = await root.Events.SerialAsync(asyncKey, "abc");
        Assert.Equal("hit:abc", serialResult);
        Assert.Equal(["first", "second"], calls);

        Assert.True(root.Events.Bail(syncKey, "ok"));
    }

    [Fact]
    public async Task WaterfallAsync_ThrowsWhenNextCalledTwice_AndSupportsPrepend()
    {
        var root = new HarnessContext();
        var key = new EventKey<string, string>("demo/wf");

        var p = root.Plugin("wf", [], ctx =>
        {
            ctx.On(key, async (input, next) => $"outer({await next()})");
            ctx.On(key, async (input, next) => $"prepended({await next()})", new EventOptions(Prepend: true));
        });
        await p.AwaitAsync();

        var ordered = await root.Events.WaterfallAsync(key, "x", () => ValueTask.FromResult("core"));
        Assert.Equal("prepended(outer(core))", ordered);

        var bad = root.Plugin("bad-wf", [], ctx =>
        {
            ctx.On(key, async (_, next) =>
            {
                _ = await next();
                return await next();
            });
        });
        await bad.AwaitAsync();

        var ex = await Assert.ThrowsAsync<CordisException>(
            async () => await root.Events.WaterfallAsync(key, "x", () => ValueTask.FromResult("core")));
        Assert.Equal(CordisErrorCode.NextCalledMultipleTimes, ex.Code);
    }

    [Fact]
    public async Task FilterCarrier_MatchesScopedAndGlobalListeners()
    {
        var root = new HarnessContext();
        var transformKey = new EventKey<string, string>("demo/transform");

        await root.Plugin("agent-a", [], ctx =>
        {
            ctx.On(transformKey, async (input, next) =>
            {
                if (input.Contains("blocked")) return "DENIED";
                return (await next()).ToUpperInvariant();
            });
        }).AwaitAsync();

        await root.Plugin("global-obs", [], ctx =>
        {
            ctx.On(transformKey, async (_, next) => $"[{await next()}]", new EventOptions(Global: true));
        }).AwaitAsync();

        var allowed = await root.Events.WaterfallAsync(transformKey, "hello", () => ValueTask.FromResult("hello"), new ScopeCarrier("agent-a"));
        var denied = await root.Events.WaterfallAsync(transformKey, "blocked cmd", () => ValueTask.FromResult("blocked cmd"), new ScopeCarrier("agent-a"));
        var otherScope = await root.Events.WaterfallAsync(transformKey, "hello", () => ValueTask.FromResult("hello"), new ScopeCarrier("agent-b"));

        Assert.Equal("[HELLO]", allowed);
        Assert.Equal("DENIED", denied);
        Assert.Equal("[hello]", otherScope);
    }
}
