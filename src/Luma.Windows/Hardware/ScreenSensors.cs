using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace Luma.Windows.Hardware;

internal readonly record struct MonitorSample(int? CpuTemp, int? CpuUsage, int? GpuTemp, int? GpuUsage,
    string? Graphics, bool Afterburner)
{
    public bool HwInfo { get; init; }
    public bool Adl { get; init; }
    public bool Nvml { get; init; }
    public bool CoreTemp { get; init; }
    public MemoryChipset CpuDirect { get; init; }
    internal static MonitorSample Example => new(53, 26, 42, 14, null, false);
}

/// <summary>Read-only measurements. Never start an external monitor or install a kernel driver.</summary>
internal sealed class ScreenSensors : IDisposable
{
    private readonly SharedSensors _shared = new();
    private readonly RadeonSensors _radeon = new();
    private readonly CpuThermometer _thermal = new(PawnBus.Thermal.Open, TimeProvider.System);
    private long _total, _idle;
    private bool _nvml;
    private long _nextNv, _nextMonitor;
    private nint _device;
    private string? _graphics;

    internal MonitorSample Read(bool directCpu = false)
    {
        int? cpu = CpuUsage();
        var sample = _thermal.Sample(directCpu, ReadMonitor());
        if (sample.GpuTemp.HasValue && sample.GpuUsage.HasValue)
            return _shared.Supplement(sample with { CpuUsage = sample.CpuUsage ?? cpu });
        var gpu = ReadNvidia();
        if (!gpu.GpuTemp.HasValue && !gpu.GpuUsage.HasValue) gpu = _radeon.Read();
        return _shared.Supplement(Combine(sample, cpu, gpu));
    }

    // A temperature from one board and load from another would be misleading.
    // Prefer a complete pair. Fill a gap only when both sources name the same GPU.
    internal static MonitorSample Combine(MonitorSample monitor, int? cpu, MonitorSample driver)
    {
        var sample = monitor with { CpuUsage = monitor.CpuUsage ?? cpu };
        if (driver.GpuTemp == null && driver.GpuUsage == null) return sample;
        bool same = !string.IsNullOrEmpty(driver.Graphics) &&
            driver.Graphics.Equals(monitor.Graphics, StringComparison.OrdinalIgnoreCase);
        if (!same && (monitor.GpuTemp != null || monitor.GpuUsage != null) &&
            (driver.GpuTemp == null || driver.GpuUsage == null)) return sample;
        return sample with
        {
            GpuTemp = driver.GpuTemp ?? (same ? sample.GpuTemp : null),
            GpuUsage = driver.GpuUsage ?? (same ? sample.GpuUsage : null),
            Graphics = driver.Graphics, Adl = driver.Adl, Nvml = driver.Nvml
        };
    }

    private MonitorSample ReadMonitor()
    {
        if (Environment.TickCount64 < _nextMonitor) return default;
        try
        {
            using var map = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read);
            using var data = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return Parse(data, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException)
        {
            // A missing optional producer should not throw on every sensor sample.
            _nextMonitor = Environment.TickCount64 + 30000;
            return default;
        }
    }

