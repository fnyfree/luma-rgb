using System.IO.MemoryMappedFiles;
using System.Text;

namespace Luma.Windows.Hardware;

// Read existing mappings only. Never launch a monitor, enable sharing, refresh
// licenses, or hold a mapping open after its producer has released it.
internal sealed class SharedSensors
{
    private long _nextInfo, _nextCore;
    private readonly byte[] _label = new byte[128];

    internal MonitorSample Supplement(MonitorSample sample)
    {
        bool noGpu = sample.GpuTemp == null && sample.GpuUsage == null;
        if (sample.CpuTemp != null && !noGpu) return sample;
        long now = Environment.TickCount64;
        if (now >= _nextInfo)
        {
            using var info = Open(@"Global\HWiNFO_SENS_SM2");
            var aux = info == null ? default : ReadInfo(info, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (!aux.HwInfo) _nextInfo = now + 30_000;
            if (sample.CpuTemp == null && aux.CpuTemp.HasValue)
                sample = sample with { CpuTemp = aux.CpuTemp, HwInfo = true };
            if (noGpu && (aux.GpuTemp.HasValue || aux.GpuUsage.HasValue))
                sample = sample with { GpuTemp = aux.GpuTemp, GpuUsage = aux.GpuUsage, HwInfo = true };
        }
        if (sample.CpuTemp == null && now >= _nextCore)
        {
            using var core = Open("CoreTempMappingObjectEx");
            if (core != null && CorePeak(core) is int peak)
                sample = sample with { CpuTemp = peak, CoreTemp = true };
            else _nextCore = now + 30_000;
        }
        return sample;
    }

    private static MemoryMappedViewAccessor? Open(string name)
    {
        try
        {
            using var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            return file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException) { return null; }
    }

    private static int? Celsius(double value, bool fahrenheit)
    {
        if (fahrenheit) value = (value - 32) / 1.8;
        return double.IsFinite(value) && value is > 0 and <= 130
            ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;
    }

    // Core Temp Shared Data Ex v2, packed on 4-byte boundaries. This is the
    // highest valid core reading, not a package temperature.
    internal static int? CorePeak(MemoryMappedViewAccessor view)
    {
        if (view.Capacity < 2692 || view.ReadUInt32(2688) != 2) return null;
        int cores = view.ReadInt32(1536), cpus = view.ReadInt32(1540);
        byte units = view.ReadByte(2684), delta = view.ReadByte(2685);
        if (cores is < 1 or > 256 || cpus is < 1 or > 128 || cpus * cores > 256 ||
            units > 1 || delta > 1 || units + delta > 1) return null;
        int? peak = null;
        for (int i = 0; i < cores * cpus; i++)
        {
            double value = view.ReadSingle(1544 + 4 * i);
            if (delta == 1)
            {
                int limit = view.ReadInt32(1024 + 4 * (i / cores));
                if (limit is < 50 or > 130 || value < 0) continue;
                value = limit - value;
            }
            if (Celsius(value, units == 1) is int c && (peak == null || c > peak)) peak = c;
        }
        return cores == view.ReadInt32(1536) && cpus == view.ReadInt32(1540) ? peak : null;
    }

    // HWiNFO SM2 v1/v2. Use the declared strides, original labels and a fresh
    // timestamp. Ignore renamed labels, per-core loads, hotspots and VRAM.
    internal MonitorSample ReadInfo(MemoryMappedViewAccessor data, long now)
    {
        if (data.Capacity < 44) return default;
        uint signature = data.ReadUInt32(0), version = data.ReadUInt32(4);
        long poll = data.ReadInt64(12);
        if (signature is not (0x53695748 or 0x48576953) || version is not (1 or 2) ||
            poll < now - 12 || poll > now + 2) return default;
        long sensors = data.ReadUInt32(20), sensorSize = data.ReadUInt32(24), total = data.ReadUInt32(28);
        long readings = data.ReadUInt32(32), step = data.ReadUInt32(36), count = data.ReadUInt32(40);
        if (sensors < 44 || sensorSize is < 264 or > 4096 || total is < 1 or > 1024 ||
            readings < sensors + sensorSize * total || count is < 1 or > 8192 ||
            step is < 316 or > 4096 || readings + count * step > data.Capacity) return default;

        string Label(long position, int length)
        {
            data.ReadArray(position, _label, 0, length);
            int end = Array.IndexOf(_label, (byte)0, 0, length);
            return Encoding.Latin1.GetString(_label, 0, end < 0 ? length : end).Trim();
        }

        int? cpu = null, gpu = null, load = null;
        int best = 0, gpuIndex = -1, graphicsRank = 0;
        for (int i = 0; i < count; i++)
        {
            long p = readings + step * i;
            int type = data.ReadInt32(p), index = data.ReadInt32(p + 4);
            if (type is not (1 or 7) || index < 0 || index >= total) continue;
            string name = Label(p + 12, 128);
            int rank = name switch
            {
                "CPU Package" or "CPU (Tctl/Tdie)" => 3, "CPU (Tdie)" or "CPU Die (average)" => 2,
                "CPU Package Temperature" => 1, _ => 0
            };
            if (rank == 0 && name is not ("GPU Temperature" or "GPU Core Load")) continue;
            string group = Label(sensors + index * sensorSize + 8, 128);
            string unit = Label(p + 268, 16);
            double value = data.ReadDouble(p + 284);
            if (!double.IsFinite(value)) continue;
            int? temp = type == 1 ? unit switch
            {
                "C" or "°C" or "\u00c2°C" => Celsius(value, false),
                "F" or "°F" or "\u00c2°F" => Celsius(value, true), _ => null
            } : null;
            if (rank > best && temp.HasValue && group.StartsWith("CPU", StringComparison.Ordinal))
            {
                cpu = temp;
                best = rank;
                continue;
            }
            bool thermal = name == "GPU Temperature" && temp.HasValue;
            bool utilization = name == "GPU Core Load" && type == 7 && unit == "%" && value is >= 0 and <= 100;
            if ((!thermal && !utilization) || !group.StartsWith("GPU", StringComparison.Ordinal)) continue;
            int score = group.Contains("GeForce") || group.Contains("Radeon RX") || group.Contains("Arc ") ? 2 : 1;
            if (score > graphicsRank)
            {
                graphicsRank = score;
                gpuIndex = index;
                gpu = load = null;
            }
            if (index != gpuIndex) continue;
            if (thermal) gpu = temp;
            if (utilization) load = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }
        if (signature != data.ReadUInt32(0) || poll != data.ReadInt64(12) ||
            cpu == null && gpu == null && load == null) return default;
        return new MonitorSample(cpu, null, gpu, load, null, false) { HwInfo = true };
    }
}
