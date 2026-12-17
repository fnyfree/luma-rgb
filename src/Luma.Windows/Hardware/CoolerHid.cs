using System.Runtime.InteropServices;
using System.Text;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal readonly record struct ScreenTransfer(byte Model, byte Variant, int GroupSize, HidShape? Hid = null);

internal interface IScreenPanel : IDisposable
{
    byte Model { get; }
    ScreenTransfer? LastTransfer => null;
    void Display(byte[] frame, CancellationToken cancellation);
}

internal interface IScreenBus
{
    bool Present();
    bool Busy();
    IScreenPanel Connect(CancellationToken token);
}

internal sealed class ScreenBus : IScreenBus
{
    public bool Present() => CoolerHid.Find() != null;
    public bool Busy() => CoolerHid.OtherApp();
    public IScreenPanel Connect(CancellationToken token) => CoolerHid.Open(token);
}

internal sealed class CoolerHid : IScreenPanel
{
    private readonly SafeFileHandle _file;
    private readonly EventWaitHandle _completed = new(false, EventResetMode.ManualReset);
    private readonly byte[] _packet = GC.AllocateArray<byte>(TrccProtocol.Block + 1, pinned: true);
    private readonly nint _address, _event;
    private FrameWindow? _window;
    private static volatile int _depth = FrameWindow.Depth;
    public byte Model { get; private set; }
    public byte Variant { get; private set; }
    public ScreenTransfer? LastTransfer { get; private set; }
    private HidShape _shape;

    private CoolerHid(SafeFileHandle file)
    {
        _file = file;
        _event = _completed.SafeWaitHandle.DangerousGetHandle();
        _address = Marshal.UnsafeAddrOfPinnedArrayElement(_packet, 0);
    }

