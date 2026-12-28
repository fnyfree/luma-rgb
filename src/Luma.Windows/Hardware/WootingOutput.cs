using Luma.Core.Hardware;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Protocol = Luma.Core.Hardware.WootingProtocol;

namespace Luma.Windows.Hardware;

internal sealed class WootingOutput : ILightOutput
{
    internal interface IPort : IDisposable
    {
        ValueTask<int> Request(Protocol.Command command, byte[] reply, CancellationToken token);
        ValueTask Write(byte[] matrix, CancellationToken token);
    }

    private readonly IPort _port;
    private readonly byte[] _packet = new byte[Protocol.Size];
    private readonly LightDevice _device;
    private ushort? _sent;
    private bool _started, _disposed;
    public IReadOnlyList<LightDevice> Devices { get; }
    public string Description => "Wooting RGB · USB";
    public bool IsAvailable => !_disposed;
    public bool ReuseWriteDeadline => true;

    private WootingOutput(ushort product, IPort port)
    {
        _port = port;
        _device = new($"woot-{product:X4}", "Wooting RGB", Description, 1,
            (product & 0xFFF0) == 0x1510 ? DeviceClass.Keypad : DeviceClass.Keyboard)
            { UniformColor = true, Cadence = new(), Command = new(), DirectUsb = new(Protocol.Vendor, product) };
        Devices = [_device];
    }

    internal static Task<WootingOutput> ConnectAsync(CancellationToken token)
    {
        var (product, stream) = LightingPort.Open(UsbOwner.Wooting, HidProfile.Wooting.Matches, token);
        return OpenAsync(product, new Port(stream), token);
    }

    internal static async Task<WootingOutput> OpenAsync(ushort product, IPort port, CancellationToken token)
    {
        try
        {
            if (!Protocol.Supported(product)) throw Protocol.Invalid();
            var light = new WootingOutput(product, port);
            await light.Confirm(Protocol.Command.Inspect, token).ConfigureAwait(false);
            return light;
        }
        catch { port.Dispose(); throw; }
    }

    private async ValueTask Confirm(Protocol.Command command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(1000);
        Array.Clear(_packet);
        int length = await _port.Request(command, _packet, deadline.Token).ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        if ((uint)length > _packet.Length || !Protocol.Matches(_packet.AsSpan(0, length), command))
            throw Protocol.Invalid();
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        Rgb target = excluded.Contains(_device.Id) ? Rgb.Black : color;
        ushort packed = Protocol.Pack(target);
        if (_sent == packed) return;
        if (!_started)
        {
            await Confirm(Protocol.Command.StartRgb, cancellation).ConfigureAwait(false);
            _started = true;
        }
        cancellation.ThrowIfCancellationRequested();
        Protocol.Frame(_packet, packed);
        await _port.Write(_packet, cancellation).ConfigureAwait(false);
        _sent = packed;
        _device.Command!.Completed(target);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }

    private sealed class Port(FileStream stream) : IPort
    {
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(SafeFileHandle handle, [In] byte[] feature, int size);

        public ValueTask<int> Request(Protocol.Command command, byte[] reply, CancellationToken token)
        {
            byte[] data = Protocol.Feature(command);
            if (!HidD_SetFeature(stream.SafeFileHandle, data, data.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return stream.ReadAsync(reply, token);
        }

        public ValueTask Write(byte[] matrix, CancellationToken token) => stream.WriteAsync(matrix, token);
        public void Dispose() => stream.Dispose();
    }
}
