using System.ComponentModel;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal interface IFusionHid : IFeaturePort
{
    void Set(byte[] report);
    void Get(byte[] report);
}

internal sealed class FusionOutput : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private readonly IFusionHid _port;
    private readonly FusionProtocol _protocol;
    private readonly byte[] _frame = new byte[FusionProtocol.Bytes];
    private bool _disposed;
    private Rgb? _sent;

    private FusionOutput(IFusionHid port, ushort product, uint version)
    {
        _port = port;
        _protocol = new(product);
        Description = "技嘉 RGB Fusion USB  ·  整板同步";
        Devices = [new($"fusion-{product:X4}", "技嘉主板和灯带", "RGB Fusion USB", 1, DeviceClass.Motherboard)
        {
            Cadence = new(board: true), Command = new(), ControllerFirmware = $"ITE-{version:X8}"
        }];
    }

    public IReadOnlyList<LightDevice> Devices { get; }
    public string Description { get; }
    public bool IsAvailable => !_disposed;

    internal static FusionOutput Connect(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ushort model = GigabyteHeaders.Product(Inventory.BoardProduct());
        if (model == 0) throw Missing();
        var candidates = AuraHid.PresentPaths().Where(p => UsbModel.Parse(p) is { Vendor: FusionProtocol.Vendor }).ToArray();
        string? selected = null;
        foreach (var path in candidates)
        {
            if (UsbModel.Parse(path)?.Product != model) throw Missing();
            if (!FeaturePort.Matches(path)) continue;
            if (selected != null) throw Missing();
            selected = path;
        }
        if (selected == null) throw Missing();
        token.ThrowIfCancellationRequested();
        return Handshake(model, new FeaturePort(selected), token);
    }

    private static OutputIOException Missing() => new(OutputProblem.NoDevices,
        "未找到唯一匹配的技嘉主板和 RGB Fusion USB 灯效接口。");

    internal static FusionOutput Handshake(ushort model, IFusionHid port, CancellationToken token)
    {
        try
        {
            if (model is not (0x5702 or 0x5711)) throw Missing();
            token.ThrowIfCancellationRequested();
            var buffer = new byte[FusionProtocol.Bytes];
            FusionProtocol.Request(buffer);
            port.Transfer(buffer, token, static (p, data) => p.Set(data));
            buffer.AsSpan(1).Clear();
            port.Transfer(buffer, token, static (p, data) => p.Get(data));
            return new(port, model, FusionProtocol.Identify(buffer));
        }
        catch { port.Dispose(); throw; }
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = excluded.Contains(Devices[0].Id) ? Rgb.Black : color;
        if (_sent == target) return;
        cancellation.ThrowIfCancellationRequested();
        _protocol.Color(_frame, target);
        _port.Transfer(_frame, cancellation, static (p, data) => p.Set(data));
        _protocol.Latch(_frame);
        _port.Transfer(_frame, cancellation, static (p, data) => p.Set(data));
        if (_sent == null)
        {
            FusionProtocol.FollowEffect(_frame);
            _port.Transfer(_frame, cancellation, static (p, data) => p.Set(data));
            await Task.Delay(50, cancellation).ConfigureAwait(false);
        }
        Devices[0].Command!.Completed(target);
        _sent = target;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }

    private sealed class FeaturePort : IFusionHid
    {
        private readonly SafeFileHandle _handle;

        internal static bool Matches(string path)
        {
            using var probe = Open(path, 0);
            return Matches(probe);
        }

        private static bool Matches(SafeFileHandle handle)
        {
            var shape = AuraHid.Metadata(handle);
            if (shape.Error != 0) throw new Win32Exception(shape.Error);
            return HidProfile.Fusion.Matches(shape);
        }

        private static SafeFileHandle Open(string path, uint access)
        {
            var handle = CreateFileW(path, access, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 5 or 32) throw new DeviceBusyException("技嘉 USB 接口正忙，请先退出 RGB Fusion。");
            throw new Win32Exception(error);
        }

        internal FeaturePort(string path)
        {
            _handle = Open(path, 0xC0000000);
            try { if (!Matches(_handle)) throw Missing(); }
            catch { _handle.Dispose(); throw; }
        }

        public void Set(byte[] report)
        {
            if (report.Length != FusionProtocol.Bytes || report[0] != FusionProtocol.Report ||
                report[1] is not (0x60 or 0x20 or 0x28 or 0x32)) throw new InvalidDataException();
            if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }

        public void Get(byte[] report)
        {
            if (report.Length != FusionProtocol.Bytes || report[0] != FusionProtocol.Report) throw new InvalidDataException();
            if (!HidD_GetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }

        public void CancelFeature() => HidFeature.Cancel(_handle);
        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint attributes,
            FileMode mode, uint flags, nint templateFile);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(SafeFileHandle handle, [In] byte[] bytes, int size);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] bytes, int size);
    }
}
