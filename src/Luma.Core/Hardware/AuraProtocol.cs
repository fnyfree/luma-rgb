using System.Text;

namespace Luma.Core.Hardware;

public readonly record struct AuraZone(byte EffectChannel, byte DirectChannel, int LedCount)
{
    public bool IsBoard => DirectChannel == 4;
    public string Label => IsBoard ? "主板与 RGB 接口" : $"ARGB 接口 {DirectChannel + 1}";
}

public sealed record AuraLayout(string Firmware, AuraZone[] Zones);

/// <summary>ASUS mainboard vendor collection. No shutdown-mode or flash-write packets.</summary>
public static class AuraProtocol
{
    public const int Size = 65;
    public const byte Report = 0xEC;
    internal static int MinSpacing(int packets) => packets >= 10 ? Math.Min(150, 4 * packets) : 0;
    internal static int Window(int spacing) => spacing == 0 ? 0 : spacing + Math.Max(5, spacing / 10);
    public const ushort Vendor = 0x0B05, UsagePage = 0xFF72, Usage = 0x00A1;
    public static bool Supported(ushort pid) => pid is 0x18F3 or 0x1939 or 0x19AF or 0x1AA6 or 0x1BED;
    // Dedicated addressable controllers are a separate transport. They
    // have no fixed RGB zone and their mode byte is at a different offset.
    internal static bool Addressable(ushort pid) => pid is 0x1867 or 0x1872 or 0x18A3 or 0x18A5;

    public static byte[] QueryFirmware() => Create(0x82);
    public static byte[] QueryLayout() => Create(0xB0);

    private static byte[] Create(byte op)
    {
        var buffer = new byte[Size];
        buffer[0] = Report;
        buffer[1] = op;
        return buffer;
    }

    public static AuraLayout Parse(ReadOnlySpan<byte> firmware, ReadOnlySpan<byte> config, int headerLeds)
    {
        if (firmware.Length != Size || config.Length != Size || !firmware.StartsWith([Report, (byte)2])
            || !config.StartsWith([Report, (byte)0x30]))
            throw new InvalidDataException("Aura 控制器响应格式不符。");
        var model = Encoding.ASCII.GetString(firmware.Slice(2, 16)).TrimEnd('\0', ' ');
        int headers = config[4 + 0x02];
        int fixedLeds = config[4 + 0x1B];
        if (model.Length < 4 || model.Any(c => c < 32 || c > 126) || headers > 4
            || fixedLeds > 64 || headers + fixedLeds == 0 || headerLeds is < 1 or > 240)
            throw new InvalidDataException("未识别的 Aura 接口配置，已停止发送。");

        // AULA3-AR32 numbers the ARGB effects first. Direct addressing is the same on both revisions.
        var headersFirst = model.StartsWith("AULA3-AR32", StringComparison.Ordinal) || fixedLeds == 0;
        var zones = new List<AuraZone>(5);
        if (fixedLeds > 0) zones.Add(new((byte)(headersFirst ? headers : 0), 4, fixedLeds));
        for (var i = 0; i < headers; i++)
            zones.Add(new((byte)(headersFirst ? i : i + 1), (byte)i, headerLeds));
        return new(model, zones.ToArray());
    }

    public static byte[] DirectMode(AuraZone zone)
    {
        if (zone.EffectChannel > 4) throw new ArgumentOutOfRangeException(nameof(zone));
        var report = Create(0x35);
        report[2] = zone.EffectChannel;
        report[5] = 0xFF;
        return report;
    }

    internal static byte[] AddressableMode(AuraZone zone)
    {
        if (zone.DirectChannel >= 4 || zone.DirectChannel != zone.EffectChannel)
            throw new InvalidDataException("独立 ARGB 灯口编号不匹配。");
        var report = Create(0x3B);
        report[2] = zone.DirectChannel;
        report[4] = 0xFF;
        return report;
    }

    // Only initialize the addressable stream on the verified board layout. Do not
    // touch firmware defaults, saved LED counts, shutdown lighting or effect memory.
    public static byte[]? HeaderInitialization(ushort product, AuraLayout layout)
    {
        if (product != 0x19AF || layout.Firmware != "AULA3-AR32-0309" ||
            layout.Zones.Length != 4 || !layout.Zones[0].IsBoard || layout.Zones[0].LedCount != 3)
            return null;
        var bytes = Create(0x52);
        bytes[2] = 0x53;
        bytes[4] = 1; // Gen 1 data on the addressable outputs
        return bytes;
    }

    public static Rgb HeaderColor(byte channel, HeaderPhase phase, Rgb color) => phase switch
    {
        HeaderPhase.Colors => channel switch
        {
            0 => new(112, 0, 0), 1 => new(0, 112, 0), 2 => new(0, 0, 112), _ => new(96, 70, 0)
        },
        HeaderPhase.Dark => Rgb.Black,
        _ => color
    };

    public static Rgb Reorder(Rgb rgb, ColorOrder order) => order switch
    {
        ColorOrder.GRB => new(rgb.G, rgb.R, rgb.B),
        ColorOrder.BRG => new(rgb.B, rgb.R, rgb.G),
        ColorOrder.BGR => new(rgb.B, rgb.G, rgb.R),
        ColorOrder.GBR => new(rgb.G, rgb.B, rgb.R),
        ColorOrder.RBG => new(rgb.R, rgb.B, rgb.G),
        _ => rgb
    };

    // Return the number of LEDs consumed. Reuse the same 65 bytes across all packets and frames.
    public static int Fill(Span<byte> report, AuraZone zone, int start, Rgb color)
    {
        if (report.Length != Size || zone.DirectChannel > 4 || zone.LedCount is < 1 or > 240 ||
            start < 0 || start >= zone.LedCount) throw new ArgumentOutOfRangeException(nameof(start));
        int count = Math.Min(20, zone.LedCount - start);
        report.Clear();
        report[0] = Report;
        report[1] = 0x40;
        report[2] = (byte)(zone.DirectChannel | (start + count == zone.LedCount ? 0x80 : 0));
        report[3] = (byte)start;
        report[4] = (byte)count;
        for (int i = 5; i < 5 + 3 * count; i += 3)
        {
            report[i] = color.R;
            report[i + 1] = color.G;
            report[i + 2] = color.B;
        }
        return count;
    }
}
