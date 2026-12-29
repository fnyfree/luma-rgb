using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class NzxtOutput : ILightOutput
{
    private readonly Stream _stream;
    private readonly ushort _product;
    private readonly NzxtProtocol.Port[] _ports;
    private readonly Rgb?[] _last;
    private readonly byte[] _report = new byte[NzxtProtocol.Size];
    private bool _disposed;

    public bool ReuseWriteDeadline => true;
    public bool IsAvailable => !_disposed;
    public string Description => NzxtProtocol.Kraken(_product) ? "NZXT Kraken" :
        NzxtProtocol.Rgb2023(_product) ? "NZXT RGB 2023" : "NZXT HUE 2";
    public IReadOnlyList<LightDevice> Devices { get; }

    private NzxtOutput(Stream stream, ushort product, NzxtProtocol.Port[] ports)
    {
        _stream = stream;
        _product = product;
        _ports = ports;
        _last = new Rgb?[ports.Length];
        var cadence = new TransferCadence();
        string Title(int number) => !NzxtProtocol.Kraken(product) ? $"NZXT LED {number}" : number switch
        {
            1 => "Kraken 外接灯口", 2 => "Kraken 灯环", _ => "Kraken 标志"
        };
        Devices = ports.Select(port => new LightDevice($"nzxt-{product:X4}-{port.Number}", Title(port.Number),
            Description, port.Leds, NzxtProtocol.Kraken(product) && port.Number > 1 ? DeviceClass.Cooler : DeviceClass.Strip)
                { Cadence = cadence, Command = new(),
                DirectUsb = new(NzxtProtocol.Vendor, product, port.Number) }).ToArray();
    }

    internal static bool Suitable(HidShape shape) => shape is
        { Error: 0, Page: >= 0xFF00, Input: NzxtProtocol.Size, Output: NzxtProtocol.Size };

    internal static async Task<NzxtOutput> ConnectAsync(UsbOwner owner, CancellationToken token)
    {
        if (owner is not (UsbOwner.Nzxt or UsbOwner.Kraken)) throw new ArgumentOutOfRangeException(nameof(owner));
        var (product, stream) = LightingPort.Open(owner, Suitable, token);
        return await HandshakeAsync(product, stream, token).ConfigureAwait(false);
    }

    internal static async Task<NzxtOutput> HandshakeAsync(ushort product, Stream stream, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (NzxtProtocol.Channels(product) == 0)
                throw new OutputIOException(OutputProblem.Protocol, "不支持此 NZXT 控制器的灯光协议。");
            var report = new byte[NzxtProtocol.Size];
            NzxtProtocol.Query(report);
            await stream.WriteAsync(report, token).ConfigureAwait(false);
            // Some controllers interleave sensor packets. Never treat one as
            // an accessory list or enable polling just to obtain a response.
            for (int i = 0; i < 12; i++)
            {
                int n = await stream.ReadAsync(report, token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                if (n != report.Length || report[0] != 0x21 || report[1] != 3) continue;
                return new(stream, product, NzxtProtocol.Parse(product, report));
            }
            throw new OutputIOException(OutputProblem.Protocol, "NZXT 未返回有效的灯口信息。");
        }
        catch { stream.Dispose(); throw; }
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        byte lit = 0, dark = 0;
        for (int i = 0; i < _ports.Length; i++)
        {
            var target = ZoneSelection.Muted(Devices[i].Id, excluded) ? Rgb.Black : color;
            if (_last[i] == target) continue;
            if (target == Rgb.Black) dark |= _ports[i].Mask;
            else lit |= _ports[i].Mask;
        }
        if (dark != 0) await Send(dark, Rgb.Black, cancellation).ConfigureAwait(false);
        if (lit != 0) await Send(lit, color, cancellation).ConfigureAwait(false);
    }

    private async ValueTask Send(byte mask, Rgb color, CancellationToken token)
    {
        for (int i = 0; i < _ports.Length; i++)
            if ((mask & _ports[i].Mask) != 0) _last[i] = null;
        NzxtProtocol.Pixels(_report, mask, color);
        await _stream.WriteAsync(_report, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _report[1] = 0x11;
        await _stream.WriteAsync(_report, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        NzxtProtocol.Apply(_report, mask, _product);
        await _stream.WriteAsync(_report, token).ConfigureAwait(false);
        for (int i = 0; i < _ports.Length; i++)
        {
            if ((mask & _ports[i].Mask) == 0) continue;
            _last[i] = color;
            Devices[i].Command!.Completed(color);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}
