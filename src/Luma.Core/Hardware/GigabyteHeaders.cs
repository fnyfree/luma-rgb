namespace Luma.Core.Hardware;

// OpenRGB 1.1 RGB Fusion 2 USB. Match the raw SMBIOS product and SDK name
// before checking the entire zone map. The PID alone also covers different layouts
// and boards with more than one controller. Never infer a model from its prefix.
internal static class GigabyteHeaders
{
    // The SDK advertises 1024 or 256 pixels. Luma caps its own edits separately at 240.
    private static readonly SdkZoneSpec Header1 = new("D_LED1", 1, 1024);
    private static readonly SdkZoneSpec Header2 = new("D_LED2", 2, 1024);
    private static readonly SdkZoneSpec C1 = new("LED_C1", 0, 1);
    private static readonly SdkZoneSpec C2 = new("LED_C2", 0, 1);
    private static readonly SdkZoneSpec Cpu = new("LED_CPU", 0, 1);
    private static readonly SdkZoneSpec Chipset = new("Chipset Accent", 0, 1);
    private static readonly SdkZoneSpec Argb1 = new("ARGB_V2_1", 1, 256);
    private static readonly SdkZoneSpec Argb2 = new("ARGB_V2_2", 2, 256);
    private static readonly SdkZoneSpec Argb3 = new("ARGB_V2_3", 3, 256);
    private static readonly SdkZoneSpec LedC = new("LED_C", 0, 1);

    internal static SdkZoneSpec[]? Match(string? localBoard, string name, string vendor,
        string description, string location, int zones, int modeCount, int activeMode)
    {
        const string hid = @"HID: \\?\HID#VID_048D&PID_";
        const int pidLength = 4;
        int end = hid.Length + pidLength;
        if (vendor != "Gigabyte" || name != localBoard || activeMode != 0 ||
            !location.StartsWith(hid, StringComparison.OrdinalIgnoreCase) || location.Length < end + 2 ||
            location[end] is not ('&' or '#') || location.IndexOf('#', end) < 0 ||
            location.EndsWith('#') || location.AsSpan(end).ContainsAnyInRange('\0', ' ')) return null;

        // Firmware supplies str_product[28]. The description is not a constant model string.
        if (description.Length > 28 || string.IsNullOrWhiteSpace(description) ||
            description.AsSpan().ContainsAnyExceptInRange(' ', '~')) return null;

        var layout = location.AsSpan(hid.Length, pidLength) switch
        {
            "5702" => Match5702(name),
            "5711" => Match5711(name),
            _ => null
        };
        return layout is { } known && known.Modes == modeCount && known.Zones.Length == zones ? known.Zones : null;
    }

    // Both transports share the exact SMBIOS mapping. Direct output is restricted
    // to single-controller boards, and must separately match the USB collection.
    internal static ushort Product(string board)
    {
        if (string.IsNullOrWhiteSpace(board)) return 0;
        if (Match5702(board) != null) return 0x5702;
        return Match5711(board) != null ? (ushort)0x5711 : (ushort)0;
    }

    internal static SdkZoneSpec[]? Candidate(string board, ushort product) => product switch
    {
        0x5702 => Match5702(board)?.Zones,
        0x5711 => Match5711(board)?.Zones,
        _ => null
    };

