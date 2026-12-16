using System.Globalization;

namespace Luma.Core.Hardware;

// Model IDs from the SteelSeries detectors shipped with OpenRGB 1.1. One
// receiver can expose many HID collections. Never treat those as separate lights.
public static class SteelSeriesUsb
{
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
