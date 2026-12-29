using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class UniHubOutput : ILightOutput
{
    private readonly Stream _port;
    private readonly UniFanLayout _layout;
    private readonly Rgb?[] _sent = new Rgb?[4];
    private readonly byte[] _packet = new byte[UniHubProtocol.Size];
    private readonly UsbPause _pause;
    private bool _disposed;
    public bool IsAvailable => !_disposed;
    public bool ReuseWriteDeadline => true;
    public string Description => "联力 UNI HUB SL V2";
    public IReadOnlyList<LightDevice> Devices { get; }

    internal static UniHubOutput Connect(UniFanLayout layout, CancellationToken token)
    {
        if (!layout.Valid || layout == default) throw Unknown();
        var port = LightingPort.Open(UsbOwner.UniHub, HidProfile.UniHub.Matches, token);
        return Open(port.Product, layout, port.Stream);
    }

    private static OutputIOException Unknown() =>
        new(OutputProblem.Protocol, "请核对联力 SL V2 控制器和每口的风扇数量。");

    internal static UniHubOutput Open(ushort product, UniFanLayout layout, Stream stream)
    {
        try
        {
            if (!UniHubProtocol.Supported(product) || !layout.Valid || layout == default) throw Unknown();
            return new(product, layout, stream);
        }
        catch { stream.Dispose(); throw; }
    }

    private UniHubOutput(ushort product, UniFanLayout layout, Stream stream)
    {
        _port = stream;
        _layout = layout;
        var cadence = new TransferCadence();
        Devices = Enumerable.Range(0, 4).Where(i => layout.Count(i) > 0).Select(i =>
            new LightDevice($"unisl-{product:X4}-{i + 1}", $"联力 SL V2 灯口 {i + 1}", Description,
                layout.Count(i) * UniHubProtocol.LedsPerFan, DeviceClass.Cooler)
                { Cadence = cadence, Command = new(), DirectUsb = new(UniHubProtocol.Vendor, product, i + 1) }).ToArray();
        _pause = new();
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int active = 0;
        for (int i = 0; i < 4; i++)
        {
            int fans = _layout.Count(i);
            if (fans == 0) continue;
            var device = Devices[active++];
            Rgb target = excluded.Contains(device.Id) ? Rgb.Black : color;
            if (_sent[i] == target) continue;
            _sent[i] = null;
            for (int part = 0; part < 3; part++)
            {
                cancellation.ThrowIfCancellationRequested();
                UniHubProtocol.Frame(_packet, i, fans, target, part);
                await _port.WriteAsync(_packet, cancellation).ConfigureAwait(false);
                await _pause.Wait(5, cancellation).ConfigureAwait(false);
            }
            _sent[i] = target;
            device.Command!.Completed(target);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pause.Dispose();
        _port.Dispose();
    }
}
