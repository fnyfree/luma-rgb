using Luma.Core.Hardware;
using Via = Luma.Core.Hardware.KeychronProtocol;

namespace Luma.Windows.Hardware;

// Keychron's dedicated per-key protocol does not guarantee a zero value
// switches off every LED. Use the standard matrix's global, volatile
// brightness instead, and only when the keyboard is already in solid mode.
internal sealed class KeychronOutput : ILightOutput
{
    private readonly Stream _port;
    private readonly byte[] _request = new byte[Via.Bytes], _reply = new byte[Via.Bytes];
    private bool _disposed;
    private (byte Hue, byte Saturation) _hs;
    private byte _level;
    private Rgb? _sent;
    public bool IsAvailable => !_disposed;
    bool ILightOutput.ReuseWriteDeadline => true;
    public string Description => "Keychron · VIA";
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];

    private KeychronOutput(Stream port) => _port = port;
    internal static Task<KeychronOutput> ConnectAsync(CancellationToken token)
    {
        var hid = LightingPort.Open(UsbOwner.Keychron, HidProfile.Keychron.Matches, token);
        return HandshakeAsync(hid.Product, hid.Stream, token);
    }

    internal static async Task<KeychronOutput> HandshakeAsync(ushort product, Stream port, CancellationToken token)
    {
        var result = new KeychronOutput(port);
        try
        {
            if (!Via.Supported(product)) throw Via.Invalid();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(2500);
            await result.Discover(product, timeout.Token).ConfigureAwait(false);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private async Task Discover(ushort product, CancellationToken token)
    {
        Via.Ask(_request, Via.Query.Version);
        await Exchange(token).ConfigureAwait(false);
        int version = _reply[3];
        Via.Ask(_request, Via.Query.Mode);
        await Exchange(token).ConfigureAwait(false);
        if (_reply[4] != 1) throw new OutputIOException(OutputProblem.Protocol,
            "请先将 Keychron 键盘设置为常亮，再退出 VIA 并重新连接。");
        (_level, _) = await ReadPair(Via.Query.Brightness, token).ConfigureAwait(false);
        _hs = await ReadPair(Via.Query.HueSat, token).ConfigureAwait(false);
        Devices = [new LightDevice($"kcvia-{product:x4}", "Keychron 键盘", $"VIA {version} · RGB Matrix",
            1, DeviceClass.Keyboard) { Command = new(), Cadence = new(), UniformColor = true,
                DirectUsb = new(Via.Vendor, product) { ViaVersion = (byte)version } }];
    }

    private async ValueTask<(byte, byte)> ReadPair(Via.Query field, CancellationToken token)
    {
        Via.Ask(_request, field);
        await Exchange(token).ConfigureAwait(false);
        var first = (_reply[4], _reply[5]);
        Via.Ask(_request, field, repeat: true);
        await Exchange(token).ConfigureAwait(false);
        if (first != (_reply[4], _reply[5])) throw Via.Invalid();
        return first;
    }

    private async ValueTask Exchange(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _port.WriteAsync(_request, token).ConfigureAwait(false);
        int length = await _port.ReadAsync(_reply, token).ConfigureAwait(false);
        if (!Via.Accepted(_request, _reply.AsSpan(0, length))) throw Via.Invalid();
    }

    private async ValueTask SetLevel(byte level, CancellationToken token)
    {
        Via.Brightness(_request, level);
        await Exchange(token).ConfigureAwait(false);
        _level = level;
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        var device = Devices[0];
        var target = ZoneSelection.Muted(device.Id, excluded) ? Rgb.Black : color;
        if (_sent == target) return;
        byte next = Math.Max(target.R, Math.Max(target.G, target.B));
        // Darken before changing hue. When leaving black, stage the new
        // color first so the old color cannot flash at the new brightness.
        bool first = _sent == null;
        bool dim = next < _level || next == 0;
        _sent = null;
        if (dim) await SetLevel(next, cancellation).ConfigureAwait(false);
        if (next != 0)
        {
            var hs = Via.HueSat(target);
            if (first || hs != _hs)
            {
                Via.HueSat(_request, hs);
                await Exchange(cancellation).ConfigureAwait(false);
                _hs = hs;
            }
            if (!dim && (first || next > _level))
                await SetLevel(next, cancellation).ConfigureAwait(false);
        }
        device.Command!.Completed(target);
        _sent = target;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }
}
