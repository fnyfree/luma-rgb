using System.IO.MemoryMappedFiles;
using System.Text;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class SharedSensorChecks
{
    internal static void Run(Action<bool, string> verify)
    {
        using var memory = MemoryMappedFile.CreateNew(null, 8192);
        using var data = memory.CreateViewAccessor();
        data.Write(1536, 3);
        data.Write(1540, 1);
        data.Write(2688, 2);
        data.Write(1544, float.NaN);
        data.Write(1548, 55f);
        data.Write(1552, 57.8f);
        verify(SharedSensors.CorePeak(data) == 58, "Core Temp v2 selects the hottest measured core");
        data.Write(2684, (byte)1);
        data.Write(1552, 140f);
        verify(SharedSensors.CorePeak(data) == 60, "Core Temp Fahrenheit readings are converted");
        data.Write(2685, (byte)1);
        verify(SharedSensors.CorePeak(data) == null, "ambiguous Fahrenheit plus distance is unavailable");
        data.Write(2684, (byte)0);
        data.Write(1024, 100);
        verify(SharedSensors.CorePeak(data) == 45, "Core Temp supports a Celsius distance to TjMax");
        data.Write(1536, int.MaxValue);
        verify(SharedSensors.CorePeak(data) == null, "impossible Core Temp counts are ignored");

        const long now = 1700000011;
        var sensors = new SharedSensors();
        foreach (int version in new[] { 1, 2 })
        {
            int length = version == 1 ? 264 : 392;
            int block = version == 1 ? 316 : 460;
            int first = 64 + 3 * length;
            data.Write(0, 0x53695748);
            data.Write(4, version);
            data.Write(8, 1);
            data.Write(12, now);
            data.Write(20, 64);
            data.Write(24, length);
            data.Write(28, 3);
            data.Write(32, first);
            data.Write(36, block);
            data.Write(40, 7);
            void Name(int offset, string label)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(label + "\0");
                data.WriteArray(offset, bytes, 0, bytes.Length);
            }
            void Value(int n, int group, string label, string unit, double value, int type = 1)
            {
                int start = first + n * block;
                data.Write(start, type);
                data.Write(start + 4, group);
                Name(start + 12, label);
                Name(start + 140, "CPU Package"); // aliases are not authoritative
                Name(start + 268, unit);
                data.Write(start + 284, value);
            }
            Name(64 + 8, "CPU [#0]: Ryzen");
            Name(64 + length + 8, "GPU [#0]: Radeon Graphics");
            Name(64 + length * 2 + 8, "GPU [#1]: Radeon RX 7900");
            Value(0, 0, "CPU Die (average)", "°C", 41);
            Value(1, 0, "CPU (Tctl/Tdie)", "°C", 52.6);
            Value(2, 1, "GPU Temperature", "°C", 40);
            Value(3, 1, "GPU Core Load", "%", 99, 7);
            Value(4, 2, "GPU Temperature", "°F", 140);
            Value(5, 2, "GPU Core Load", "%", 35.4, 7);
            Value(6, 2, "GPU Hot Spot Temperature", "°C", 78);
            verify(sensors.ReadInfo(data, now) is { CpuTemp: 53, GpuTemp: 60, GpuUsage: 35, HwInfo: true },
                $"HWiNFO v{version} respects actual strides and original CPU and discrete GPU sources");
            Value(5, 2, "GPU Core Load", "%", double.NaN, 7);
            verify(sensors.ReadInfo(data, now).GpuUsage == null &&
                sensors.ReadInfo(data, now + 15) == default && sensors.ReadInfo(data, now - 5) == default,
                $"HWiNFO v{version} never mixes GPUs or uses stale or non-finite data");
            data.Write(40, int.MaxValue);
            verify(sensors.ReadInfo(data, now) == default,
                $"HWiNFO v{version} rejects an invalid table length");
            data.Write(40, 7);
            data.Write(0, 0);
            verify(sensors.ReadInfo(data, now) == default, $"HWiNFO v{version} stops when sharing stops");
        }
    }
}
