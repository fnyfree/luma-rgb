using System.Globalization;

namespace Luma.Core.Hardware;

// Model IDs from the SteelSeries detectors shipped with OpenRGB 1.1. One
// receiver can expose many HID collections. Never treat those as separate lights.
public static class SteelSeriesUsb
{
    // Only the three-zone, 2.4 GHz receivers that share the 0x61 command.
    // The wired, Bluetooth, Rival, Apex and reactive Aerox 9 layouts differ.
    internal static bool Direct(ushort product) => product is 0x1838 or 0x1878 or 0x1890 or 0x1852 or 0x185C or 0x1860;
    internal const int ReportSize = 65;

    internal static void ZoneColor(Span<byte> report, int zone, Rgb color)
    {
        if (report.Length != ReportSize || (uint)zone >= 3) throw new ArgumentOutOfRangeException();
        report.Clear();
        report[1] = 0x61;
        report[2] = 1;
        report[3] = (byte)zone;
        report[4] = color.R;
        report[5] = color.G;
        report[6] = color.B;
    }

    internal static bool ColorAcknowledged(ReadOnlySpan<byte> report) =>
        report.Length == ReportSize && report[0] == 0 && report[1] == 0x61;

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
