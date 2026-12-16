using Luma.Core.Hardware;
using System.Runtime.InteropServices;

namespace Luma.Windows.Hardware;

internal sealed class LampOutput : ILightOutput
{
    private readonly List<LampNative.Lamp> _arrays = [];
    private readonly List<LightDevice> _devices = [];
    private readonly List<SkippedLight> _skipped = [];
    private long _next;
    private int _interval;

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
                return _arrays.All(a => a.Ready);
            }
            catch (COMException) { return false; }
        }
    }

    internal static bool IsAura(string id)
    {
        const string marker = "VID_0B05&PID_";
        var start = id.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0 || id.Length < start + marker.Length + 4) return false;
        return ushort.TryParse(id.AsSpan(start + marker.Length, 4), System.Globalization.NumberStyles.HexNumber,
            null, out var product) && AuraProtocol.Supported(product);
    }

    internal static bool HasDevices(bool omitAura = false)
    {
        try
        {
            using var timeout = new CancellationTokenSource(1200);
            return LampNative.Find(timeout.Token).Any(d => !omitAura || !IsAura(d.Id));
        }
        catch (Exception e) when (e is COMException or IOException or OperationCanceledException) { return false; }
    }

    internal static DeviceClass Category(int kind) => kind switch
    {
        1 => DeviceClass.Keyboard, 2 => DeviceClass.Mouse, 3 => DeviceClass.Gamepad,
        5 or 6 or 10 => DeviceClass.Light, 7 => DeviceClass.Case, _ => DeviceClass.Peripheral
    };

    internal static LampOutput Connect(CancellationToken cancellation, bool omitAura)
    {
        var result = new LampOutput();
        try
        {
            using var scope = new LampNative.Apartment();
            foreach (var info in LampNative.Find(cancellation))
            {
                if (omitAura && IsAura(info.Id)) continue;
                var item = new LightDevice(LightDevice.Key("lamp", info.Id),
                    string.IsNullOrWhiteSpace(info.Name) ? "Windows 动态照明设备" : info.Name,
                    "Windows LampArray", 0, DeviceClass.Peripheral) { SteelSeriesProduct = SteelSeriesUsb.Product(info.Id) };
                LampNative.Lamp? lamp = null;
                try
                {
                    lamp = LampNative.Open(info.Id, cancellation);
                    item = item with { LedCount = lamp.Count, Category = Category(lamp.Kind) };
                    if (lamp.Count < 1 || !lamp.Ready)
                        throw new IOException("设备暂时不可用。");
                    result._interval = Math.Max(result._interval, (int)Math.Ceiling(lamp.Interval.TotalMilliseconds));
                    result._arrays.Add(lamp);
                    result._devices.Add(item);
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

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        long wait = _next - Environment.TickCount64;
        if (wait > 0) await Task.Delay((int)Math.Min(1000, wait), cancellation).ConfigureAwait(false);
        using var scope = new LampNative.Apartment();
        for (int i = 0; i < _arrays.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_arrays[i].Ready) throw new DeviceBusyException("Windows 暂未授予灯光控制权。");
            _arrays[i].Paint(excluded.Contains(_devices[i].Id) ? Rgb.Black : color);
        }
        _next = Environment.TickCount64 + _interval;
    }

    public void Dispose()
    {
        foreach (var array in _arrays) array.Dispose();
        _arrays.Clear();
    }
}
