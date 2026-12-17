using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

// A single owner submits reports in wire order. A fresh manual-reset event and
// separate pinned storage for each outstanding I/O keep the USB endpoint busy
// while the worker sleeps. Never queue across a frame boundary.
internal sealed class HidWriteWindow : IDisposable
{
    internal const int Depth = 32;
    private readonly int _size;
    private readonly bool _header;
    // A driver that ignores CancelIoEx would hang an unbounded drain and with it the
    // whole shutdown. Retired windows are never reused: their pinned buffers stay
    // valid for the kernel, and Reclaim frees them once every stuck operation has
    // completed. Windows still stuck also count against a reopen limit, so one
    // wedged controller cannot accumulate unbounded pinned memory.
    private const int DrainMilliseconds = 2000, PendingLimit = 3;
    private static readonly List<HidWriteWindow> _retired = [];
    private readonly byte[] _data;
    private readonly NativeOverlapped[] _ops;
    private readonly EventWaitHandle[] _events;
    private readonly nint[] _handles;
    private readonly nint _start;
    private int _issued;
    internal bool Usable { get; private set; } = true;

    // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER
    // and ERROR_INVALID_USER_BUFFER explicitly reject this submission type.
    internal static bool RejectsQueuedWrites(int hresult) => hresult is 1 or 50 or 87 or 1784;

    internal HidWriteWindow(bool header = false)
    {
        _header = header;
        _size = header ? AuraProtocol.Size : TrccProtocol.Block + 1;
        int slots = header ? 5 : Depth;
        _data = GC.AllocateArray<byte>(_size * slots, pinned: true);
        _ops = GC.AllocateArray<NativeOverlapped>(slots, pinned: true);
        _events = new EventWaitHandle[slots];
        _handles = new nint[slots];
        _start = Marshal.UnsafeAddrOfPinnedArrayElement(_data, 0);
        try
        {
            for (int i = 0; i < slots; i++)
            {
                _events[i] = new EventWaitHandle(false, EventResetMode.ManualReset);
                // Aura shares an overlapped FileStream with the handshake. A tagged
                // event routes this native operation only to our event, never to
                // the runtime's completion port (GetQueuedCompletionStatus).
                _handles[i] = _events[i].SafeWaitHandle.DangerousGetHandle() | (header ? 1 : 0);
            }
        }
        catch { Dispose(); throw; }
    }

    // Frees every retired window whose stuck operations have all completed. Runs on
    // each frame, serial ones included, so completed windows never linger.
    internal static void Reclaim() => ReclaimCore();

    // A queued window may open when the retire limit has room. While it does not,
    // Display simply uses the serial path and retries grouping on a later frame:
    // local throttling, never a device verdict.
    internal static bool HasRoom()
    {
        lock (_retired) return _retired.Count < PendingLimit;
    }

    // Each stuck operation signals its event as the driver finally completes it.
    // Once every event of a retired window has fired, its resources are released.
    private static void ReclaimCore()
    {
        lock (_retired)
        {
            for (int i = _retired.Count - 1; i >= 0; i--)
            {
                var window = _retired[i];
                bool done = true;
                for (int j = 0; done && j < window._issued; j++) done = window._events[j].WaitOne(0);
                if (!done) continue;
                _retired.RemoveAt(i);
                window.Release();
            }
        }
    }

    // Stage a single channel in order. Do not queue its final apply packet.
    // The caller sends that through its usual stream only after every staged
    // operation completed, so a refused batch can be replayed from offset zero.
    internal int StageHeader(SafeFileHandle file, AuraZone zone, Rgb color, CancellationToken cancellation)
    {
        if (!_header || !Usable || zone.IsBoard || zone.DirectChannel >= 4 || zone.LedCount is < 41 or > 240)
            throw new InvalidOperationException();
        int led = 0;
        while (zone.LedCount - led > 20)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = Math.Min(_ops.Length, (zone.LedCount - led - 1) / 20);
            for (int i = 0; i < count; i++)
                led += AuraProtocol.Fill(_data.AsSpan(i * _size, _size), zone, led, color);
            WriteGroup(file, count);
        }
        return led;
    }

    internal void Send(SafeFileHandle file, ReadOnlySpan<byte> frame, CancellationToken cancellation, int depth = Depth)
    {
        if (_header || !Usable) throw new InvalidOperationException();
        if (depth is < 1 or > Depth) throw new ArgumentOutOfRangeException(nameof(depth));
        if (frame.Length != TrccProtocol.FrameBytes) throw new InvalidDataException("屏幕画面长度错误。");
        long deadline = Environment.TickCount64 + 3500;
        for (int offset = 0; offset < frame.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Environment.TickCount64 > deadline) throw new IOException("水冷屏响应超时。", 258);
            int count = Math.Min(depth, (frame.Length - offset) / TrccProtocol.Block);
            for (int i = 0; i < count; i++)
            {
                frame.Slice(offset, TrccProtocol.Block).CopyTo(_data.AsSpan(i * _size + 1));
                offset += TrccProtocol.Block;
            }
            WriteGroup(file, count);
        }
    }

    private void WriteGroup(SafeFileHandle file, int count)
    {
        int posted = 0;
        try
        {
            while (posted < count)
            {
                int pos = posted * _size;
                _ops[posted] = new NativeOverlapped { EventHandle = _handles[posted] };
                // WriteFile resets OVERLAPPED.hEvent on submission. Each slot
                // has a distinct manual event and its prior write has drained.
                // Avoid a second kernel transition for every report.
                if (!WriteFile(file, _start + pos, (uint)_size, 0, ref _ops[posted]) &&
                    Marshal.GetLastWin32Error() is int code and not 997)
                    throw new IOException("USB 传输中断。", code);
                posted++;
            }
            // Wait once, then check every preceding result without blocking.
            // An incomplete earlier operation also forces the conservative path.
            for (int i = posted - 1; i >= 0; i--)
            {
                if (!GetOverlappedResultEx(file, ref _ops[i], out uint length, i == posted - 1 ? 650u : 0u, false))
                {
                    int error = Marshal.GetLastWin32Error();
                    throw new IOException($"USB 未完成传输（{error}）。", error);
                }
                // A short write is an incomplete transfer, not a refusal of queued
                // reports: reconnect serially for this frame but never latch.
                if (length != _size) throw new IOException("USB 数据长度不匹配。", 996);
            }
            posted = 0;
        }
        finally
        {
            // CancelIoEx is only a request. Drain every issued operation with a
            // bounded wait before the slots may be reused; one that never
            // completes retires this window instead of hanging shutdown.
            for (int i = 0; i < posted; i++) CancelIoEx(file, ref _ops[i]);
            long budget = Environment.TickCount64 + DrainMilliseconds;
            for (int i = 0; i < posted && Usable; i++)
            {
                int left = (int)Math.Max(0, budget - Environment.TickCount64);
                if (!GetOverlappedResultEx(file, ref _ops[i], out _, (uint)left, false) &&
                    Marshal.GetLastWin32Error() is 258 or 996)
                {
                    Usable = false;
                    _issued = posted;
                    lock (_retired) _retired.Add(this);
                }
            }
            GC.KeepAlive(this);
        }
    }

    private void Release()
    {
        foreach (var signal in _events) signal?.Dispose();
    }

    public void Dispose()
    {
        // A retired window keeps its events until Reclaim sees every operation done.
        if (!Usable) return;
        Usable = false;
        Release();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle file, nint buffer, uint size, nint used, ref NativeOverlapped io);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle file, ref NativeOverlapped io, out uint bytes,
        uint milliseconds, bool alertable);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, ref NativeOverlapped io);
}