    private static (int Modes, SdkZoneSpec[] Zones)? Match5702(string name)
    {
        // Mask 0x15F adds two whole-device waves, never additional per-zone modes.
        return name switch
        {
            // Layout 17, effects mask 0x05F
            "B460M DS3H AC" or "B660 DS3H AC" or "B660 DS3H AC DDR4" or "B660 DS3H AX DDR4" or "B660 DS3H DDR4" or
            "B660 GAMING X" or "B660 GAMING X AX DDR4" or "B660 GAMING X DDR4" or "B660M AORUS ELITE AX DDR4" or
            "B660M AORUS ELITE DDR4" or "B660M GAMING X" or "B660M GAMING X AX" or "B660M GAMING X AX DDR4" or
            "B660M GAMING X DDR4" or "B760 AORUS ELITE" or "B760 AORUS ELITE AX" or "B760 AORUS ELITE AX DDR4" or
            "B760 AORUS ELITE DDR4" or "B760 DS3H" or "B760 DS3H AC" or "B760 DS3H AC DDR4" or "B760 DS3H AX" or
            "B760 DS3H AX DDR4" or "B760 DS3H AX V2" or "B760 DS3H DDR4" or "B760 GAMING X" or "B760 GAMING X AX" or
            "B760 GAMING X AX DDR4" or "B760 GAMING X DDR4" or "B760M C" or "B760M C V2" or "B760M GAMING X" or
            "B760M GAMING X AX" or "B760M GAMING X AX DDR4" or "B760M GAMING X DDR4" or "W480 VISION D" or
            "Z490 GAMING X" or "Z490 GAMING X AX" or "Z490 UD" or "Z490 UD AC" or "Z590 UD" or "Z590 UD AC" or
            "Z690 AERO D" or "Z690 AERO G" or "Z690 AERO G DDR4" or "Z690 UD" or "Z690 UD AC" or "Z690 UD AX" or
            "Z690 UD AX DDR4" or "Z690 UD AX DDR4 V2" or "Z690 UD AX V2" or "Z690 UD DDR4" or "Z690 UD DDR4 V2" or
            "Z690M AORUS ELITE AX DDR4" or "Z690M AORUS ELITE DDR4" or "Z790 AERO G" or "Z790 D DDR4" or
            "Z790 GAMING PLUS AX" or "Z790 GAMING X" or "Z790 GAMING X AX" or "Z790 S DDR4" or "Z790 S WIFI DDR4" or
            "Z790 UD" or "Z790 UD AC" or "Z790 UD AX" => (7, [Header1, Header2, C1, C2]),

            // Layout 24, effects mask 0x05F
            "B550 EAGLE" or "B550 EAGLE WIFI6" or "B550 GAMING X" or "B550 GAMING X V2" or "B550 UD AC" or
            "B550 UD AC-Y1" or "B550 VISION D" or "B550 VISION D-P" or "B550M AORUS ELITE" or
            "B550M AORUS ELITE AX" or "B550M DS3H" or "B550M DS3H AC" or "B550M DS3H AC R2" or "B550M DS3H R2" or
            "B550M GAMING X WIFI6" or "B650 AERO G" or "B650 GAMING X" or "B650 GAMING X AX" or
            "B650 GAMING X AX V2" or "X670 AORUS ELITE AX" or "X670 GAMING X AX" => (7, [Header1, Header2, C1, Cpu, C2]),

            // Layout 24, effects mask 0x15F
            "X570S AERO G" => (9, [Header1, Header2, C1, Cpu, C2]),

            // Layout 25, effects mask 0x05F
            "A520 AORUS ELITE" or "Z590 AORUS TACHYON" => (7, [Header1, Header2, C1, Chipset, C2]),

            // Layout 25, effects mask 0x15F
            "B660M AORUS PRO" or "B660M AORUS PRO AX" or "B660M AORUS PRO AX DDR4" or "B660M AORUS PRO DDR4" or
            "B760M AORUS ELITE" or "B760M AORUS ELITE AX" or "B760M AORUS ELITE AX DDR4" or
            "B760M AORUS ELITE DDR4" or "Z690 AORUS TACHYON" or "Z790 AORUS ELITE" or "Z790 AORUS ELITE AX" or
            "Z790 AORUS ELITE AX DDR4" or "Z790 AORUS ELITE AX ICE" or "Z790 AORUS ELITE AX-W" or
            "Z790 AORUS ELITE DDR4" or "Z790 AORUS TACHYON" or "Z790M AORUS ELITE" or "Z790M AORUS ELITE AX" or
            "Z790M AORUS ELITE AX ICE" => (9, [Header1, Header2, C1, Chipset, C2]),

            // Layout 31, effects mask 0x15F
            "B650 AORUS ELITE" or "B650 AORUS ELITE AX" or "B650M AORUS ELITE" or "B650M AORUS ELITE AX" or
            "B650M AORUS ELITE AX ICE" or "B650M AORUS PRO AX" => (9, [Header1, Header2, C1, Cpu, Chipset, C2]),
            _ => null
        };
    }

    private static (int Modes, SdkZoneSpec[] Zones)? Match5711(string name)
    {
        // Only linear headers with fixed single LEDs. Exclude the firmware-dependent
        // LED10/LED11 mappings and the layouts with shared or segmented strips.
        return name switch
        {
            // Layout 5, effects mask 0x05F
            "B850 AI TOP" or "B850 AORUS STEALTH" or "B850 AORUS STEALTH ICE" or
            "B850 EAGLE ICE" or "B850 EAGLE WIFI6E" or "B850 EAGLE WIFI7 ICE" or "B850 GAMING WIFI6" or
            "B850M C" or "B850M DS3H" or "B850M DS3H ICE" or "B850M EAGLE WIFI6E" or "B850M EAGLE WIFI6E ICE" or
            "B850M EAGLE WIFI7" or "B850M FORCE" or "B850M FORCE V2" or "B850M FORCE WIFI6E" or
            "B850M FORCE WIFI6E V2" or "X870 AORUS TACHYON ICE" or "X870 GAMING WIFI6" => (7, [Argb1, Argb2, Argb3, LedC]),

            // Layout 9, effects mask 0x1DF
            "B850 AORUS ELITE WIFI7" or "B850 AORUS ELITE WIFI7 ICE" or "B850 GAMING X WIFI6E" or
            "B850M AORUS ELITE" or "B850M AORUS ELITE WIFI6E" or "B850M AORUS ELITE WIFI6E ICE" or
            "B850M AORUS ELITE WIFI7 ICE-P" or "B850M GAMING X WIFI6E" or
            "X870 AORUS ELITE WIFI7" or "X870 AORUS ELITE WIFI7 ICE" or "X870 EAGLE WIFI7" or
            "X870 GAMING X WIFI7" or "X870M AORUS ELITE WIFI7" or "X870M AORUS ELITE WIFI7 ICE" => (11, [Argb1, Argb2, Argb3, Chipset, LedC]),
            _ => null
        };
    }
}
