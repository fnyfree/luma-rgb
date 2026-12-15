namespace Luma.Core.Hardware;

// OpenRGB 1.1 reports some ASUS boards as a bank of ARGB headers with no
// fixed LEDs. The same SDK classes also serve coolers and an external hub.
internal static class AsusHeaders
{
    internal static SdkZoneSpec[]? Match(string? localBoard, string name, string vendor, string description,
        string location, int zones, int modeCount, int activeMode)
    {
        const string prefix = @"HID: \\?\HID#VID_0B05&PID_";
        if (vendor != "ASUS" || string.IsNullOrWhiteSpace(localBoard) ||
            zones is < 1 or > 4 || modeCount != 19 || activeMode < 0 || activeMode >= modeCount ||
            !location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || location.Length < prefix.Length + 6 ||
            location[prefix.Length + 4] is not ('&' or '#') || location.IndexOf('#', prefix.Length + 4) < 0 ||
            location.EndsWith('#') || location.AsSpan(prefix.Length + 4).ContainsAnyInRange('\0', ' ')) return null;

        // The SDK's original name includes the local DMI product. A customized
        // display name, a vendor label or an otherwise similar HID path is insufficient.
        var pid = location.Substring(prefix.Length, 4).ToUpperInvariant();
        bool match = pid switch
        {
            "1867" or "1872" or "18A3" or "18A5" =>
                description == "ASUS Aura USB Device" && name == $"ASUS {localBoard} Addressable",
            "18F3" or "1939" or "19AF" or "1AA6" or "1BED" =>
                description == "ASUS Aura USB Mainboard Device" && name == $"ASUS {localBoard}",
            _ => false
        };
        if (!match) return null;

        // The SDK advertises 500. Luma's shared validator still caps edits at 240.
        var ports = new SdkZoneSpec[zones];
        for (int i = 0; i < ports.Length; i++)
            ports[i] = new($"Addressable RGB Header {i + 1}", i + 1, 500);
        return ports;
    }
}
