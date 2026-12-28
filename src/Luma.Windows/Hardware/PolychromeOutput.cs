using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class PolychromeOutput : ILightOutput
{
    private readonly Stream _port;
    private readonly PolychromeProtocol.Zone[] _zones;
    private readonly byte[] _packet = new byte[PolychromeProtocol.Size], _reply = new byte[PolychromeProtocol.Size];
    private readonly Rgb?[] _last;
    private bool _disposed;

    public bool ReuseWriteDeadline => true;
    public bool IsAvailable => !_disposed;
    public string Description => "ASRock Polychrome USB";
    public IReadOnlyList<LightDevice> Devices { get; }

    private PolychromeOutput(ushort product, Stream port, PolychromeProtocol.Zone[] zones)
    {
        _port = port;
        _zones = zones;
        _last = new Rgb?[zones.Length];
        var cadence = new TransferCadence(board: true);
        Devices = zones.Select(zone => new LightDevice($"poly-{product:X4}-{zone.Id}", zone.Name, Description, zone.Leds,
            zone.Id is 0 or 1 or 2 or 3 or 7 ? DeviceClass.Strip : DeviceClass.Motherboard)
            { Cadence = cadence, Command = new(),
                DirectUsb = new(PolychromeProtocol.Vendor, product, zone.Id) { SwapRedGreen = zone.Swap } }).ToArray();
    }

    internal static bool Suitable(HidShape shape) => shape is
        { Error: 0, Page: >= 0xFF00, Input: PolychromeProtocol.Size, Output: PolychromeProtocol.Size };

    internal static Task<PolychromeOutput> ConnectAsync(CancellationToken token)
    {
        var (product, stream) = LightingPort.Open(UsbOwner.Polychrome, Suitable, token);
        return HandshakeAsync(product, stream, token);
    }

    private static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "华擎控制器未返回匹配的灯区数据。");

    private static async ValueTask Exchange(Stream port, byte[] send, byte[] reply, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await port.WriteAsync(send, token).ConfigureAwait(false);
        int n = await port.ReadAsync(reply, token).ConfigureAwait(false);
        // Windows includes the zero report ID. A partial input must not
        // inherit any data from the previous table or status response.
        if (n != reply.Length || reply[0] != 0) throw Invalid();
    }

    internal static async Task<PolychromeOutput> HandshakeAsync(ushort product, Stream port, CancellationToken token)
    {
        try
        {
            if (!PolychromeProtocol.Supported(product)) throw Invalid();
            var request = new byte[PolychromeProtocol.Size];
            var reply = new byte[PolychromeProtocol.Size];
            var counts = new byte[8];
            PolychromeProtocol.Query(request, 2);
            await Exchange(port, request, reply, token).ConfigureAwait(false);
            reply.AsSpan(5, 8).CopyTo(counts);
            PolychromeProtocol.Query(request, 3);
            await Exchange(port, request, reply, token).ConfigureAwait(false);
            byte swap = reply[5];
            PolychromeProtocol.Query(request, 1);
            await Exchange(port, request, reply, token).ConfigureAwait(false);
            var zones = PolychromeProtocol.Decode(counts, swap, reply[5]);

            // Confirm every advertised zone against the independent read-zone
            // response before the first write. No default all-zones fallback.
            foreach (var zone in zones)
            {
                request[1] = 0x11;
                request[3] = zone.Id;
                await Exchange(port, request, reply, token).ConfigureAwait(false);
                if (reply[4] != zone.Id || reply[5] is > 0x0F and not (0xE2 or 0xE3)) throw Invalid();
            }
            return new(product, port, zones);
        }
        catch { port.Dispose(); throw; }
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (int i = 0; i < _zones.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var next = ZoneSelection.Muted(Devices[i].Id, excluded) ? Rgb.Black : color;
            if (_last[i] == next) continue;
            _last[i] = null;
            PolychromeProtocol.Color(_packet, _zones[i], next);
            await Exchange(_port, _packet, _reply, cancellation).ConfigureAwait(false);
            _last[i] = next;
            Devices[i].Command!.Completed(next);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }
}
