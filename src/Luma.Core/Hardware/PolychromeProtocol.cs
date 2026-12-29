namespace Luma.Core.Hardware;

// ASRock USB only. Read the existing controller tables and preserve its
// red/green swap mask. Never commit flash or change any of the tables.
internal static class PolychromeProtocol
{
    internal const ushort Vendor = 0x26CE;
    internal const int Size = 65;
    internal static bool Supported(ushort pid) => pid is 0x01A2 or 0x01A6;

    internal readonly record struct Zone(byte Id, int Leds, bool Swap)
    {
        internal string Name => Id switch
        {
            0 => "RGB 1", 1 => "RGB 2", 2 => "ARGB 1", 3 => "ARGB 2", 4 => "PCH",
            5 => "IO Cover", 6 => "PCB", 7 => "Audio / ARGB 3", _ => throw new InvalidOperationException()
        };
    }

    internal static void Query(Span<byte> data, byte table)
    {
        if (table is < 1 or > 3 || data.Length != Size) throw new ArgumentException();
        data.Clear();
        data[1] = 0x14;
        data[3] = table;
    }

    internal static Zone[] Decode(ReadOnlySpan<byte> counts, byte swapped, byte active)
    {
        if (counts.Length != 8) throw new ArgumentException(nameof(counts));
        var zones = new List<Zone>();
        for (byte i = 0; i < counts.Length; i++)
        {
            if ((active & 1 << i) == 0 || counts[i] is 0 or 0x1E) continue;
            if (counts[i] > 100)
                throw new OutputIOException(OutputProblem.Protocol, "华擎灯区长度超出当前协议范围。");
            zones.Add(new(i, counts[i], (swapped & 1 << i) != 0));
        }
        if (zones.Count == 0)
            throw new OutputIOException(OutputProblem.NoDevices, "未读取到华擎灯区，已保留主板设置。");
        return zones.ToArray();
    }

    internal static void Color(Span<byte> packet, Zone zone, Rgb rgb)
    {
        if (packet.Length != Size || zone.Id > 7) throw new ArgumentOutOfRangeException();
        packet.Clear();
        packet[1] = 0x10;
        packet[3] = zone.Id;
        packet[4] = rgb == Rgb.Black ? (byte)0 : (byte)1;
        packet[5] = zone.Swap ? rgb.R : rgb.G;
        packet[6] = zone.Swap ? rgb.G : rgb.R;
        packet[7] = rgb.B;
        packet[8] = 0xE0;
        packet[9] = 0xFF;
    }
}
