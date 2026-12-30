using System.IO.Pipes;
using System.Text;
using Cordis.Net.Loader;
using Dsh.Cli;
using Xunit;

namespace Dsh.Cli.Tests;

public sealed class ProcessShutdownTests
{
    [Fact]
    public async Task ShutdownAsync_CoalescesConcurrentRequests_AndDisposesOnce()
    {
        var disposeCalls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedCodes = new List<int>();
        var forcedCodes = new List<int>();

        using var shutdown = new ProcessShutdown(
            dispose: async () =>
            {
                Interlocked.Increment(ref disposeCalls);
                await gate.Task;
            },
            forceExit: forcedCodes.Add,
            complete: completedCodes.Add,
            timeoutMs: 2_000);

        var t1 = shutdown.ShutdownAsync(0);
        var t2 = shutdown.ShutdownAsync(0);

        gate.SetResult();
        await Task.WhenAll(t1, t2);

        Assert.Equal(1, disposeCalls);
        Assert.Equal(new[] { 0 }, completedCodes);
        Assert.Empty(forcedCodes);
        Assert.Equal(0, await shutdown.WhenCompleted);
    }

    [Fact]
    public async Task Interrupt_SecondSignalWhileDisposing_EscalatesImmediatelyToForceExit()
    {
        var stuckDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forcedCodes = new List<int>();
        var completedCodes = new List<int>();

        using var shutdown = new ProcessShutdown(
            dispose: () => stuckDispose.Task,
            forceExit: forcedCodes.Add,
            complete: completedCodes.Add,
            timeoutMs: 5_000);

        shutdown.Interrupt(0);
        Assert.True(shutdown.IsShuttingDown);
        Assert.Empty(forcedCodes);

        shutdown.Interrupt(130);
        Assert.Equal(new[] { 130 }, forcedCodes);
        Assert.Empty(completedCodes);
        Assert.Equal(130, await shutdown.WhenCompleted);
    }

    [Fact]
    public async Task Interrupt_DuringStuckNormalShutdown_EscalatesOnFirstCtrlC()
    {
        var stuckDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forcedCodes = new List<int>();

        using var shutdown = new ProcessShutdown(
            dispose: () => stuckDispose.Task,
            forceExit: forcedCodes.Add,
            complete: _ => { },
            timeoutMs: 5_000);

        _ = shutdown.ShutdownAsync(0);
        shutdown.Interrupt(130);

        Assert.Equal(new[] { 130 }, forcedCodes);
        Assert.Equal(130, await shutdown.WhenCompleted);
    }

    [Fact]
    public async Task Shutdown_ExceedingGraceTimeout_ForcesExit()
    {
        var neverEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forcedCodes = new List<int>();
        var errors = new List<string>();

        using var shutdown = new ProcessShutdown(
            dispose: () => neverEnds.Task,
            forceExit: forcedCodes.Add,
            complete: _ => { },
            writeError: errors.Add,
            timeoutMs: 80);

        shutdown.Interrupt(0);

        var exitCode = await shutdown.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, exitCode);
        Assert.Equal(new[] { 0 }, forcedCodes);
        Assert.Contains(errors, e => e.Contains("timed out", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EofNotifyingTextReader_PreservesFrames_AndTriggersSingleFlightEofShutdown()
    {
        using var pipeOut = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pipeIn = new AnonymousPipeClientStream(PipeDirection.In, pipeOut.GetClientHandleAsString());

        var reader = new EofNotifyingTextReader(new StreamReader(pipeIn, Encoding.UTF8));
        var eofCount = 0;

        using var shutdown = new ProcessShutdown(
            dispose: () => Task.CompletedTask,
            forceExit: _ => { },
            complete: _ => { },
            timeoutMs: 1_000);

        reader.OnEof(() =>
        {
            Interlocked.Increment(ref eofCount);
            _ = shutdown.ShutdownAsync(0);
        });

        await using (var writer = new StreamWriter(pipeOut, new UTF8Encoding(false)) { AutoFlush = true })
        {
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        }

        var line1 = await reader.ReadLineAsync();
        Assert.Contains("initialize", line1);
        Assert.Equal(0, eofCount);

        var eofLine = await reader.ReadLineAsync();
        Assert.Null(eofLine);
        Assert.Equal(1, eofCount);
        Assert.Equal(0, await shutdown.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(new[] { "--help" }, CliMode.Help, "", new string[0])]
    [InlineData(new[] { "--version" }, CliMode.Version, "", new string[0])]
    [InlineData(new[] { "--profile", "acp", "--help" }, CliMode.Profile, "acp", new[] { "--help" })]
    [InlineData(new[] { "web", "--port", "8080" }, CliMode.Profile, "web", new[] { "--port", "8080" })]
    [InlineData(new[] { "headless", "--", "--", "literal" }, CliMode.Profile, "headless", new[] { "--", "literal" })]
    public void CliArgs_EnforcesPassThroughBoundary(
        string[] argv,
        CliMode expectedMode,
        string expectedProfile,
        string[] expectedAppArgs)
    {
        var inv = CliArgs.Parse(argv);
        Assert.Equal(expectedMode, inv.Mode);
        Assert.Equal(expectedProfile, inv.Profile);
        Assert.Equal(expectedAppArgs, inv.AppArgs);
    }

    [Fact]
    public void CliArgs_RejectsRepeatedProfileAndReservedDesktop()
    {
        Assert.Throws<ArgumentException>(() => CliArgs.Parse(["acp", "--profile", "web"]));
        Assert.Throws<ArgumentException>(() => CliArgs.Parse(["--profile", "desktop"]));
        Assert.Throws<ArgumentException>(() => CliArgs.Parse(["--profile", "acp", "--dump-config", "--help"]));
    }

    [Fact]
    public async Task BootFailure_ReleasesGates_AndCompletesWithoutForcedExit()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"dsh-cli-boot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);

        try
        {
            var forced = new List<int>();
            var completed = new List<int>();
            using var stdin = new StringReader(string.Empty);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            // Empty catalog makes every profile row fail during mounting.
            var run = ProfileBootRunner.RunAsync(
                ["sdk-minimal"],
                new CliHostOptions(
                    Version: "test",
                    DshHomeOverride: tempHome,
                    Stdin: stdin,
                    Stdout: stdout,
                    Stderr: stderr,
                    ForceExit: forced.Add,
                    CompleteExit: completed.Add,
                    InstallOsSignals: false,
                    InstallFailLoud: false,
                    CatalogOverride: new PluginCatalog()));

            var code = await run.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, code);
            Assert.Empty(forced);
            Assert.Equal(new[] { 1 }, completed);
        }
        finally
        {
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AppReady_Commit_ContainsThrowingListeners()
    {
        var ready = new AppReadyGate();
        var observed = false;
        ready.OnReady(() => throw new InvalidOperationException("bad listener"));
        ready.OnReady(() => observed = true);

        ready.Commit();

        Assert.True(observed);
    }
}
