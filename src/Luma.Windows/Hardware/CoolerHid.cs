using System.Runtime.InteropServices;
using System.Text;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal readonly record struct ScreenTransfer(byte Model, byte Variant, int GroupSize, HidShape? Hid = null)
{
    // Variable JPEG sizes are a counter, not a change to the transport.
    // Keep a single reference for one connection so that the UI is not
    // notified of every video frame while minimized.
    internal sealed class FrameSize { internal volatile int Blocks; }
    private FrameSize? Variable { get; init; }
    internal int Blocks => Variable?.Blocks ??
        (Model == 36 ? TrccPanel.SquareFrame : TrccProtocol.FrameBytes) / TrccProtocol.Block;
    internal ScreenTransfer Transferred(int length)
    {
        if (Model != 128) return this;
        var size = Variable ?? new FrameSize();
        size.Blocks = length / TrccProtocol.Block;
        return this with { Variable = size };
    }
}

internal interface IScreenPanel : IDisposable
{
    byte Model { get; }
    PanelFormat Format => PanelFormat.Classic;
    ScreenTransfer? LastTransfer => null;
    void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation);
}

internal interface IScreenBus
{
    bool Present();
    bool Busy();
    // First and final frames must not trust the watchdog's cached result.
    bool RefreshBusy() => Busy();
    IScreenPanel Connect(CancellationToken token);
    // Test buses must never fall through to installed monitoring software or NVML.
    MonitorSample ReadSensors(bool directCpu) => default;
    void ReleaseSensors() { }
}

internal sealed class ScreenBus(bool allowDirectCpu = false) : IScreenBus
{
    private readonly ScreenSensors _sensors = new();
    public MonitorSample ReadSensors(bool directCpu) => _sensors.Read(allowDirectCpu && directCpu);
    public void ReleaseSensors() => _sensors.Dispose();
    public bool Present() => CoolerHid.Find() != null;
    public bool Busy() => CoolerHid.OtherApp();
    public bool RefreshBusy() => OutputFactory.Controllers(force: true).Trcc;
    public IScreenPanel Connect(CancellationToken token) => CoolerHid.Open(token);
}

internal sealed class CoolerHid : IScreenPanel
{
    private readonly SafeFileHandle _file;
    private readonly EventWaitHandle _completed = new(false, EventResetMode.ManualReset);
    private readonly byte[] _packet = GC.AllocateArray<byte>(TrccProtocol.Block + 1, pinned: true);
    private readonly nint _address, _event;
    private HidWriteWindow? _window;
    private static volatile int _depth = HidWriteWindow.Depth;
    public byte Model { get; private set; }
    public PanelFormat Format { get; private set; }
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
            (panel.Model, panel.Variant, panel.Format) = TrccPanel.Identify(panel._packet.AsSpan(1, 36));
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

    public void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation)
    {
        if (!TrccPanel.Valid(Format, frame))
            throw new InvalidDataException("屏幕画面长度或类型不匹配。");
        if (_window is { Usable: false }) _window = null;
        // Reclaim before the serial short-circuit: retired windows must be released as
        // soon as their stuck operations complete, even after the process has been pinned
        // to single reports by a real refusal.
        HidWriteWindow.Reclaim();
        int depth = _depth;
        if (depth > 1 && SupportsWindow(Model, Variant) && HidWriteWindow.HasRoom())
        {
            try
            {
                (_window ??= new HidWriteWindow()).Send(_file, frame, cancellation, depth);
                LastTransfer = new(Model, Variant, depth, _shape);
                return;
            }
            catch (IOException e) when (HidWriteWindow.RejectsQueuedWrites(e.HResult))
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
            frame.Slice(offset, TrccProtocol.Block).CopyTo(_packet.AsSpan(1));
            Transfer(false, 513, 650);
        }
        var serial = LastTransfer is { GroupSize: 1 } active ? active : new ScreenTransfer(Model, Variant, 1, _shape);
        LastTransfer = serial.Transferred(frame.Length);
    }

    internal static bool SupportsWindow(byte model, byte variant) => model == 51 && variant == 0;

    internal static int ReducedDepth(int current, int error) => error switch
    {
        87 or 1784 when current > 16 => 16,
        1 or 50 or 87 or 1784 => 1,
        _ => current
    };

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