    internal static bool MatchesPath(string path) =>
        path.StartsWith(@"\\?\hid#vid_0416&pid_5302&mi_00#", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\\?\hid#vid_0416&pid_5302&mi_00&col", StringComparison.OrdinalIgnoreCase);

    internal static string? Find()
    {
        var found = AuraHid.PresentPaths().Where(MatchesPath).ToArray();
        if (found.Length > 1) throw new DeviceBusyException("检测到多个同型屏幕，已暂停自动选择。");
        return found.FirstOrDefault();
    }

    internal static bool OtherApp() => OutputFactory.Controllers().Trcc;

    private static HidShape Check(SafeFileHandle file)
    {
        var product = new StringBuilder(256);
        if (!HidD_GetProductString(file, product, 512) ||
            !product.ToString().Equals("USBDISPLAY", StringComparison.OrdinalIgnoreCase) ||
            !HidD_GetPreparsedData(file, out var data))
            throw new InvalidDataException("未识别为兼容的利民屏幕，已停止操作。");
        try
        {
            if (HidP_GetCaps(data, out var caps) < 0 ||
                !HidProfile.Screen.Matches(new HidShape(caps.Page, caps.Usage, caps.Input, caps.Output, caps.Feature)) ||
                HidP_InitializeReportForID(1, 0, data, new byte[513], 513) < 0 ||
                HidP_InitializeReportForID(0, 0, data, new byte[37], 37) < 0)
                throw new InvalidDataException("屏幕的 HID 报告规格不匹配，未写入。");
            return new(caps.Page, caps.Usage, caps.Input, caps.Output, caps.Feature);
        }
        finally { HidD_FreePreparsedData(data); }
    }

    public static CoolerHid Open(CancellationToken cancellation)
    {
        if (OutputFactory.Controllers(true).Trcc)
            throw new DeviceBusyException("TRCC 正在运行。退出后将自动恢复水冷屏。");
        string path = Find() ?? throw new IOException("未发现兼容的利民水冷屏。");
        var file = CreateFileW(path, 0xC0000000, FileShare.None, 0, FileMode.Open, 0x40000000, 0);
        if (file.IsInvalid)
        {
            int code = Marshal.GetLastWin32Error();
            file.Dispose();
            throw new DeviceBusyException($"屏幕被占用或无法打开（{code}），请检查 TRCC。");
        }
        CoolerHid? panel = null;
        try
        {
            var shape = Check(file);
            panel = new(file) { _shape = shape };
            // Every operation waits on its own explicit event. Ask Windows to skip the
            // redundant file-object signal. Unsupported handles keep the default mode.
            const byte skipFileEvent = 0x02;
            _ = SetFileCompletionNotificationModes(file, skipFileEvent);
            cancellation.ThrowIfCancellationRequested();
            TrccProtocol.InfoRequest().CopyTo(panel._packet, 1);
            panel.Transfer(false, 513, 1300);
            panel.Transfer(true, 37, 1700);
            if (panel._packet[0] != 0)
                throw new InvalidDataException("屏幕应答不完整，未写入画面。");
            (panel.Model, panel.Variant) = TrccProtocol.Identify(panel._packet.AsSpan(1, 36));
            return panel;
        }
        catch
        {
            if (panel != null) panel.Dispose();
            else file.Dispose();
            throw;
        }
    }

    // Single background owner. Reuse one pinned report and one kernel event instead of
    // dispatching a thread-pool continuation for each of 301 tiny writes per frame.
    private void Transfer(bool receive, uint size, uint milliseconds)
    {
        var io = new NativeOverlapped { EventHandle = _event };
        bool done = receive ? ReadFile(_file, _address, size, 0, ref io) : WriteFile(_file, _address, size, 0, ref io);
        if (!done && Marshal.GetLastWin32Error() != 997) throw new IOException("水冷屏传输中断。");
        if (!GetOverlappedResultEx(_file, ref io, out uint length, milliseconds, false))
        {
            int error = Marshal.GetLastWin32Error();
            // Never let the stack OVERLAPPED or pinned buffer go away with IO pending.
            CancelIoEx(_file, ref io);
            GetOverlappedResult(_file, ref io, out _, true);
            GC.KeepAlive(this);
            throw new IOException($"水冷屏未完成传输（{error}）。");
        }
        GC.KeepAlive(this);
        if (length != size) throw new IOException("水冷屏 USB 数据长度不匹配。");
    }

    public void Display(byte[] frame, CancellationToken cancellation)
    {
        if (frame.Length != TrccProtocol.FrameBytes || frame[4] != 2 || frame[12] != 2)
            throw new InvalidDataException("屏幕画面长度或类型不匹配。");
        if (_window is { Usable: false }) _window = null;
        // Reclaim before the serial short-circuit: retired windows must be released as
        // soon as their stuck operations complete, even after the process has been pinned
        // to single reports by a real refusal.
        FrameWindow.Reclaim();
        int depth = _depth;
        if (depth > 1 && SupportsWindow(Model, Variant) && FrameWindow.HasRoom())
        {
            try
            {
                (_window ??= new FrameWindow()).Send(_file, frame, cancellation, depth);
                LastTransfer = new(Model, Variant, depth, _shape);
                return;
            }
            catch (IOException e) when (RejectsQueuedWrites(e.HResult))
            {
                // The working 16-report group remains available if a driver
                // rejects larger buffers. Reconnect before trying a smaller
                // window so a partial frame can never spill into the next one.
                _depth = ReducedDepth(depth, e.HResult);
                throw;
            }
        }
        // The serial path also serves frames while retired windows still drain: that is
        // local throttling, not a device refusal, so grouping resumes on its own once
        // the stuck operations complete and the retire limit frees up again.
        var deadline = Environment.TickCount64 + 3500;
        for (int offset = 0; offset < frame.Length; offset += TrccProtocol.Block)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Environment.TickCount64 > deadline) throw new IOException("水冷屏响应超时。");
            frame.AsSpan(offset, TrccProtocol.Block).CopyTo(_packet.AsSpan(1));
            Transfer(false, 513, 650);
        }
        LastTransfer = new(Model, Variant, 1, _shape);
    }

    internal static bool SupportsWindow(byte model, byte variant) => model == 51 && variant == 0;

    // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER and
    // ERROR_INVALID_USER_BUFFER are the controller plainly refusing queued reports.
    internal static bool RejectsQueuedWrites(int hresult) => hresult is 1 or 50 or 87 or 1784;

    internal static int ReducedDepth(int current, int error) => error switch
    {
        87 or 1784 when current > 16 => 16,
        1 or 50 or 87 or 1784 => 1,
        _ => current
    };

    // A single owner submits reports in wire order. A fresh manual-reset event and
    // separate pinned storage for each outstanding I/O keep the USB endpoint busy
    // while the worker sleeps. Never queue across a frame boundary.
    internal sealed class FrameWindow : IDisposable
    {
        internal const int Depth = 32;
        private const int Size = TrccProtocol.Block + 1;
        // A driver that ignores CancelIoEx would hang an unbounded drain and with it the
        // whole shutdown. Retired windows are never reused: their pinned buffers stay
        // valid for the kernel, and Reclaim frees them once every stuck operation has
        // completed. Windows still stuck also count against a reopen limit, so one
        // wedged controller cannot accumulate unbounded pinned memory.
        private const int DrainMilliseconds = 2000, PendingLimit = 3;
        private static readonly List<FrameWindow> _retired = [];
        private readonly byte[] _data = GC.AllocateArray<byte>(Size * Depth, pinned: true);
        private readonly NativeOverlapped[] _ops = GC.AllocateArray<NativeOverlapped>(Depth, pinned: true);
        private readonly EventWaitHandle[] _events = new EventWaitHandle[Depth];
        private readonly nint[] _handles = new nint[Depth];
        private readonly nint _start;
        private int _issued;
        internal bool Usable { get; private set; } = true;

        internal FrameWindow()
        {
            _start = Marshal.UnsafeAddrOfPinnedArrayElement(_data, 0);
            try
            {
                for (int i = 0; i < Depth; i++)
                {
                    _events[i] = new EventWaitHandle(false, EventResetMode.ManualReset);
                    _handles[i] = _events[i].SafeWaitHandle.DangerousGetHandle();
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

        internal void Send(SafeFileHandle file, ReadOnlySpan<byte> frame, CancellationToken cancellation, int depth = Depth)
        {
            if (depth is < 1 or > Depth) throw new ArgumentOutOfRangeException(nameof(depth));
            if (frame.Length != TrccProtocol.FrameBytes) throw new InvalidDataException("屏幕画面长度错误。");
            long deadline = Environment.TickCount64 + 3500;
            for (int offset = 0; offset < frame.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Environment.TickCount64 > deadline) throw new IOException("水冷屏响应超时。", 258);
                int posted = 0;
                try
                {
                    while (posted < depth && offset < frame.Length)
                    {
                        int pos = posted * Size;
                        frame.Slice(offset, TrccProtocol.Block).CopyTo(_data.AsSpan(pos + 1));
                        _ops[posted] = new NativeOverlapped { EventHandle = _handles[posted] };
                        // WriteFile resets OVERLAPPED.hEvent on submission. Each slot
                        // has a distinct manual event and its prior write has drained.
                        // Avoid a second kernel transition for every 513-byte report.
                        if (!WriteFile(file, _start + pos, Size, 0, ref _ops[posted]) &&
                            Marshal.GetLastWin32Error() is int code and not 997)
                            throw new IOException("水冷屏传输中断。", code);
                        posted++;
                        offset += TrccProtocol.Block;
                    }
                    // Wait once, then check every preceding result without blocking.
                    // An incomplete earlier operation also forces the conservative path.
                    for (int i = posted - 1; i >= 0; i--)
                    {
                        if (!GetOverlappedResultEx(file, ref _ops[i], out uint length, i == posted - 1 ? 650u : 0u, false))
                        {
                            int error = Marshal.GetLastWin32Error();
                            throw new IOException($"水冷屏未完成传输（{error}）。", error);
                        }
                        // A short write is an incomplete transfer, not a refusal of queued
                        // reports: reconnect serially for this frame but never latch.
                        if (length != Size) throw new IOException("水冷屏 USB 数据长度不匹配。", 996);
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
        }

        private void Release()
        {
            foreach (var signal in _events) signal?.Dispose();
        }

        public void Dispose()
        {
            // A retired window keeps its events until Reclaim sees every operation done.
            if (!Usable) return;
            Release();
        }
    }

    public void Dispose()
    {
        _window?.Dispose();
        _file.Dispose();
        _completed.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileCompletionNotificationModes(SafeFileHandle file, byte flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle file, nint buffer, uint size, nint used, ref NativeOverlapped io);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, nint buffer, uint size, nint used, ref NativeOverlapped io);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle file, ref NativeOverlapped io, out uint bytes,
        uint milliseconds, bool alertable);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle file, ref NativeOverlapped io, out uint bytes, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, ref NativeOverlapped io);

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Caps { public ushort Usage, Page, Input, Output, Feature; }

    [DllImport("hid.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool HidD_GetProductString(SafeFileHandle handle, StringBuilder output, int bytes);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out nint data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport("hid.dll")] private static extern int HidP_InitializeReportForID(int kind, byte id, nint data,
        [Out] byte[] buffer, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);
}
