using System.Globalization;
using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// Extract only a public model pair. Never retain the instance or serial tail.
internal readonly record struct UsbModel(ushort Vendor, ushort Product)
{
    internal static UsbModel? Parse(ReadOnlySpan<char> path)
    {
        const string head = @"\\?\hid#vid_";
        if (!path.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return null;
        return Pair(path[head.Length..]);
    }

    // LampArray can also return a shortened device ID. This is only an
    // ownership filter. Direct I/O still requires the full HID path above.
    internal static UsbModel? Lamp(ReadOnlySpan<char> path, bool includeOtherModels = false)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (path.StartsWith("HID: ", comparison)) path = path[5..];
        if (path.StartsWith(@"\\?\", comparison)) path = path[4..];
        if (path.StartsWith("HID#", comparison) || path.StartsWith("USB#", comparison)) path = path[4..];
        return path.StartsWith("VID_", comparison) ? Pair(path[4..], allowShort: true, includeOtherModels) : null;
    }

    private static UsbModel? Pair(ReadOnlySpan<char> path, bool allowShort = false, bool includeOtherModels = false)
    {
        const NumberStyles hex = NumberStyles.AllowHexSpecifier;
        if (path.Length < 13 || (path.Length == 13 ? !allowShort : path[13] is not ('&' or '#')) ||
            !path[4..9].Equals("&pid_", StringComparison.OrdinalIgnoreCase) ||
            !ushort.TryParse(path[..4], hex, CultureInfo.InvariantCulture, out ushort vendor) ||
            !ushort.TryParse(path[9..13], hex, CultureInfo.InvariantCulture, out ushort product)) return null;
        // Only for diagnostics on Windows-selected LampArrays. Never grant
        // direct access or claim a device based on an unfamiliar pair.
        if (includeOtherModels) return vendor is 0 or 0xFFFF ? null : new(vendor, product);
        return (vendor, product) switch
        {
            (0x0B05, _) when AuraProtocol.Supported(product) || AuraProtocol.Addressable(product) => new(vendor, product),
            (NzxtProtocol.Vendor, _) when NzxtProtocol.Channels(product) > 0 => new(vendor, product),
            (CorsairProtocol.Vendor, _) when CorsairProtocol.Ports(product) > 0 => new(vendor, product),
            (ChromaProtocol.Vendor, _) when ChromaProtocol.Find(product) != null => new(vendor, product),
            (LogitechProtocol.Vendor, _) when LogitechProtocol.Supported(product) => new(vendor, product),
            (UniHubProtocol.Vendor, _) when UniHubProtocol.Supported(product) => new(vendor, product),
            (WootingProtocol.Vendor, _) when WootingProtocol.Supported(product) => new(vendor, product),
            (KeychronProtocol.Vendor, _) when KeychronProtocol.Supported(product) => new(vendor, product),
            (0x0DB0, 0x0076) or (0x1462, >= 0x7000 and < 0x8000) or (0x048D, 0x5702 or 0x5711) or
            (0x26CE, 0x01A2 or 0x01A6) or (0x0416, 0x5302) or (0x1038, _) => new(vendor, product),
            _ => null
        };
    }
}

internal readonly record struct HidShape(ushort Page = 0, ushort Usage = 0, ushort Input = 0,
    ushort Output = 0, ushort Feature = 0, int Error = 0)
{
    internal HidFields? Fields { get; init; }
    internal bool FromScreen { get; init; }
}

// The same descriptor requirements drive the opt-in explanation and the
// actual adapters. A match alone never authorizes a write. A null dimension
// means the protocol makes no requirement on that type of report.
internal readonly record struct HidProfile(ushort Page, ushort Usage,
    ushort? Input = null, ushort? Output = null, ushort? Feature = null, byte? Interface = null)
{
    internal static readonly HidProfile Aura = new(AuraProtocol.UsagePage, AuraProtocol.Usage,
        AuraProtocol.Size, AuraProtocol.Size);
    internal static readonly HidProfile Fusion = new(FusionProtocol.UsagePage, FusionProtocol.Report,
        Feature: FusionProtocol.Bytes);
    internal static readonly HidProfile Mystic = new(0xFF00, 1, 64, 64, MysticProtocol.FeatureBytes);
    internal static readonly HidProfile Aerox = new(0xFFC0, 1, SteelSeriesUsb.ReportSize,
        SteelSeriesUsb.ReportSize, Interface: 3);
    internal static readonly HidProfile Screen = new(0xFF06, 1, 37, TrccProtocol.Block + 1, 9, 0);
    internal static readonly HidProfile Logitech = new(0xFF00, 2, LogitechProtocol.Bytes, LogitechProtocol.Bytes);
    internal static readonly HidProfile UniHub = new(0xFF72, 0xA1, Output: UniHubProtocol.Size, Interface: 1);
    internal static readonly HidProfile Wooting = new(0xFF55, 1, WootingProtocol.Size, WootingProtocol.Size, 8);
    internal static readonly HidProfile Keychron = new(0xFF60, 0x61, KeychronProtocol.Bytes, KeychronProtocol.Bytes, 0);

    internal static HidProfile? For(UsbModel usb) => usb switch
    {
        { Vendor: AuraProtocol.Vendor, Product: var id } when AuraProtocol.Supported(id) || AuraProtocol.Addressable(id) => Aura,
        { Vendor: FusionProtocol.Vendor, Product: 0x5702 or 0x5711 } => Fusion,
        { Vendor: 0x1038, Product: var id } when SteelSeriesUsb.Native(id) => Aerox,
        { Vendor: 0x0416, Product: 0x5302 } => Screen,
        { Vendor: LogitechProtocol.Vendor, Product: var id } when LogitechProtocol.Supported(id) => Logitech,
        { Vendor: UniHubProtocol.Vendor, Product: var id } when UniHubProtocol.Supported(id) => UniHub,
        { Vendor: WootingProtocol.Vendor, Product: var id } when WootingProtocol.Supported(id) => Wooting,
        { Vendor: KeychronProtocol.Vendor, Product: var id } when KeychronProtocol.Supported(id) => Keychron,
        _ => null
    };

    internal bool Matches(HidShape shape) => shape.Error == 0 && Page == shape.Page && Usage == shape.Usage &&
        (Input == null || Input == shape.Input) && (Output == null || Output == shape.Output) &&
        (Feature == null || Feature == shape.Feature);

    internal bool Matches(UsbInterface port) => (Interface == null || Interface == port.Interface) && Matches(port.Shape);
}

// HIDP_CAPS only gives a collection's largest feature report. Several board
// generations share a VID/PID. Keep the IDs and value shapes separately,
// without inferring a message length from a partial list of fields.
internal sealed record HidFields
{
    internal string Description { get; }
    internal bool ZoneEffects { get; private init; }
    internal bool PixelFields { get; private init; }
    internal bool LegacySettings { get; private init; }
    internal bool MysticLayout { get; private init; }
    private HidFields(string description) => Description = description;

    internal static HidFields? From(ushort maximum, IEnumerable<(byte Id, ushort Bits, ushort Count)> fields)
    {
        if (maximum <= 1) return null;
        var raw = fields.Take(129).ToArray();
        var values = raw.Take(128)
            .Where(f => f.Bits > 0 && f.Count > 0 && (uint)f.Bits * f.Count <= (maximum - 1) * 8u)
            .Distinct().Order().Take(16).ToArray();
        if (values.Length == 0) return null;
        return new(string.Join("  ·  ", values.Select(f => $"0x{f.Id:X2} = {f.Bits} × {f.Count}")))
        {
            // Require each entire value exactly once. A truncated, aliased
            // or legacy descriptor cannot be used as a write permission.
            MysticLayout = maximum == MysticProtocol.FeatureBytes && raw.Length <= 128 &&
                raw.Count(f => f.Id == 0x50) == 1 && raw.Any(f => f is (0x50, 8, 289)) &&
                raw.Count(f => f.Id == 0x51) == 1 && raw.Any(f => f is (0x51, 8, 726)) &&
                !raw.Any(f => f.Id == 0x52),
            // Labels for the MSI FF00:0001 diagnostic only. A field is not
            // a complete report and cannot authorize any hardware operation.
            ZoneEffects = values.Any(f => f is (0x50, 8, 289)),
            PixelFields = values.Any(f => f is (0x51, 8, 726) or (>= 0xB0 and <= 0xB3, 8, 760)),
            LegacySettings = values.Any(f => f is (0x52, 8, 111 or 161 or 184))
        };
    }
}

internal readonly record struct UsbInterface(UsbModel Model, byte? Interface, HidShape Shape)
{
    internal int Collections { get; init; } = 1;

    internal static byte? InterfaceNumber(ReadOnlySpan<char> path)
    {
        // Only parse MI_xx tokens in the hardware ID. The instance tail can
        // contain arbitrary text and must never be inspected for parameters.
        if (path.Length < 25) return null;
        var hardware = path[8..];
        int end = hardware.IndexOf('#');
        if (end < 0) return null;
        hardware = hardware[..end];
        int mi = hardware.IndexOf("&mi_", StringComparison.OrdinalIgnoreCase);
        if (mi < 0 || mi + 6 > hardware.Length || mi + 6 < hardware.Length && hardware[mi + 6] != '&') return null;
        return byte.TryParse(hardware.Slice(mi + 4, 2), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var result) ? result : null;
    }

    internal static UsbInterface[] Inspect(IEnumerable<string> paths, Func<string, HidShape> read, CancellationToken token)
    {
        var found = new Dictionary<UsbInterface, int>();
        int examined = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (UsbModel.Parse(path) is not { } usb) continue;
            if (usb.Vendor == ChromaProtocol.Vendor && !ChromaOutput.Candidate(path)) continue;
            if (usb.Vendor == UniHubProtocol.Vendor && InterfaceNumber(path) != HidProfile.UniHub.Interface) continue;
            if (++examined > 64) break;
            var shape = read(path);
            if (usb.Vendor == WootingProtocol.Vendor && shape.Error == 0 && shape.Page != HidProfile.Wooting.Page) continue;
            if (usb.Vendor == KeychronProtocol.Vendor && shape.Error == 0 && shape.Page != HidProfile.Keychron.Page) continue;
            // Skip keyboard, mouse and media key collections. Report only
            // candidate lighting interfaces and their public descriptor sizes.
            if (usb.Vendor is 0x1038 or LogitechProtocol.Vendor && shape.Error == 0 && shape.Page < 0xFF00 && shape.Page != 0x59)
                continue;
            var item = new UsbInterface(usb, InterfaceNumber(path), shape);
            found[item] = found.GetValueOrDefault(item) + 1;
        }
        return found.Select(pair => pair.Key with { Collections = pair.Value })
            .OrderBy(p => p.Model.Vendor).ThenBy(p => p.Model.Product).ThenBy(p => p.Interface)
            .ThenBy(p => p.Shape.Page).ThenBy(p => p.Shape.Usage).ToArray();
    }
}
