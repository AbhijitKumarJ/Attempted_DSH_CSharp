using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Dsh.Sdk.Client;

public static partial class ProcessTeardownLadder
{
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int PosixKill(int pid, int sig);

    private const int SigTerm = 15;

    public static async Task DisposeProcessAsync(
        Process child,
        int eofGraceMs = 6_000,
        int graceMs = 3_000)
    {
        if (child.HasExited) return;

        // Stage 1: Close stdin (EOF) so sdk-app-startup performs cooperative flush and exit 0.
        try { child.StandardInput.Close(); } catch { }

        if (await WaitForExitWithinAsync(child, eofGraceMs).ConfigureAwait(false))
            return;

        // Stage 2: POSIX SIGTERM on Linux/macOS (Windows skips directly to Stage 3).
        if (!OperatingSystem.IsWindows() && !child.HasExited)
        {
            try { PosixKill(child.Id, SigTerm); } catch { }
            if (await WaitForExitWithinAsync(child, graceMs).ConfigureAwait(false))
                return;
        }

        // Stage 3: Force-kill entire process tree and await genuine OS exit.
        if (!child.HasExited)
        {
            try { child.Kill(entireProcessTree: true); } catch { }
            await WaitForExitWithinAsync(child, graceMs).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForExitWithinAsync(Process child, int timeoutMs)
    {
        if (child.HasExited) return true;
        using var cts = new CancellationTokenSource(Math.Max(0, timeoutMs));
        try
        {
            await child.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return child.HasExited;
        }
    }
}
