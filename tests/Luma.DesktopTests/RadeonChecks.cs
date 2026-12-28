using System.Buffers.Binary;
using System.Text;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class RadeonChecks
{
    private sealed class Clock : TimeProvider
    {
        internal int Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static void Put(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data[offset..], value);

    private static void Describe(Span<byte> data, int index, string name, int present = 1, int vendor = 1002)
    {
        Put(data, 0, 1572);
        Put(data, 4, index);
        Encoding.ASCII.GetBytes("PRIVATE_SERIAL", data[8..]);
        Put(data, 276, vendor);
        Encoding.ASCII.GetBytes(name, data[280..]);
        Put(data, 792, present);
    }

    private sealed class Library : RadeonSensors.ILibrary
    {
        public int Count() => 4;
        public int Queries;
        internal bool Closed;
        public bool Adapters(byte[] records)
        {
            if (records.Length != 4 * 1572) throw new Exception("ADL adapter structure size mismatch");
            Describe(records, 11, "AMD Radeon(TM) Graphics");
            Describe(records.AsSpan(1572), 12, "Radeon RX invalid", 0);
            Describe(records.AsSpan(3144), 13, "Radeon RX invalid", vendor: 1234);
            Describe(records.AsSpan(4716), 17, "AMD Radeon RX 9070 XT", vendor: 0x1002);
            return true;
        }
        public bool Read(int index, byte[] sample)
        {
            if (Closed || index != 17 || sample.Length != 2052 || BinaryPrimitives.ReadInt32LittleEndian(sample) != 2052 ||
                sample.AsSpan(4).IndexOfAnyExcept((byte)0) >= 0) throw new Exception("stale or mixed driver buffer");
            Queries++;
            if (Queries > 2) throw new EntryPointNotFoundException();
            if (Queries == 1)
            {
                Put(sample, 68, 1); Put(sample, 72, 45);
            }
            Put(sample, 156, 1); Put(sample, 160, Queries == 1 ? 68 : 0);
            return true;
        }
        public void Dispose()
        {
            if (Closed) throw new Exception("ADL closed twice");
            Closed = true;
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var clock = new Clock();
        int created = 0;
        var first = new Library();
        var second = new Library();
        using var reader = new RadeonSensors(() => ++created == 1 ? first : second, clock);
        var current = reader.Read();
        check(current is { GpuTemp: 45, GpuUsage: 68, Graphics: "AMD Radeon RX 9070 XT", Adl: true } &&
            reader.Read() is { GpuTemp: null, GpuUsage: 0, Adl: true } && created == 1,
            "ADL selects a present discrete Radeon and a fresh driver sample can legitimately have zero usage");
        check(reader.Read() == default && first.Closed && reader.Read() == default && created == 1,
            "missing AMD telemetry export releases the context and activates cooldown");
        clock.Seconds = 59;
        if (reader.Read() != default || created != 1) throw new Exception("cooldown");
        clock.Seconds = 60;
        check(reader.Read() == current && created == 2, "driver telemetry reconnects once after cooldown");
        reader.Dispose();
        check(second.Closed && RadeonSensors.Choose(new byte[1571]).Id == -1, "the LCD releases AMD telemetry and rejects partial adapter records");

        var packet = new byte[2052];
        Put(packet, 0, packet.Length);
        Put(packet, 68, 1); Put(packet, 72, 255);
        Put(packet, 156, 1); Put(packet, 160, 101);
        Put(packet, 220, 1); Put(packet, 224, 94);
        check(RadeonSensors.Parse(packet, "") == default && RadeonSensors.Parse(packet.AsSpan(1), "") == default,
            "bad temperatures, truncated samples and hotspot-only data do not become edge readings");
        Put(packet, 72, 54); Put(packet, 160, 11); Put(packet, 156, 0);
        var partial = RadeonSensors.Parse(packet, "AMD Radeon RX 9070 XT");
        var other = new MonitorSample(43, null, null, 37, "AMD Radeon(TM) Graphics", true);
        check(ScreenSensors.Combine(other, 3, partial) == (other with { CpuUsage = 3 }) &&
            ScreenSensors.Combine(other with { Graphics = partial.Graphics }, 3, partial)
                is { CpuUsage: 3, GpuTemp: 54, GpuUsage: 37, Adl: true } &&
            ScreenSensors.Combine(other, 6, current) is { GpuTemp: 45, GpuUsage: 68, CpuTemp: 43, CpuUsage: 6, Adl: true },
            "a partial monitor reading never combines loads from two different GPUs");
    }
}
