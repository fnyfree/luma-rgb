namespace Luma.Core.Hardware;

// One tracker per physical writer, shared by all its zones. Only successful
// animation transfers enter the estimator. Inter-frame gaps would include our
// own scheduling delays and would make the next estimate grow indefinitely.
internal sealed class TransferCadence(bool board = false)
{
    private readonly int[] _samples = new int[8];
    private int _used, _period;
    internal bool Board => board;
    internal int PeriodMs => Volatile.Read(ref _period);

    internal void Measure(TimeSpan elapsed)
    {
        // A single stall (wake, antivirus, driver reload) cannot slow down
        // every subsequent frame. Ignore no-op transfers and use the upper
        // quartile of each full batch, with a little room for scheduling.
        if (elapsed.Ticks <= 0) return;
        _samples[_used++] = (int)Math.Min(250, Math.Ceiling(elapsed.TotalMilliseconds));
        if (_used != _samples.Length) return;
        _used = 0;
        _samples.AsSpan().Sort();
        int ms = _samples[5];
        // Pacing a whole board also sets the sampling windows for RAM and
        // graphics. If the middle of the batch is already spread out, its
        // upper quartile includes some scheduling slack. Keep at least
        // two milliseconds of padding before applying the existing cap.
        int spread = Board ? ms - _samples[2] : 0;
        int recommended = Math.Min(165, ms + Math.Max(2, ms / 12 - spread));
        if (_period == 0 || Math.Abs(recommended - _period) >= Math.Max(3, _period / 12))
            Volatile.Write(ref _period, recommended);
    }
}