    // Public MSI Afterburner monitoring SDK, MAHM v2. Only use the four requested aggregate
    // sources. The polling timestamp and finite range check exclude stale and FLT_MAX readings.
    internal static MonitorSample Parse(MemoryMappedViewAccessor data, long now)
    {
        if (data.Capacity < 32 || data.ReadUInt32(0) != 0x4d41484d || data.ReadUInt32(4) >> 16 != 2) return default;
        long header = data.ReadUInt32(8), count = data.ReadUInt32(12), stride = data.ReadUInt32(16);
        long time = data.ReadUInt32(20), cards = data.ReadUInt32(24), cardSize = data.ReadUInt32(28);
        if (Math.Abs(time - now) > 12 || header is < 32 or > 65536 || count is < 1 or > 4096 ||
            stride is < 1324 or > 16384 || cards > 64 || cards > 0 && cardSize is < 780 or > 16384 ||
            header + count * stride + cards * cardSize > data.Capacity) return default;
        uint selected = 0;
        int best = -1;
        string? graphics = null;
        var name = new byte[260];
        for (uint n = 0; n < cards; n++)
        {
            data.ReadArray(header + count * stride + n * cardSize + 520, name, 0, name.Length);
            int length = Array.IndexOf(name, (byte)0);
            if (length <= 0) continue;
            string model = Encoding.ASCII.GetString(name, 0, length).Trim();
            if (model.Length is 0 or > 96 || model.Any(char.IsControl)) continue;
            int rank = model.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("Arc(TM) A", StringComparison.OrdinalIgnoreCase) ? 2 :
                model.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            if (rank <= best) continue;
            best = rank;
            graphics = model;
            selected = n;
        }
        int? ct = null, cu = null, gt = null, gu = null;
        for (int n = 0; n < count; n++)
        {
            var pos = header + n * stride;
            uint gpu = data.ReadUInt32(pos + 1316);
            uint kind = data.ReadUInt32(pos + 1320);
            int? value = Measurement(data.ReadSingle(pos + 1300), kind is 0 or 0x80 ? 130 : 100);
            switch (kind)
            {
                case 0 when gpu == selected: gt = value; break;
                case 0x30 when gpu == selected: gu = value; break;
                case 0x80 when gpu == uint.MaxValue: ct = value; break;
                case 0x90 when gpu == uint.MaxValue: cu = value; break;
            }
        }
        if (data.ReadUInt32(0) != 0x4d41484d || data.ReadUInt32(20) != time) return default;
        return new(ct, cu, gt, gu, graphics, true);
    }

    private static int? Measurement(float value, int limit) => float.IsFinite(value) && value >= 0 && value <= limit
        ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;

    private int? CpuUsage()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return null;
        long total = kernel + user;
        long duration = total - _total;
        int? result = _total == 0 || duration <= 0 ? null :
            Measurement(100f * (duration - (idle - _idle)) / duration, 100);
        _total = total;
        _idle = idle;
        return result;
    }

    // NVML ships with supported NVIDIA drivers. Prefer its read-only metrics over spawning
    // nvidia-smi every second. A missing or unsupported driver leaves the values unavailable.
    internal MonitorSample ReadNvidia()
    {
        if (Environment.TickCount64 < _nextNv) return default;
        try
        {
            if (!_nvml)
            {
                _nextNv = Environment.TickCount64 + 60_000;
                if (nvmlInit_v2() != 0) return default;
                _nvml = true;
                if (nvmlDeviceGetHandleByIndex_v2(0, out _device) != 0 || _device == 0)
                { ReleaseNvidia(); return default; }
                var name = new byte[96];
                if (nvmlDeviceGetName(_device, name, (uint)name.Length) == 0)
                    _graphics = Encoding.ASCII.GetString(name).TrimEnd('\0');
                _nextNv = 0;
            }
            int? temp = nvmlDeviceGetTemperature(_device, 0, out uint t) == 0 ? Measurement(t, 130) : null;
            int? usage = nvmlDeviceGetUtilizationRates(_device, out var rates) == 0 ? Measurement(rates.Gpu, 100) : null;
            if (temp == null && usage == null) { ReleaseNvidia(); _nextNv = Environment.TickCount64 + 60_000; }
            return new(null, null, temp, usage, _graphics, false) { Nvml = temp != null || usage != null };
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            ReleaseNvidia();
            _nextNv = Environment.TickCount64 + 60_000;
            return default;
        }
    }

    public void Dispose()
    {
        _thermal.Dispose();
        ReleaseNvidia();
        _radeon.Dispose();
    }

    private void ReleaseNvidia()
    {
        if (!_nvml) return;
        _nvml = false;
        _device = 0;
        _graphics = null;
        try { nvmlShutdown(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rates { public uint Gpu, Memory; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetName(nint device, [Out] byte[] name, uint length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetTemperature(nint device, uint sensor, out uint temperature);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out Rates rates);
}
