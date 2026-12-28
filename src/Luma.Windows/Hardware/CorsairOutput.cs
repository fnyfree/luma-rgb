using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class CorsairOutput : ILightOutput
{
    private readonly Stream _stream;
    private readonly TimeProvider _time;
    private readonly byte[] _out = new byte[CorsairProtocol.Size], _in = new byte[CorsairProtocol.ReplySize];
    private readonly Rgb?[] _sent;
    private readonly Rgb[] _targets;
    private long _frame;
    private bool _disposed;

    public IReadOnlyList<LightDevice> Devices { get; }
    public bool ReuseWriteDeadline => true;
    public bool IsAvailable => !_disposed;
    public bool NeedsWrite => _time.GetElapsedTime(_frame) >= TimeSpan.FromSeconds(4);
    public string Description => "CORSAIR Lighting Node";

    private CorsairOutput(Stream stream, TimeProvider time, ushort product, int length, string version)
    {
        _stream = stream;
        _time = time;
        _sent = new Rgb?[CorsairProtocol.Ports(product)];
        _targets = new Rgb[_sent.Length];
        var cadence = new TransferCadence();
        Devices = Enumerable.Range(0, _sent.Length).Select(i =>
            new LightDevice($"corsair-{product:X4}-{i + 1}", $"CORSAIR LED {i + 1}", Description, length, DeviceClass.Strip)
                { Cadence = cadence, Command = new(), ControllerFirmware = version,
                    DirectUsb = new(CorsairProtocol.Vendor, product, i + 1) }).ToArray();
    }

    internal static bool Suitable(HidShape shape) => shape is
        { Error: 0, Page: >= 0xFF00, Input: CorsairProtocol.ReplySize, Output: CorsairProtocol.Size };

    internal static Task<CorsairOutput> ConnectAsync(int length, CancellationToken token)
    {
        var (product, stream) = LightingPort.Open(UsbOwner.Corsair, Suitable, token);
        return HandshakeAsync(product, length, stream, TimeProvider.System, token);
    }

    internal static async Task<CorsairOutput> HandshakeAsync(ushort product, int length, Stream stream,
        TimeProvider time, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (CorsairProtocol.Ports(product) == 0 || length is < 1 or > CorsairProtocol.Limit)
                throw new OutputIOException(OutputProblem.Protocol, "海盗船灯口布局不匹配。");
            var request = new byte[CorsairProtocol.Size];
            var reply = new byte[CorsairProtocol.ReplySize];
            CorsairProtocol.Query(request);
            await stream.WriteAsync(request, token).ConfigureAwait(false);
            int read = await stream.ReadAsync(reply, token).ConfigureAwait(false);
            return new(stream, time, product, length, CorsairProtocol.Firmware(reply.AsSpan(0, read)));
        }
        catch { stream.Dispose(); throw; }
    }

    private async ValueTask Exchange(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _stream.WriteAsync(_out, token).ConfigureAwait(false);
        int n = await _stream.ReadAsync(_in, token).ConfigureAwait(false);
        if (!CorsairProtocol.Acknowledged(_in.AsSpan(0, n)))
            throw new OutputIOException(OutputProblem.Protocol, "海盗船灯光控制器未确认本次传输。");
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        bool changed = false;
        for (int port = 0; port < _sent.Length; port++)
        {
            var light = Devices[port];
            var rgb = _targets[port] = ZoneSelection.Muted(light.Id, excluded) ? Rgb.Black : color;
            if (_sent[port] == rgb) continue;
            changed = true;
            if (_sent[port] == null)
            {
                CorsairProtocol.Software(_out, port);
                await Exchange(cancellation).ConfigureAwait(false);
            }
            // No successful frame can be reported until every changed port
            // and the shared latch have acknowledged the transfer.
            _sent[port] = null;
            for (int offset = 0; offset < light.LedCount; offset += CorsairProtocol.Chunk)
            {
                int n = Math.Min(CorsairProtocol.Chunk, light.LedCount - offset);
                for (int plane = 0; plane < 3; plane++)
                {
                    CorsairProtocol.Plane(_out, port, offset, n, plane, plane == 0 ? rgb.R : plane == 1 ? rgb.G : rgb.B);
                    await Exchange(cancellation).ConfigureAwait(false);
                }
            }
        }
        // Reuse the tray heartbeat instead of adding a keepalive thread.
        if (!changed && !NeedsWrite) return;
        CorsairProtocol.Display(_out);
        await Exchange(cancellation).ConfigureAwait(false);
        _frame = _time.GetTimestamp();
        for (int i = 0; i < _sent.Length; i++)
        {
            if (_sent[i] != null) continue;
            _sent[i] = _targets[i];
            Devices[i].Command!.Completed(_targets[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}
