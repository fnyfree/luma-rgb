using System.ComponentModel;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

// No raw command API. The only write primitive accepts a validated port and
// one RGB value. Reading the existing configuration is the entire handshake.
internal sealed class MysticOutput : ILightOutput
{
    internal interface IPort : IFeaturePort
    {
        HidShape Shape { get; }
        void ReadLayout(byte[] report);
        void SendPixels(byte[] report);
    }

    private readonly IPort _hid;
    private readonly MysticProtocol.Port[] _ports;
    private readonly Rgb?[] _sent;
    private readonly byte[] _buffer = new byte[MysticProtocol.FeatureBytes];
    private bool _disposed;

    public bool ReuseWriteDeadline => true;
    public bool IsAvailable => !_disposed;
    public string Description => "微星 Mystic Light USB";
    public IReadOnlyList<LightDevice> Devices { get; }

    private MysticOutput(IPort hid, MysticProtocol.Port[] ports)
    {
        _hid = hid;
        _ports = ports;
        _sent = new Rgb?[ports.Length];
        var cadence = new TransferCadence(board: true);
        Devices = ports.Select(port => new LightDevice($"mystic-0076-{port.Row}", port.Label, "Mystic Light USB",
            port.Count, port.Row == 4 ? DeviceClass.Motherboard : DeviceClass.Strip)
            { ArgbPort = port.Header, Command = new(), Cadence = cadence,
                DirectUsb = new(MysticProtocol.Vendor, MysticProtocol.Product, port.Row) }).ToArray();
    }

    internal static bool Suitable(HidShape shape) =>
        HidProfile.Mystic.Matches(shape) && shape.Fields?.MysticLayout == true;

    private static OutputIOException Mismatch() =>
        new(OutputProblem.Protocol, "需要一个与当前微星主板匹配的 761 系列灯光接口。");

    internal static MysticOutput Connect(CancellationToken token)
    {
        string board = Inventory.BoardProduct();
        if (MysticProtocol.PortCount(board) == 0) throw Mismatch();
        string? selected = null;
        foreach (var path in AuraHid.PresentPaths())
        {
            token.ThrowIfCancellationRequested();
            if (UsbModel.Parse(path) is not { Vendor: MysticProtocol.Vendor, Product: MysticProtocol.Product }) continue;
            var shape = AuraHid.Shape(path, features: true);
            if (shape.Error != 0) throw Mismatch();
            if (shape.Page < 0xFF00) continue;
            if (selected != null || !Suitable(shape)) throw Mismatch();
            selected = path;
        }
        if (selected == null) throw Mismatch();
        token.ThrowIfCancellationRequested();
        return Handshake(board, new NativePort(selected), token);
    }

    internal static MysticOutput Handshake(string board, IPort port, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (MysticProtocol.PortCount(board) == 0 || !Suitable(port.Shape)) throw Mismatch();
            var info = new byte[MysticProtocol.FeatureBytes];
            info[0] = MysticProtocol.ReadLayout;
            port.Transfer(info, token, static (p, data) => p.ReadLayout(data));
            return new(port, MysticProtocol.Read(board, info));
        }
        catch { port.Dispose(); throw; }
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (int i = 0; i < _ports.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var device = Devices[i];
            var next = ZoneSelection.Muted(device.Id, excluded) ? Rgb.Black : color;
            if (_sent[i] == next) continue;
            MysticProtocol.Encode(_buffer, _ports[i], next);
            _sent[i] = null;
            _hid.Transfer(_buffer, cancellation, static (p, data) => p.SendPixels(data));
            device.Command!.Completed(next);
            _sent[i] = next;
        }
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hid.Dispose();
    }

    private sealed class NativePort(string path) : IPort
    {
        private readonly SafeFileHandle _handle = File.OpenHandle(path, FileMode.Open,
            FileAccess.ReadWrite, FileShare.ReadWrite);

        public HidShape Shape => AuraHid.Metadata(_handle, features: true);
        public void ReadLayout(byte[] report)
        {
            if (report.Length != MysticProtocol.FeatureBytes || report[0] != MysticProtocol.ReadLayout) throw Mismatch();
            if (!HidD_GetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }
        public void SendPixels(byte[] report)
        {
            if (report.Length != MysticProtocol.FeatureBytes || report[0] != MysticProtocol.Pixels ||
                report[1] != 9 || report[6] is 0 or > 240 ||
                report.AsSpan(MysticProtocol.ColorBytes).IndexOfAnyExcept((byte)0) >= 0) throw Mismatch();
            if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }
        public void CancelFeature() => HidFeature.Cancel(_handle);
        public void Dispose() => _handle.Dispose();

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetFeature(SafeFileHandle file, [In, Out] byte[] data, int length);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(SafeFileHandle file, [In] byte[] data, int length);
    }
}
