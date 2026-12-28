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
    // wedged controller cannot accumulate unbounded pinned memory. The LCD and Aura
    // each hold a single window, so each keeps its own list: one stuck controller
    // cannot spend the other's limit or turn that device serial.
    private const uint GroupMilliseconds = 650;
    private const int DrainMilliseconds = 2000, PendingLimit = 3;
    private static readonly List<HidWriteWindow> _retiredDisplays = [], _retiredHeaders = [];
    // Groups handed to a transport since the process started. Report-by-report writes
    // put the same bytes on the wire as a group, so desktop checks count submissions
    // to tell which path a connection really took.
    internal static int Groups;
    private readonly ITransport _transport;
    private bool _firstFinishesLast;
    private readonly byte[] _data;
    private readonly NativeOverlapped[] _ops;
    private readonly EventWaitHandle[] _events;
    private readonly nint[] _handles;
    private readonly nint _start;
    private WaitHandle[]? _signals;
    private int _issued;
    internal bool Usable { get; private set; } = true;

    private List<HidWriteWindow> Retired => _header ? _retiredHeaders : _retiredDisplays;

    // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER
    // and ERROR_INVALID_USER_BUFFER explicitly reject this submission type.
    internal static bool RejectsQueuedWrites(int hresult) => hresult is 1 or 50 or 87 or 1784;

    // ERROR_TIMEOUT left a report pending when the budget of its group ended and
    // ERROR_BAD_LENGTH transferred only part of one. Neither says the controller
    // refuses queued reports. The final packet of a frame is the only one that
    // applies it, so once every issued operation has completed the caller may send
    // the frame again report by report instead of reconnecting.
    internal static bool IncompleteTransfer(int hresult) => hresult is 258 or 24;
    internal static bool ReplaysSerially(int hresult) => RejectsQueuedWrites(hresult) || IncompleteTransfer(hresult);

    internal HidWriteWindow(bool header = false) : this(new Kernel(), header) { }

    internal HidWriteWindow(ITransport transport, bool header = false)
    {
        _transport = transport;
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
    internal static void Reclaim()
    {
        Reclaim(_retiredDisplays);
        Reclaim(_retiredHeaders);
    }

    // A queued window may open when its own device's retire list has room. While it
    // does not, that device simply uses the serial path and retries grouping on a
    // later frame: local throttling, never a device verdict. Only the single owner
    // of that device ever adds to its list, so the limit is exact.
    internal static bool HasRoom(bool header = false)
    {
        var retired = header ? _retiredHeaders : _retiredDisplays;
        lock (retired) return retired.Count < PendingLimit;
    }

    // Each stuck operation signals its event as the driver finally completes it.
    // Once every event of a retired window has fired, its resources are released.
    private static void Reclaim(List<HidWriteWindow> retired)
    {
        lock (retired)
        {
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                var window = retired[i];
                bool done = true;
                for (int j = 0; done && j < window._issued; j++) done = window._events[j].WaitOne(0);
                if (!done) continue;
                retired.RemoveAt(i);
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
            WriteGroup(file, count, cancellation);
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
            WriteGroup(file, count, cancellation);
        }
    }

    // One budget covers the whole group. Every report is settled in wire order, but
    // none is judged by a zero wait: a driver may complete a later report first, so
    // an earlier one simply waits for its turn with whatever budget is left. The
    // caller's token ends a wait at once.
    private void WriteGroup(SafeFileHandle file, int count, CancellationToken cancellation)
    {
        Interlocked.Increment(ref Groups);
        int posted = 0, lastPending = -1;
        try
        {
            while (posted < count)
            {
                int pos = posted * _size;
                _ops[posted] = new NativeOverlapped { EventHandle = _handles[posted] };
                // WriteFile resets OVERLAPPED.hEvent on submission. Each slot
                // has a distinct manual event and its prior write has drained.
                // Avoid a second kernel transition for every report.
                if (!_transport.Submit(file, _start + pos, (uint)_size, ref _ops[posted], out int code))
                    throw new IOException("USB 传输中断。", code);
                if (code == 997) lastPending = posted; // ERROR_IO_PENDING
                posted++;
            }
            Settle(posted, _size, Environment.TickCount64 + GroupMilliseconds,
                (window: this, file, lastPending, cancellation), static (batch, slot, wait) =>
                    batch.window.Await(batch.file, slot, wait, batch.lastPending, batch.cancellation));
            posted = 0;
        }
        finally
        {
            // CancelIoEx is only a request. Drain every issued operation with a
            // bounded wait before the slots may be reused; one that never
            // completes retires this window instead of hanging shutdown.
            for (int i = 0; i < posted; i++) _transport.Cancel(file, ref _ops[i]);
            long budget = Environment.TickCount64 + DrainMilliseconds;
            for (int i = 0; i < posted && Usable; i++)
            {
                int left = (int)Math.Max(0, budget - Environment.TickCount64);
                if (!_transport.Result(file, ref _ops[i], out _, (uint)left, out int error) && error is 258 or 996)
                {
                    Usable = false;
                    _issued = posted;
                    var retired = Retired;
                    lock (retired) retired.Add(this);
                }
            }
            GC.KeepAlive(this);
        }
    }

    // The order and deadline policy of one group, apart from any transport. `wait`
    // returns the bytes a report finally transferred, or throws for a report still
    // pending when the group's budget ends, for a cancelled caller or for a failed
    // transfer. A short transfer leaves part of a report on the wire: it is neither
    // a pending report nor a refusal of queued ones and must not look like either.
    internal static void Settle(int count, int size, long deadline, Func<int, int, uint> wait)
        => Settle(count, size, deadline, wait, static (callback, slot, ms) => callback(slot, ms));

    private static void Settle<T>(int count, int size, long deadline, T state, Func<T, int, int, uint> wait)
    {
        for (int slot = 0; slot < count; slot++)
            if (wait(state, slot, (int)Math.Max(0, deadline - Environment.TickCount64)) != size)
                throw new IOException("USB 数据长度不匹配。", 24);
    }

    // Waits up to `wait` milliseconds for one report, in steps the caller's token can
    // interrupt at once. A report that has already completed returns without waiting.
    private uint Await(SafeFileHandle file, int slot, int wait, int lastPending, CancellationToken cancellation)
    {
        bool triedTail = false;
        while (true)
        {
            if (_transport.Result(file, ref _ops[slot], out uint length, 0, out int error)) return length;
            // ERROR_IO_INCOMPLETE is the only code that still means pending here.
            if (error != 996) throw new IOException($"USB 未完成传输（{error}）。", error);
            cancellation.ThrowIfCancellationRequested();
            if (wait <= 0) throw new IOException("USB 未完成传输（258）。", 258);
            long until = Environment.TickCount64 + wait;
            // For an ordered endpoint, sleep through the rest of the group
            // instead of waking on each packet. The tail is only a wake hint:
            // every result and byte count is still checked in submission order.
            // If it completed first, continue waiting on this slot within
            // the original budget. Never wait twice on a signaled tail.
            // Some endpoints signal in reverse order. Learn that per open
            // window. If another slot later blocks, restore ordered batching.
            if (triedTail && slot == 0) _firstFinishesLast = true;
            else if (slot > 0) _firstFinishesLast = false;
            int wake = _firstFinishesLast ? slot : Math.Max(lastPending, slot);
            triedTail = wake > slot;
            lastPending = -1;
            if (!cancellation.CanBeCanceled) _events[wake].WaitOne(wait);
            else
            {
                _signals ??= new WaitHandle[2];
                _signals[0] = _events[wake];
                _signals[1] = cancellation.WaitHandle;
                WaitHandle.WaitAny(_signals, wait);
            }
            // The event, the token or the budget: look again and let the loop decide.
            wait = (int)Math.Max(0, until - Environment.TickCount64);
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

    // The kernel side of a group. Desktop checks substitute a controller whose reports
    // complete, stay pending or are refused on script: no byte pipe leaves a cancelled
    // report pending, which is the only thing that retires a window.
    internal interface ITransport
    {
        // False carries the error of a report the controller would not take.
        // True with 997 means its event will signal asynchronous completion.
        bool Submit(SafeFileHandle file, nint buffer, uint size, ref NativeOverlapped io, out int error);
        // True once a report completed, with the bytes it transferred. False carries
        // 996 while it is still pending after the wait, or the error it failed with.
        bool Result(SafeFileHandle file, ref NativeOverlapped io, out uint bytes, uint milliseconds, out int error);
        void Cancel(SafeFileHandle file, ref NativeOverlapped io);
    }

    private sealed class Kernel : ITransport
    {
        public bool Submit(SafeFileHandle file, nint buffer, uint size, ref NativeOverlapped io, out int error)
        {
            if (WriteFile(file, buffer, size, 0, ref io)) { error = 0; return true; }
            // ERROR_IO_PENDING is a submission the driver completes later.
            error = Marshal.GetLastWin32Error();
            return error == 997;
        }

        public bool Result(SafeFileHandle file, ref NativeOverlapped io, out uint bytes, uint milliseconds, out int error)
        {
            if (GetOverlappedResultEx(file, ref io, out bytes, milliseconds, false)) { error = 0; return true; }
            error = Marshal.GetLastWin32Error();
            return false;
        }

        public void Cancel(SafeFileHandle file, ref NativeOverlapped io) => CancelIoEx(file, ref io);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle file, nint buffer, uint size, nint used, ref NativeOverlapped io);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle file, ref NativeOverlapped io, out uint bytes,
        uint milliseconds, bool alertable);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, ref NativeOverlapped io);
}
