using System.Diagnostics;
using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// PawnIO.Modules 0.2.11 ShortBusy sleeps for the main SMBus transfer
// and only spins on the brief completion check. A coarse Windows tick
// can otherwise turn each sub-millisecond sleep into a 15 ms wait.
internal sealed class PawnWait(Func<uint, uint> begin, Func<uint, uint> end) : IEneTiming
{
    internal const ulong Mode = 1;
    private const uint Period = 1;
    private bool _active, _precise;
    private int _transfers;
    private long _start;
    private readonly Lock _sync = new();
    private (bool, int, double) _last;
    public (bool Precise, int Transfers, double ElapsedMs) Last { get { lock (_sync) return _last; } }

    // Owned by the synchronous bus writer. No requests are held during
    // inter-frame delays, unchanged colors, conflict checks or tray idle.
    internal void Begin()
    {
        if (_active) throw new InvalidOperationException();
        _precise = begin(Period) == 0;
        _active = true;
        _transfers = 0;
        _start = Stopwatch.GetTimestamp();
    }

    internal void Transfer() => _transfers++;

    internal void End()
    {
        if (!_active) return;
        _active = false;
        double elapsed = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        if (_precise) end(Period);
        if (_transfers > 0)
            lock (_sync) _last = (_precise, _transfers, elapsed);
    }
}
