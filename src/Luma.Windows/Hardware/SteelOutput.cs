using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// Experimental, opt-in support for the vendor configuration interface of
// supported wired mice and receivers. Never open a mouse, keyboard or multimedia input
// collection. No initialization, brightness, sleep, DPI, profile or flash commands.
internal sealed class SteelOutput : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private readonly Stream _port;
    private readonly ushort _product;
    private readonly bool _wireless;
    private readonly byte[] _command = new byte[SteelSeriesUsb.ReportSize], _reply = new byte[SteelSeriesUsb.ReportSize];
    private int _resend;
    private volatile bool _disposed;
    private Rgb? _last;
    private readonly LightDevice _device;

    internal SteelOutput(ushort product, HidShape shape, Stream port)
    {
        if (!SteelSeriesUsb.Native(product) || !Suitable(shape)) throw Unsupported();
        _port = port;
        _product = product;
        _wireless = SteelSeriesUsb.Radio(product);
        string prefix = SteelSeriesUsb.Direct(product) ? "aerox" : "steel";
        _device = new($"{prefix}-{product:x4}", "赛睿 " + SteelSeriesUsb.Mouse(product), "SteelSeries",
            SteelSeriesUsb.Zones(product), DeviceClass.Mouse)
        {
            Cadence = new(), Command = new(), SteelSeriesProduct = product
        };
        Devices = [_device];
    }

    public string Description => _wireless ? "赛睿 2.4 GHz 直连" : "赛睿有线直连";
    public bool IsAvailable => !_disposed;
    public bool NeedsWrite => Volatile.Read(ref _resend) != 0;
    public IReadOnlyList<LightDevice> Devices { get; }

    internal bool RequestReceiverRefresh()
    {
        if (_disposed || !_wireless) return false;
        Interlocked.Exchange(ref _resend, 1);
        return true;
    }

    internal static bool Suitable(HidShape shape) => HidProfile.Aerox.Matches(shape);

    private static OutputIOException Unsupported() => new(OutputProblem.NoDevices,
        "未找到匹配的赛睿灯控接口，请确认型号和连接方式。");

    internal static bool Candidate(string path) => Candidate(path, true, false);
    internal static bool Candidate(string path, bool original, bool extra) =>
        SteelSeriesUsb.Product(path) is { } product &&
        (original && SteelSeriesUsb.Direct(product) || extra && SteelSeriesUsb.Extra(product)) &&
        UsbInterface.InterfaceNumber(path) == HidProfile.Aerox.Interface;

    internal static (string Path, ushort Product) SelectInterface(Preferences settings, UsbOwner owners,
        IEnumerable<string> paths, Func<string, HidShape> describe, CancellationToken token)
    {
        bool extra = (settings.DirectUsb & UsbLighting.SteelExtra) != 0;
        // Selecting the original manual output is itself explicit permission
        // for the six original receivers. Auto always sets one of the flags.
        bool original = settings.DirectSteelSeries || !extra;
        string? selected = null;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!Candidate(path, original, extra)) continue;
            // Discovery and open can see different receivers. An opt-in cannot
            // take a family still assigned to LampArray. Wait for a new plan.
            if (!LampOutput.Claimed(path, owners))
                throw new OutputIOException(OutputProblem.NoDevices, "赛睿设备已变化，等待重新检测。");
            var metadata = describe(path);
            if (metadata.Error != 0) throw new DeviceBusyException("赛睿灯控接口正忙，请先退出 GG。");
            if (!Suitable(metadata)) continue;
            if (selected != null) throw new OutputIOException(OutputProblem.Protocol,
                "检测到多个赛睿灯控接口，请只保留一个已启用的接口。");
            selected = path;
        }
        if (selected == null || SteelSeriesUsb.Product(selected) is not ushort model) throw Unsupported();
        token.ThrowIfCancellationRequested();
        return (selected, model);
    }

    internal static SteelOutput Connect(Preferences settings, UsbOwner owners, CancellationToken token)
    {
        var (selected, model) = SelectInterface(settings, owners, AuraHid.PresentPaths(), AuraHid.Shape, token);
        var handle = File.OpenHandle(selected, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite,
            FileOptions.Asynchronous);
        try
        {
            var shape = AuraHid.Metadata(handle);
            if (!Suitable(shape)) throw Unsupported();
            return new(model, shape, new FileStream(handle, FileAccess.ReadWrite, 1, true));
        }
        catch { handle.Dispose(); throw; }
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool muted = excluded.Contains(_device.Id);
        var target = muted ? Rgb.Black : color;
        bool force = Interlocked.Exchange(ref _resend, 0) != 0;
        if (_last == target && (!force || muted)) return;
        _last = null;
        // A single outstanding command keeps echoes associated with the current
        // zone. Ignore asynchronous radio status packets. Never mark a timed-out
        // or partially delivered frame as successful, and never keep it queued.
        using var timeout = _wireless ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
        for (int i = 0; i < _device.LedCount; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            SteelSeriesUsb.ZoneColor(_command, _product, i, target);
            if (timeout == null)
            {
                await _port.WriteAsync(_command.AsMemory(), cancellation).ConfigureAwait(false);
                if (_product == 0x1850) await Task.Delay(2, cancellation).ConfigureAwait(false);
                continue;
            }
            timeout.CancelAfter(250);
            bool accepted = false;
            try
            {
                await _port.WriteAsync(_command.AsMemory(), timeout.Token).ConfigureAwait(false);
                for (int n = 0; n < 8; n++)
                {
                    int length = await _port.ReadAsync(_reply.AsMemory(), timeout.Token).ConfigureAwait(false);
                    if (length == 0) throw new EndOfStreamException();
                    if (!SteelSeriesUsb.ColorAcknowledged(_reply.AsSpan(0, length), _command[1])) continue;
                    accepted = true;
                    break;
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            finally { Array.Clear(_reply); }
            cancellation.ThrowIfCancellationRequested();
            if (!accepted || timeout.IsCancellationRequested) throw new OutputIOException(OutputProblem.ReceiverAsleep,
                "赛睿接收器未确认颜色。请唤醒鼠标，再点「重新连接」。");
        }
        _device.Command!.Completed(target);
        _last = target;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _port.Dispose();
    }
}
