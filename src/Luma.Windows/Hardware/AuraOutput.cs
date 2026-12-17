using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

internal sealed class AuraOutput : IHeaderOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private readonly AuraInterface _device;
    private readonly Stream _io;
    private readonly AuraLayout _layout;
    private readonly ColorOrder _order;
    private readonly Rgb?[] _previous;
    private HidWriteWindow? _window;
    // A desktop check supplies a window over a scripted controller, the only way to
    // leave a cancelled report pending.
    private readonly Func<HidWriteWindow>? _newWindow;
    private bool _serial;
    private byte[]? _initialization;
    private readonly byte[] _packet = new byte[AuraProtocol.Size];

    public IReadOnlyList<LightDevice> Devices { get; }
    public string Description { get; }
    private readonly bool _addressable;
    public bool IsAvailable => AuraHid.Enumerate(_addressable).Any(d => d.Compatible && d.Path == _device.Path);

    private AuraOutput(AuraInterface device, Stream io, AuraLayout layout, ColorOrder order, string name,
        Func<HidWriteWindow>? window = null)
    {
        _device = device;
        _newWindow = window;
        _addressable = AuraProtocol.Addressable(device.Product);
        _io = io;
        _layout = layout;
        _order = order;
        _previous = new Rgb?[layout.Zones.Length];
        _initialization = AuraProtocol.HeaderInitialization(device.Product, layout);
        Description = $"{name}  ·  {layout.Firmware}";
        var cadence = new TransferCadence(board: true);
        Devices = layout.Zones.Select(z => new LightDevice($"aura-{device.Product:X4}-{z.DirectChannel}",
            z.Label, z.IsBoard ? "ASUS Aura USB" : "可寻址灯带 / 风扇", z.LedCount,
            z.IsBoard ? DeviceClass.Motherboard : DeviceClass.Strip)
            {
                Cadence = cadence, ControllerFirmware = layout.Firmware, Command = new(),
                ArgbPort = z.IsBoard ? null : (byte)(z.DirectChannel + 1)
            }).ToArray();
    }

    public static Task<AuraOutput> ConnectAsync(Preferences settings, CancellationToken ct)
    {
        bool addressable = settings.Output == OutputKind.AuraAddressable;
        var devices = AuraHid.Enumerate(addressable);
        if (addressable && devices.Count(d => d.Compatible) > 1)
            throw new OutputIOException(OutputProblem.Protocol, "发现多个华硕独立 ARGB 控制器，为避免误选已暂停连接。");
        var device = devices.FirstOrDefault(d => d.Compatible);
        if (device == null)
        {
            if (devices.Any(d => d.Error is 5 or 32))
                throw new DeviceBusyException("Aura 接口被占用，请先退出其他灯控软件。");
            throw new OutputIOException(OutputProblem.NoDevices, addressable
                ? "未找到匹配的华硕独立 ARGB 接口。请检查 USB 接口描述。"
                : "未找到兼容的华硕 Aura USB 主板。可以尝试使用 OpenRGB SDK。");
        }

        ct.ThrowIfCancellationRequested();
        var name = addressable ? "华硕独立 ARGB" : AuraHid.BoardName;
        return HandshakeAsync(device, name, AuraHid.Open(device), settings, ct);
    }

    // The stream is owned by this connection, including during a failed or cancelled handshake.
    internal static async Task<AuraOutput> HandshakeAsync(AuraInterface device, string name, Stream io,
        Preferences settings, CancellationToken ct, Func<HidWriteWindow>? window = null)
    {
        try
        {
            bool addressable = AuraProtocol.Addressable(device.Product);
            if (!device.Compatible || addressable != (settings.Output == OutputKind.AuraAddressable))
                throw new InvalidDataException("华硕灯效接口类型不符。");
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
            if (addressable && layout.Zones.Any(zone => zone.IsBoard))
                throw new InvalidDataException("独立 ARGB 接口返回了主板布局，已停止发送。");
            return new(device, io, layout, settings.Order, name, window);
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
                await _io.WriteAsync(_addressable ? AuraProtocol.AddressableMode(zone) : AuraProtocol.DirectMode(zone),
                    cancellation).ConfigureAwait(false);
            int offset = 0;
            if (!_serial && !_addressable && !zone.IsBoard && zone.LedCount > 40 &&
                _io is FileStream { IsAsync: true } file)
            {
                HidWriteWindow.Reclaim();
                if (HidWriteWindow.HasRoom(header: true))
                {
                    // A retired window keeps its pinned buffers for the kernel until every
                    // stuck operation completes; a later frame needs a fresh one.
                    if (_window is not { Usable: true })
                        _window = _newWindow is { } make ? make() : new HidWriteWindow(header: true);
                    var window = _window;
                    try { offset = window.StageHeader(file.SafeFileHandle, zone, rgb, cancellation); }
                    catch (IOException e) when (HidWriteWindow.ReplaysSerially(e.HResult))
                    {
                        // An exception filter runs before the group has drained, so the
                        // window is only judged here. A retired one still has reports in
                        // flight: nothing may follow them on this connection, and the
                        // original error is left for the connection reset.
                        if (!window.Usable) throw;
                        cancellation.ThrowIfCancellationRequested();
                        // Nothing of a drained group reached the lights: the final packet is the
                        // only one that applies the color, so this frame is replayed report by
                        // report and this connection keeps that path. A refusal proves the
                        // controller cannot queue reports; one cut short or left pending only
                        // shows that this group failed. A new connection tries a window again.
                        _serial = true;
                    }
                }
            }
            while (offset < zone.LedCount)
            {
                cancellation.ThrowIfCancellationRequested();
                offset += AuraProtocol.Fill(_packet, zone, offset, rgb);
                await _io.WriteAsync(_packet, cancellation).ConfigureAwait(false);
            }
            Devices[i].Command!.Completed(rgb);
            _previous[i] = rgb;
        }
    }

    public void Dispose()
    {
        _window?.Dispose();
        _io.Dispose();
    }
}
