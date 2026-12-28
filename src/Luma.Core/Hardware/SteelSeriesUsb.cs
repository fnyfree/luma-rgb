using System.Globalization;

namespace Luma.Core.Hardware;

// Model IDs from the SteelSeries detectors shipped with OpenRGB 1.1. One
// receiver can expose many HID collections. Never treat those as separate lights.
public static class SteelSeriesUsb
{
    // Keep the original six receivers under their original opt-in. Wiring
    // support and the two other wireless protocols require a separate choice.
    internal static bool Direct(ushort product) => product is 0x1838 or 0x1878 or 0x1890 or 0x1852 or 0x185C or 0x1860;
    internal static bool Extra(ushort product) => product is 0x1830 or 0x1858 or 0x1836 or 0x1850 or
        0x183A or 0x187A or 0x1854 or 0x185E or 0x1862 or 0x185A;
    internal static bool Native(ushort product) => Direct(product) || Extra(product);
    internal static bool Radio(ushort product) => Direct(product) || product is 0x1830 or 0x1858;
    internal static string? Mouse(ushort product) => product switch
    {
        0x1836 => "Aerox 3",
        0x1850 => "Aerox 5",
        0x183A or 0x187A => "Aerox 3 Wireless · USB",
        0x1854 or 0x185E or 0x1862 => "Aerox 5 Wireless · USB",
        0x185A => "Aerox 9 Wireless · USB",
        _ => Radio(product) ? Receiver(product) : null
    };

    internal static int Zones(ushort product) => product switch
    {
        0x1830 => 1,
        0x1858 or 0x185A or 0x1850 => 4,
        _ when Native(product) => 3,
        _ => 0
    };
    internal const int ReportSize = 65;

    // The USB-only Aerox uses a bitmask and an RGB slot for each zone.
    // Dual-mode devices use indexed RGB even while attached by cable.
    internal static void ZoneColor(Span<byte> report, ushort product, int zone, Rgb color)
    {
        if (report.Length != ReportSize || (uint)zone >= (uint)Zones(product)) throw new ArgumentOutOfRangeException();
        report.Clear();
        int offset = 4;
        if (product == 0x1830)
        {
            report[1] = 0x53;
            report[2] = 1;
            offset = 3;
        }
        else
        {
            bool reactive = zone == 3;
            report[1] = (byte)((Radio(product) ? 0x40 : 0) | (reactive ? 0x26 : 0x21));
            report[2] = 1;
            if (!reactive)
            {
                if (product is 0x1836 or 0x1850)
                {
                    report[2] = (byte)(1 << zone);
                    offset = 3 + 3 * zone;
                }
                else report[3] = (byte)zone;
            }
        }
        report[offset] = color.R;
        report[offset + 1] = color.G;
        report[offset + 2] = color.B;
    }

    internal static bool ColorAcknowledged(ReadOnlySpan<byte> report, byte expected = 0x61) =>
        expected is 0x53 or 0x61 or 0x66 && report.Length == ReportSize && report[0] == 0 && report[1] == expected;

    public static ushort? Product(string location)
    {
        ReadOnlySpan<char> path = location;
        if (path.StartsWith("HID: ", StringComparison.OrdinalIgnoreCase)) path = path[5..];
        const string prefix = @"\\?\hid#vid_1038&pid_";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = path[prefix.Length..];
        return rest.Length > 4 && rest[4] is '&' or '#' &&
            ushort.TryParse(rest[..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id)
            ? id : null;
    }

    public static string? Receiver(ushort product) => product switch
    {
        0x1830 => "Rival 3 Wireless",
        0x1838 or 0x1878 => "Aerox 3 Wireless",
        0x1890 => "Aerox 3 Wireless Gen 2",
        0x1852 or 0x185C or 0x1860 => "Aerox 5 Wireless",
        0x1858 => "Aerox 9 Wireless",
        0x1630 or 0x1632 => "Apex Pro TKL 2023 Wireless",
        0x1644 or 0x1646 => "Apex Pro TKL Gen 3 Wireless",
        _ => null
    };

    public static bool CanResend(LightDevice device) =>
        device.Category is DeviceClass.Mouse or DeviceClass.Keyboard && !device.UniformColor &&
        device.Detail.Equals("SteelSeries", StringComparison.OrdinalIgnoreCase) &&
        device.SteelSeriesProduct is { } pid && Receiver(pid) != null;
}
