namespace Luma.Core.Hardware;

internal static class MsiHeaders
{
    // A zero port number denotes an immutable section. The MSI 761 driver in
    // OpenRGB 1.1 uses per-LED output even on boards marked zone-based internally.
    private static readonly SdkZoneSpec[] Argb =
        [new("JAF", 4, 240), new("JARGB 1", 1, 240), new("JARGB 2", 2, 240), new("JARGB 3", 3, 240)];
    private static readonly SdkZoneSpec[] WithShield = [.. Argb, new("IO Shield", 0, 10)];
    private static readonly SdkZoneSpec[] Rainbow =
        [new("JRGB1", 0, 1), new("JRAINBOW1", 1, 200), new("JRAINBOW2", 2, 240)];
    private static readonly SdkZoneSpec[] ThreeRainbow = [.. Rainbow, new("JRAINBOW3", 3, 240)];
    private static readonly SdkZoneSpec[] TwoFixed =
        [Rainbow[0], new("JRGB2", 0, 1), Rainbow[1], Rainbow[2]];

    internal static SdkZoneSpec[]? Match(string? localBoard, string description, string location,
        int zones, int modeCount, int activeMode)
    {
        if (localBoard == null || activeMode < 0 || activeMode >= modeCount) return null;
        if (description == "MSI Mystic Light Device (761-byte)" && modeCount == 1 &&
            IsMsi761(localBoard, location, zones))
            return zones == 5 ? WithShield : Argb;

        // On these 185-byte boards only the matching USB product ID and DMI
        // model number together identify the expected JRGB/JRAINBOW layout.
        if (description != "MSI Mystic Light Device (185-byte)" || modeCount != 23) return null;
        string? pid = ProductId(location, @"HID: \\?\HID#VID_1462&PID_");
        var layout = Layout185(localBoard, pid);
        return layout?.Length == zones ? layout : null;
    }

    // Evidence for an opt-in report only. SDK writes still require Match and
    // verification of every actual zone, including the fixed ones.
    internal static SdkZoneSpec[]? Candidate(string board, ushort vendor, ushort product) =>
        (vendor, product) switch
        {
            (0x0DB0, 0x0076) when CommonModel(board, 4) => Argb,
            (0x0DB0, 0x0076) when CommonModel(board, 5) => WithShield,
            (0x1462, _) => Layout185(board, product.ToString("X4")),
            _ => null
        };

    private static SdkZoneSpec[]? Layout185(string localBoard, string? pid)
    {
        if (pid == null || localBoard.Length <= 10 ||
            !localBoard.EndsWith($" (MS-{pid})", StringComparison.Ordinal)) return null;
        return pid switch
        {
            "7C87" or "7D41" or "7D75" or "7D76" or "7D77" or "7D78" or "7D96" or "7E30" => TwoFixed,
            "7D32" or "7D91" or "7E07" => ThreeRainbow,
            "7C94" or "7D09" or "7D17" or "7D25" or "7D37" or "7D42" or "7D43" or "7D46" or
                "7D59" or "7D67" or "7D90" or "7D97" or "7D98" or "7D99" or "7E01" or "7E06" => Rainbow,
            _ => null
        };
    }

    private static string? ProductId(string location, string prefix)
    {
        int end = prefix.Length + 4;
        if (!location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            location.Length <= end || location[end] is not ('&' or '#') ||
            location.IndexOf('#', end) < 0 || location.EndsWith('#') ||
            location.AsSpan(end).ContainsAnyInRange('\0', ' ')) return null;
        return location.Substring(prefix.Length, 4).ToUpperInvariant();
    }

    // OpenRGB 1.1 replaces the MSI DMI name with the USB product name after
    // detection. Several boards share a PID and even a model code. Require
    // the full local product name and the corresponding number of SDK zones.
    private static bool IsMsi761(string localBoard, string location, int zones) =>
        ProductId(location, @"HID: \\?\HID#VID_0DB0&PID_") == "0076" && CommonModel(localBoard, zones);

    internal static bool CommonModel(string localBoard, int zones)
    {
        var model = localBoard.StartsWith("MSI ", StringComparison.Ordinal) ? localBoard[4..] : localBoard;
        if (zones == 5) return model == "MPG X870E EDGE TI WIFI (MS-7E59)";
        if (zones != 4) return false;
        return model is
            "B840M GAMING WIFI6E (MS-7E76)" or
            "B850 GAMING PLUS WIFI (MS-7E56)" or
            "B850 GAMING PLUS WIFI PZ (MS-7E75)" or
            "B850 GAMING PLUS WIFI6E (MS-7E80)" or
            "B850M GAMING PLUS WIFI (MS-7E66)" or
            "B850M GAMING PLUS WIFI6E (MS-7E81)" or
            "B850M GAMING WIFI (MS-7E82)" or
            "B850MPOWER (MS-7E83)" or
            "MAG B850 TOMAHAWK MAX WIFI (MS-7E62)" or
            "MAG B850 TOMAHAWK WIFI (MS-7E53)" or
            "MAG B850M MORTAR WIFI (MS-7E61)" or
            "MPG B850 EDGE TI WIFI (MS-7E62)" or
            "MPG B850I EDGE TI WIFI (MS-7E79)" or
            "PRO B850-P WIFI (MS-7E56)" or
            "PRO B850-S WIFI6E (MS-7E80)" or
            "PRO B850M-A WIFI (MS-7E66)" or
            "PRO B850M-A WIFI PZ (MS-7E78)" or
            "PRO B850M-P WIFI (MS-7E71)" or
            "PRO B850M-VC WIFI6E (MS-7E71)" or
            "MAG X870 TOMAHAWK WIFI (MS-7E51)" or
            "MAG X870E GAMING MAX WIFI (MS-7E86)" or
            "MAG X870E TOMAHAWK MAX WIFI PZ (MS-7E84)" or
            "MAG X870E TOMAHAWK WIFI (MS-7E59)" or
            "MPG X870E CARBON WIFI (MS-7E49)" or
            "MPG X870I EDGE TI EVO WIFI (MS-7E50)" or
            "PRO X870-P WIFI (MS-7E47)" or
            "PRO X870E-P WIFI (MS-7E70)" or
            "PRO X870E-S EVO WIFI (MS-7E86)" or
            "X870 GAMING PLUS WIFI (MS-7E47)" or
            "X870E GAMING PLUS WIFI (MS-7E70)" or
            "MAG Z890 TOMAHAWK WIFI (MS-7E32)" or
            "MEG Z890 UNIFY-X (MS-7E20)" or
            "PRO Z890-P WIFI (MS-7E34)" or
            "Z890 GAMING PLUS WIFI (MS-7E34)";
    }
}
