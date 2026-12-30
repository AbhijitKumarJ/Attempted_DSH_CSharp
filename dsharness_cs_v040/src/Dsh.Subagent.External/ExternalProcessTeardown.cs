using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Dsh.Subagent.External;

public static partial class ExternalProcessTeardown
{
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int PosixKill(int pid, int sig);

    private const int SigTerm = 15;

    public static async ValueTask DisposeProcessAsync(
        Process process,
        int eofGraceMs = 4_000,
        int termGraceMs = 2_000,
        int killGraceMs = 2_000)
    {
        if (SafeHasExited(process)) return;

        // Stage 1: stdin EOF so cooperative children drain and exit cleanly.
        try { process.StandardInput.Close(); } catch { }
        if (await WaitForExitWithinAsync(process, eofGraceMs).ConfigureAwait(false)) return;

        // Stage 2: POSIX SIGTERM (Windows skips to tree kill).
        if (!OperatingSystem.IsWindows() && !SafeHasExited(process))
        {
            try { PosixKill(process.Id, SigTerm); } catch { }
            if (await WaitForExitWithinAsync(process, termGraceMs).ConfigureAwait(false)) return;
        }

        // Stage 3: force-kill entire tree and await genuine OS exit.
        if (!SafeHasExited(process))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (!await WaitForExitWithinAsync(process, killGraceMs).ConfigureAwait(false))
                throw new TimeoutException($"External subagent process {SafePid(process)} did not exit after forced termination.");
        }
    }

    private static async Task<bool> WaitForExitWithinAsync(Process process, int timeoutMs)
    {
        if (SafeHasExited(process)) return true;
        if (timeoutMs <= 0) return false;
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return SafeHasExited(process); }
        catch (InvalidOperationException) { return true; }
    }

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; } catch { return true; }
    }

    private static int SafePid(Process process)
    {
        try { return process.Id; } catch { return -1; }
    }
}
