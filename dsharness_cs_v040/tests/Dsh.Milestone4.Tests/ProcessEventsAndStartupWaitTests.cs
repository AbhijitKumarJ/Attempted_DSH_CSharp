using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.Milestone4.Tests;

public sealed class ProcessEventsAndStartupWaitTests
{
    [Fact]
    public void ProcessEventRecorder_TracksLatestEventUntilUnloading_AndSanitizesNewlines()
    {
        var unloading = false;
        var recorder = new ProcessEventRecorder(() => unloading);
        Assert.Null(recorder.LastEvent);

        recorder.Record("uncaught exception", new InvalidOperationException("boom\nsecond line"));
        Assert.Equal("uncaught exception: boom", recorder.LastEvent?.Description);

        unloading = true;
        recorder.Record("SIGTERM");
        Assert.Equal("uncaught exception: boom", recorder.LastEvent?.Description);
    }

    [Fact]
    public async Task StartupWaiter_ReturnsImmediatelyWhenEmpty_WaitsWhenRegistered_AndTimesOutGracefully()
    {
        var waiter = new StartupWaiter(defaultWaitMs: 5000);
        await waiter.WaitAsync(); // immediate

        var gate = new TaskCompletionSource();
        waiter.Register(gate.Task);
        var waitTask = waiter.WaitAsync(timeoutMs: 30);
        await waitTask; // times out cleanly without throwing

        gate.SetResult();
        await waiter.WaitAsync(timeoutMs: 100);
    }
}
