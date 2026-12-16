using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Services;

// Auto-reset timer for a single output owner. No spin loop or
// system timer-resolution change. A failed arm uses the caller's normal wait.
internal sealed class FrameAlarm : WaitHandle
{
    private readonly RegisteredWaitHandle? _registration;
    internal FrameAlarm(WaitOrTimerCallback? pulse = null, object? target = null)
    {
        const uint highResolution = 2, synchronizeAndModify = 0x100002;
        SafeWaitHandle = CreateWaitableTimerExW(0, 0, highResolution, synchronizeAndModify);
        if (!SafeWaitHandle.IsInvalid && pulse != null)
            _registration = ThreadPool.UnsafeRegisterWaitForSingleObject(this,
                pulse, target, Timeout.Infinite, false);
    }

    internal bool Start(TimeSpan delay)
    {
        long due = -Math.Max(1, delay.Ticks);
        return !SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false);
    }

    internal void Stop()
    {
        if (!SafeWaitHandle.IsInvalid) CancelWaitableTimer(SafeWaitHandle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _registration?.Unregister(null);
        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        nint callback, nint argument, bool resume);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CancelWaitableTimer(SafeWaitHandle timer);
}
