using System.Buffers.Binary;
using System.Text;

namespace Luma.Core.Hardware;

public sealed record MemoryModule(string Manufacturer, string Part, string Slot, int Megabytes, byte MemoryType)
{
    public string Standard => MemoryType switch
    {
        0x22 => "DDR5", 0x1A => "DDR4", 0x18 => "DDR3", 0x23 => "LPDDR5", 0x1E => "LPDDR4", _ => "内存"
    };
    public string Capacity => Megabytes > 0 && Megabytes % 1024 == 0
        ? $"{Megabytes / 1024} GB" : Megabytes > 0 ? $"{Megabytes} MB" : "";
}

/// <summary>Reads only the populated type 17 entries of a Windows RawSMBIOSData buffer.</summary>
public static class MemoryInventory
{
    public static MemoryModule[] Read(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return [];
        var length = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]);
        if (length > raw.Length - 8 || length > 4 * 1024 * 1024) return [];
        var entries = raw.Slice(8, (int)length);
        var modules = new List<MemoryModule>();
        while (entries.Length >= 6 && modules.Count < 128)
        {
            int size = entries[1];
            if (entries[0] == 127 || size < 4 || size > entries.Length - 2) break;
            var end = entries[size..].IndexOf((ReadOnlySpan<byte>)[0, 0]);
            if (end < 0) break;
            if (entries[0] == 17 && size >= 0x15)
            {
                int capacity = BinaryPrimitives.ReadUInt16LittleEndian(entries[12..]);
                if (capacity > 0)
                {
                    if (capacity == 0x7FFF)
                        capacity = size >= 32 ? BinaryPrimitives.ReadInt32LittleEndian(entries[28..]) & int.MaxValue : 0;
                    else if (capacity == 0xFFFF) capacity = 0;
                    else if ((capacity & 0x8000) != 0) capacity = (capacity & 0x7FFF) / 1024;
                    var section = entries[..(size + end + 1)];
                    modules.Add(new(Field(section, 0x17), Field(section, 0x1A),
                        Field(section, 0x10), capacity, entries[0x12]));
                }
            }
            entries = entries[(size + end + 2)..];
        }
        return modules.ToArray();
    }

    private static string Field(ReadOnlySpan<byte> entry, int offset)
    {
        if (offset >= entry[1]) return "";
        var index = entry[offset];
        var strings = entry[entry[1]..];
        while (index > 0)
        {
            int end = strings.IndexOf((byte)0);
            if (end < 0) break;
            if (--index == 0)
            {
                var value = Encoding.UTF8.GetString(strings[..Math.Min(end, 96)]).Trim();
                return value.Any(char.IsControl) || value is "Unknown" or "Not Specified" or "Default string" ? "" : value;
            }
            strings = strings[(end + 1)..];
        }
        return "";
    }
}
