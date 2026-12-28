using Luma.Core.Hardware;
using Protocol = Luma.Core.Hardware.LogitechProtocol;

namespace Luma.Windows.Hardware;

// Use only a device's existing host-lighting capability. No profile, onboard
// mode, sleep timer, brightness or software-control setting is touched.
internal sealed class LogitechOutput : ILightOutput
{
    private readonly Stream _port;
    private readonly byte[] _request = new byte[Protocol.Bytes], _reply = new byte[Protocol.Bytes];
    private Protocol.Feature _feature;
    private Protocol.Zone[] _zones = [];
    private Rgb?[] _sent = [];
    private bool _disposed;
    public bool IsAvailable => !_disposed;
    bool ILightOutput.ReuseWriteDeadline => true;
    public string Description => "罗技 LIGHTSYNC · USB";
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];

    private LogitechOutput(Stream port) => _port = port;
    internal static Task<LogitechOutput> ConnectAsync(CancellationToken token)
    {
        var hid = LightingPort.Open(UsbOwner.Logitech, HidProfile.Logitech.Matches, token);
        return HandshakeAsync(hid.Product, hid.Stream, token);
    }

    internal static async Task<LogitechOutput> HandshakeAsync(ushort product, Stream port, CancellationToken token)
    {
        var result = new LogitechOutput(port);
        try
        {
            if (!Protocol.Supported(product)) throw Protocol.Invalid();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(3000);
            await result.Discover(product, timeout.Token).ConfigureAwait(false);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private async Task Discover(ushort product, CancellationToken token)
    {
        foreach (byte page in new byte[] { Protocol.Extended, Protocol.Legacy })
        {
            Protocol.Lookup(_request, page);
            await Exchange(token).ConfigureAwait(false);
            if (_reply[4] == 0) continue;
            _feature = new(page, _reply[4]);
            if (!_feature.Valid) throw Protocol.Invalid();
            break;
        }
        if (!_feature.Valid)
            throw new OutputIOException(OutputProblem.NoDevices, "鼠标没有提供 HID++ 8070 或 8071 灯区。");

        Protocol.Info(_request, _feature);
        await Exchange(token).ConfigureAwait(false);
        byte count = Protocol.Count(_feature, _reply);
        var zones = new List<Protocol.Zone>(count);
        for (byte i = 0; i < count; i++)
        {
            Protocol.Info(_request, _feature, i);
            await Exchange(token).ConfigureAwait(false);
            int effects = Protocol.Effects(_feature, _reply, i);
            for (byte n = 0; n < effects; n++)
            {
                Protocol.Info(_request, _feature, i, n);
                await Exchange(token).ConfigureAwait(false);
                if (!Protocol.IsStatic(_reply, i, n)) continue;
                zones.Add(new(i, n));
                break;
            }
        }
        if (zones.Count == 0)
            throw new OutputIOException(OutputProblem.NoDevices, "鼠标未提供可临时调色的灯区。");
        _zones = zones.ToArray();
        _sent = new Rgb?[_zones.Length];
        var timing = new TransferCadence();
        Devices = _zones.Select(z => new LightDevice($"logi-{product:x4}-{z.Number}", $"罗技鼠标 · 灯区 {z.Number + 1}",
            $"HID++ 80{_feature.Page:X2}", 1, DeviceClass.Mouse)
            { Command = new(), Cadence = timing, UniformColor = true,
                DirectUsb = new(Protocol.Vendor, product, z.Number) { HidPlus = _feature, StaticIndex = z.StaticIndex } }).ToArray();
    }

    private async ValueTask Exchange(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _port.WriteAsync(_request, token).ConfigureAwait(false);
        for (int n = 0; n < 8; n++)
        {
            int length = await _port.ReadAsync(_reply, token).ConfigureAwait(false);
            if (length == 0) throw new EndOfStreamException();
            if (Protocol.Matches(_reply.AsSpan(0, length), _request)) return;
        }
        throw Protocol.Invalid();
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (int i = 0; i < _zones.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var target = ZoneSelection.Muted(Devices[i].Id, excluded) ? Rgb.Black : color;
            if (_sent[i] == target) continue;
            Protocol.Static(_request, _feature, _zones[i], target);
            _sent[i] = null;
            await Exchange(cancellation).ConfigureAwait(false);
            Devices[i].Command!.Completed(target);
            _sent[i] = target;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }
}
