using Luma.Core.Hardware;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Luma.Windows.Hardware;

internal interface ILampEndpoint : IDisposable
{
    bool Ready { get; }
    void Paint(Rgb color);
}

internal sealed class LampOutput : IAnimatedOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private sealed class Target(ILampEndpoint array, int interval)
    {
        internal readonly ILampEndpoint Array = array;
        internal readonly int Interval = interval;
        internal Rgb? Last;
        internal long Next;
    }

    private readonly List<Target> _arrays = [];
    private readonly List<LightDevice> _devices = [];
    private readonly TransferCadence _cadence = new();
    private readonly List<SkippedLight> _skipped = [];
    internal Func<long> Clock { get; init; } = static () => IAnimatedOutput.ClockMs;
    public long PendingAt { get; private set; }
    public bool NeedsWrite => PendingAt != 0;

    public IReadOnlyList<LightDevice> Devices => _devices;
    public IReadOnlyList<SkippedLight> Skipped => _skipped;
    public string Description => $"Windows 动态照明  ·  {_arrays.Count} 台设备";
    public bool IsAvailable
    {
        get
        {
            if (_arrays.Count == 0) return false;
            try
            {
                using var scope = new LampNative.Apartment();
                return _arrays.All(a => a.Array.Ready);
            }
            catch (COMException) { return false; }
        }
    }

    internal static bool Claimed(string path, UsbOwner owners) => owners != UsbOwner.None &&
        (owners & (UsbModel.Lamp(path) switch
        {
            { Vendor: AuraProtocol.Vendor, Product: var pid } =>
                AuraProtocol.Addressable(pid) ? UsbOwner.Addressable : UsbOwner.Aura,
            { Vendor: FusionProtocol.Vendor } => UsbOwner.Fusion,
            { Vendor: 0x1462 } => UsbOwner.Mystic,
            { Vendor: 0x1038, Product: var pid } when SteelSeriesUsb.Direct(pid) => UsbOwner.Steel,
            var model => LightingPort.Owner(model)
        })) != 0;

    internal static bool HasDevices(UsbOwner owners = UsbOwner.None)
    {
        try
        {
            using var timeout = new CancellationTokenSource(1200);
            return LampNative.Find(timeout.Token).Any(d => !Claimed(d.Id, owners));
        }
        catch (Exception e) when (e is COMException or IOException or OperationCanceledException) { return false; }
    }

    internal static DeviceClass Category(int kind) => kind switch
    {
        1 => DeviceClass.Keyboard, 2 => DeviceClass.Mouse, 3 => DeviceClass.Gamepad,
        5 or 6 or 10 => DeviceClass.Light, 7 => DeviceClass.Case, _ => DeviceClass.Peripheral
    };

    internal static LightDevice Describe(LampNative.Descriptor info)
    {
        var model = UsbModel.Lamp(info.Id, includeOtherModels: true).GetValueOrDefault();
        return new LightDevice(LightDevice.Key("lamp", info.Id),
            string.IsNullOrWhiteSpace(info.Name) ? "Windows 动态照明设备" : info.Name,
            "Windows LampArray", 0, DeviceClass.Peripheral)
        {
            SteelSeriesProduct = SteelSeriesUsb.Product(info.Id),
            WindowsLamp = new(model.Vendor, model.Product, null)
        };
    }

    internal void Add(ILampEndpoint lamp, LightDevice item, TimeSpan minimum)
    {
        int interval = (int)Math.Clamp(Math.Ceiling(minimum.TotalMilliseconds), 0, 1000);
        _arrays.Add(new(lamp, interval));
        _devices.Add(item with
        {
            WindowsLamp = item.WindowsLamp.GetValueOrDefault() with { IntervalMs = interval },
            Cadence = _cadence, Command = new(), Delivery = new()
        });
    }

    internal static LampOutput Connect(CancellationToken cancellation, UsbOwner owners)
    {
        var result = new LampOutput();
        try
        {
            using var scope = new LampNative.Apartment();
            foreach (var info in LampNative.Find(cancellation))
            {
                if (Claimed(info.Id, owners)) continue;
                var item = Describe(info);
                LampNative.Lamp? lamp = null;
                try
                {
                    lamp = LampNative.Open(info.Id, cancellation);
                    item = item with { LedCount = lamp.Count, Category = Category(lamp.Kind) };
                    if (lamp.Count < 1 || !lamp.Ready)
                        throw new IOException("设备暂时不可用。");
                    result.Add(lamp, item, lamp.Interval);
                    lamp = null;
                }
                catch (Exception e) when (e is IOException or COMException or UnauthorizedAccessException)
                {
                    result._skipped.Add(SkippedLight.Known(item, SkipCause.LampUnavailable, e.HResult));
                }
                finally { lamp?.Dispose(); }
            }
            if (result.Devices.Count == 0 && result.Skipped.Count == 0)
                throw new OutputIOException(OutputProblem.NoDevices, "没有可用的 LampArray。请检查动态照明、亮度及前台应用控制权限。");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public ValueTask ApplyAnimationAsync(Rgb color, string[] excluded, HeaderPhase phase,
        CancellationToken cancellation, AnimationSample sample)
    {
        // OutputClock supplies the newest color on each tick. Keep only a
        // deadline for a slower endpoint, never a queue of outdated colors.
        PaintDue(color, excluded, cancellation, animation: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        // Manual changes and shutdown must reach even the slowest device.
        // Paint the ready ones before waiting, and do not hold COM across await.
        while (true)
        {
            PaintDue(color, excluded, cancellation, animation: false);
            if (PendingAt == 0) return;
            int wait = (int)Math.Clamp(PendingAt - Clock(), 1, 1000);
            await Task.Delay(wait, cancellation).ConfigureAwait(false);
        }
    }

    private void PaintDue(Rgb color, string[] excluded, CancellationToken cancellation, bool animation)
    {
        PendingAt = 0;
        using var scope = new LampNative.Apartment();
        for (int i = 0; i < _arrays.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var endpoint = _arrays[i];
            var device = _devices[i];
            var target = excluded.Contains(device.Id) ? Rgb.Black : color;
            if (endpoint.Last == target) continue;
            if (endpoint.Next > Clock())
            {
                if (PendingAt == 0 || endpoint.Next < PendingAt) PendingAt = endpoint.Next;
                continue;
            }
            if (!endpoint.Array.Ready) throw new DeviceBusyException("Windows 暂未授予灯光控制权。");
            var started = Stopwatch.GetTimestamp();
            endpoint.Array.Paint(target);
            device.Delivery!.Written(started, animation);
            endpoint.Next = Clock() + endpoint.Interval;
            endpoint.Last = target;
            device.Command!.Completed(target);
        }
    }

    public void Dispose()
    {
        foreach (var array in _arrays) array.Array.Dispose();
        _arrays.Clear();
    }
}
