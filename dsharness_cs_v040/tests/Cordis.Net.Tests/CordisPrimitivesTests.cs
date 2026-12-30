using Cordis.Net;
using Xunit;

namespace Cordis.Net.Tests;

public sealed class CordisPrimitivesTests
{
    [Fact]
    public void CordisException_ExposesCodeAndMessage()
    {
        var ex = new CordisException(CordisErrorCode.MissingInjection, "missing svc");
        Assert.Equal(CordisErrorCode.MissingInjection, ex.Code);
        Assert.Equal("missing svc", ex.Message);
    }

    [Fact]
    public async Task EffectHandle_IsSingleShotAndConcurrentCallersAwaitSameRun()
    {
        var tcs = new TaskCompletionSource();
        var calls = 0;
        var handle = new EffectHandle(async () =>
        {
            Interlocked.Increment(ref calls);
            await tcs.Task;
        }, "test-effect");

        var first = handle.DisposeAsync().AsTask();
        var second = handle.DisposeAsync().AsTask();
        Assert.Equal(1, calls);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        tcs.SetResult();
        await Task.WhenAll(first, second);
        await handle.DisposeAsync();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task EffectTransaction_RollsBackInLifoOrderAndAggregatesErrors()
    {
        var log = new List<string>();
        var tx = new EffectTransaction();
        tx.Add(() => log.Add("first"));
        tx.Add(() => throw new InvalidOperationException("boom-2"));
        tx.Add(async () =>
        {
            await Task.Yield();
            log.Add("third");
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await tx.RollbackAsync());
        Assert.Equal("boom-2", ex.Message);
        Assert.Equal(["third", "first"], log);

        var tx2 = new EffectTransaction();
        tx2.Add(() => throw new InvalidOperationException("e1"));
        tx2.Add(() => throw new ArgumentException("e2"));
        var agg = await Assert.ThrowsAsync<AggregateException>(async () => await tx2.RollbackAsync());
        Assert.Equal(2, agg.InnerExceptions.Count);
    }
}
