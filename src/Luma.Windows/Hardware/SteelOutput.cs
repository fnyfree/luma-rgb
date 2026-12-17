using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// Experimental, opt-in support for the vendor configuration interface of
// three-zone Aerox receivers. Never open a mouse, keyboard or multimedia input
// collection. No initialization, brightness, sleep, DPI, profile or flash commands.
internal sealed class SteelOutput : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private readonly Stream _port;
    private readonly byte[] _command = new byte[SteelSeriesUsb.ReportSize], _reply = new byte[SteelSeriesUsb.ReportSize];
    private int _resend;
    private volatile bool _disposed;
    private Rgb? _last;
    private readonly LightDevice _device;

    internal SteelOutput(ushort product, HidShape shape, Stream port)
    {
        if (!SteelSeriesUsb.Direct(product) || !Suitable(shape)) throw Unsupported();
        _port = port;
        _device = new($"aerox-{product:x4}", "赛睿 " + SteelSeriesUsb.Receiver(product), "SteelSeries", 3, DeviceClass.Mouse)
        {
            Cadence = new(), Command = new(), SteelSeriesProduct = product
        };
        Devices = [_device];
    }

    public string Description => "赛睿 2.4 GHz 直连";
    public bool IsAvailable => !_disposed;
    public bool NeedsWrite => Volatile.Read(ref _resend) != 0;
    public IReadOnlyList<LightDevice> Devices { get; }

    internal bool RequestReceiverRefresh()
    {
        if (_disposed) return false;
        Interlocked.Exchange(ref _resend, 1);
        return true;
    }

    internal static bool Suitable(HidShape shape) => HidProfile.Aerox.Matches(shape);

    private static OutputIOException Unsupported() => new(OutputProblem.NoDevices,
        "未找到匹配的 2.4 GHz 灯控接口，请唤醒鼠标并确认接收器型号。");

    internal static bool Candidate(string path) => SteelSeriesUsb.Product(path) is { } product &&
        SteelSeriesUsb.Direct(product) && UsbInterface.InterfaceNumber(path) == HidProfile.Aerox.Interface;

    internal static SteelOutput Connect(CancellationToken token)
    {
        string? selected = null;
        foreach (var path in AuraHid.PresentPaths())
        {
            token.ThrowIfCancellationRequested();
            if (!Candidate(path) || !Suitable(AuraHid.Shape(path))) continue;
            if (selected != null) throw new OutputIOException(OutputProblem.Protocol,
                "检测到多个匹配的接收器，请只连接一个后再试。");
            selected = path;
        }
        if (selected == null || SteelSeriesUsb.Product(selected) is not ushort model) throw Unsupported();
        token.ThrowIfCancellationRequested();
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
        for (int i = 0; i < 3; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            SteelSeriesUsb.ZoneColor(_command, i, target);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(250);
            bool accepted = false;
            try
            {
                await _port.WriteAsync(_command.AsMemory(), timeout.Token).ConfigureAwait(false);
                for (int n = 0; n < 8; n++)
                {
                    int length = await _port.ReadAsync(_reply.AsMemory(), timeout.Token).ConfigureAwait(false);
                    if (length == 0) throw new EndOfStreamException();
                    if (!SteelSeriesUsb.ColorAcknowledged(_reply.AsSpan(0, length))) continue;
                    accepted = true;
                    break;
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            finally { Array.Clear(_reply); }
            if (!accepted) throw new OutputIOException(OutputProblem.ReceiverAsleep,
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
