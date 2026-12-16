using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class AuraOutput : IHeaderOutput
{
    private readonly AuraInterface _device;
    private readonly Stream _io;
    private readonly AuraLayout _layout;
    private readonly ColorOrder _order;
    private readonly Rgb?[] _previous;
    private byte[]? _initialization;
    private readonly byte[] _packet = new byte[AuraProtocol.Size];

    public IReadOnlyList<LightDevice> Devices { get; }
    public string Description { get; }
    public bool IsAvailable => AuraHid.Enumerate().Any(d => d.Compatible && d.Path == _device.Path);

    private AuraOutput(AuraInterface device, Stream io, AuraLayout layout, ColorOrder order, string name)
    {
        _device = device;
        _io = io;
        _layout = layout;
        _order = order;
        _previous = new Rgb?[layout.Zones.Length];
        _initialization = AuraProtocol.HeaderInitialization(device.Product, layout);
        Description = $"{name}  ·  {layout.Firmware}";
        Devices = layout.Zones.Select(z => new LightDevice($"aura-{device.Product:X4}-{z.DirectChannel}",
            z.Label, z.IsBoard ? "ASUS Aura USB" : "可寻址灯带 / 风扇", z.LedCount,
            z.IsBoard ? DeviceClass.Motherboard : DeviceClass.Strip)).ToArray();
    }

    public static Task<AuraOutput> ConnectAsync(Preferences settings, CancellationToken ct)
    {
        var devices = AuraHid.Enumerate();
        var device = devices.FirstOrDefault(d => d.Compatible);
        if (device == null)
        {
            if (devices.Any(d => d.Error is 5 or 32))
                throw new DeviceBusyException("Aura 接口被占用，请先退出其他灯控软件。");
            throw new OutputIOException(OutputProblem.NoDevices, "未找到兼容的华硕 Aura USB 主板。可以尝试使用 OpenRGB SDK。");
        }

        ct.ThrowIfCancellationRequested();
        var name = AuraHid.BoardName;
        return HandshakeAsync(device, name, AuraHid.Open(device), settings, ct);
    }

    // The stream is owned by this connection, including during a failed or cancelled handshake.
    internal static async Task<AuraOutput> HandshakeAsync(AuraInterface device, string name, Stream io,
        Preferences settings, CancellationToken ct)
    {
        try
        {
            async Task<byte[]> Query(byte[] request, byte response)
            {
                var data = new byte[AuraProtocol.Size];
                ct.ThrowIfCancellationRequested();
                await io.WriteAsync(request, ct).ConfigureAwait(false);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var count = await io.ReadAsync(data, ct).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("Aura 接口已断开。");
                    if (count == data.Length && data[0] == AuraProtocol.Report && data[1] == response)
                        return data;
                }
                throw new IOException("Aura 控制器未返回有效信息。");
            }

            var model = await Query(AuraProtocol.QueryFirmware(), 0x02).ConfigureAwait(false);
            var config = await Query(AuraProtocol.QueryLayout(), 0x30).ConfigureAwait(false);
            var layout = AuraProtocol.Parse(model, config, settings.HeaderLeds);
            return new(device, io, layout, settings.Order, name);
        }
        catch { io.Dispose(); throw; }
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation) =>
        ApplyAsync(color, excluded, HeaderPhase.None, cancellation);

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation)
    {
        if (_initialization is { } start)
        {
            cancellation.ThrowIfCancellationRequested();
            await _io.WriteAsync(start, cancellation).ConfigureAwait(false);
            _initialization = null;
        }
        for (int i = 0; i < _layout.Zones.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var zone = _layout.Zones[i];
            var rgb = excluded.Contains(Devices[i].Id) ? Rgb.Black :
                zone.IsBoard ? color : AuraProtocol.Reorder(AuraProtocol.HeaderColor(zone.DirectChannel, phase, color), _order);
            if (_previous[i] == rgb) continue;
            if (_previous[i] == null)
                await _io.WriteAsync(AuraProtocol.DirectMode(zone), cancellation).ConfigureAwait(false);
            for (var offset = 0; offset < zone.LedCount;)
            {
                offset += AuraProtocol.Fill(_packet, zone, offset, rgb);
                await _io.WriteAsync(_packet, cancellation).ConfigureAwait(false);
            }
            _previous[i] = rgb;
        }
    }

    public void Dispose() => _io.Dispose();
}
