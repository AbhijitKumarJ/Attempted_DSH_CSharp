using System.Runtime.InteropServices;

namespace Dsh.Cli;

/// <summary>
/// Deduplicated OS signal registration: SIGINT maps to exit 130 and SIGTERM to 0, and the
/// console cancel fallback is only wired when PosixSignal.SIGINT is unavailable.
/// </summary>
public sealed class PosixSignalHost : IDisposable
{
    private readonly List<PosixSignalRegistration> _registrations = [];
    private ConsoleCancelEventHandler? _cancelFallback;
    private int _disposed;

    public static PosixSignalHost Install(Action<int> onInterrupt)
    {
        var host = new PosixSignalHost();

        var sigIntRegistered = host.TryRegister(PosixSignal.SIGINT, () => onInterrupt(130));
        host.TryRegister(PosixSignal.SIGTERM, () => onInterrupt(0));

        if (!sigIntRegistered)
        {
            host._cancelFallback = (_, e) =>
            {
                e.Cancel = true;
                onInterrupt(130);
            };
            Console.CancelKeyPress += host._cancelFallback;
        }

        return host;
    }

    private bool TryRegister(PosixSignal signal, Action handler)
    {
        try
        {
            var reg = PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                handler();
            });
            _registrations.Add(reg);
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var reg in _registrations)
        {
            try { reg.Dispose(); } catch { }
        }
        _registrations.Clear();

        if (_cancelFallback is not null)
        {
            Console.CancelKeyPress -= _cancelFallback;
            _cancelFallback = null;
        }
    }
}
