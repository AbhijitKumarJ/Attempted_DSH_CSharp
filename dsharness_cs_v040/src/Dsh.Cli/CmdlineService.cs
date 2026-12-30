using Cordis.Net;
using Dsh.Sdk.App;

namespace Dsh.Cli;

public sealed class CmdlineService(
    IReadOnlyList<string> args,
    Func<int, Task> requestExitAsync,
    IAppReady ready,
    EofNotifyingTextReader stdinReader) : ICmdlineArgs
{
    public IReadOnlyList<string> Args { get; } = args;
    public IAppReady Ready { get; } = ready;

    public void RequestExit(int exitCode) => _ = requestExitAsync(exitCode);

    public Task RequestExitAsync(int exitCode) => requestExitAsync(exitCode);

    /// <summary>
    /// Binds stdin EOF to bounded successful shutdown once the profile commits readiness.
    /// Safe with stdio protocol readers because it observes the shared EOF decorator.
    /// </summary>
    public void ExitOnStdinEnd(HarnessContext ctx, string effectLabel)
    {
        IDisposable? eofSub = null;
        var readySub = Ready.OnReady(() =>
        {
            eofSub = stdinReader.OnEof(() => _ = requestExitAsync(0));
        });

        ctx.Effect(() =>
        {
            readySub.Dispose();
            eofSub?.Dispose();
            return ValueTask.CompletedTask;
        }, effectLabel);
    }
}

public static class CmdlineKeys
{
    public static readonly ServiceKey<CmdlineService> Args = new("cmdlineArgs");
    public static readonly ServiceKey<IAppReady> Ready = new("appReady");
    public static readonly ServiceKey<Func<int, Task>> AppExit = new("appExit");
}
