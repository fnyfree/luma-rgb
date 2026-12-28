using Luma.Core.Hardware;
using System.Runtime.InteropServices;
using System.Globalization;
using Microsoft.Win32;

namespace Luma.Windows.Hardware;

internal sealed record DisplayAdapter(string Name, uint Device, uint Subsystem)
{
    public bool IsColorful => ColorfulProtocol.FrameLength(Device, Subsystem) != 0;
    public bool IsIntegrated => Name.Contains("Integrated", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Intel(R) UHD", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Intel(R) Iris", StringComparison.OrdinalIgnoreCase)
        || Name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase);
}

internal sealed record Inventory(string Board, MemoryModule[] Memory, DisplayAdapter[] Adapters, bool Aura)
{
    internal AuraPreset SavedAura { get; init; }
    internal bool CommonMystic { get; init; }
    internal bool IsMsi => CommonMystic || Board.Contains("(MS-", StringComparison.OrdinalIgnoreCase);
    internal SteelSeriesPort[] SteelSeries { get; init; } = [];
    internal UsbModel[] LightingUsb { get; init; } = [];
    internal bool HasAddressable => LightingUsb.Any(p => p.Vendor == AuraProtocol.Vendor &&
        AuraProtocol.Addressable(p.Product));

    // Used only on the devices page or an explicit log refresh. Reading the
    // PnP collection names requires no device handles or reports to a receiver.
    internal Inventory WithUsb(string[] paths, ushort[]? lampProducts)
    {
        var products = new Dictionary<ushort, bool>();
        var models = new HashSet<UsbModel>();
        bool common = false;
        const string prefix = @"\\?\hid#vid_0db0&pid_0076";
        foreach (var path in paths)
        {
            if (models.Count < 32 && UsbModel.Parse(path) is { } usb) models.Add(usb);
            if (path.Length > prefix.Length && path[prefix.Length] is '#' or '&' &&
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) common = true;
            if (SteelSeriesUsb.Product(path) is not ushort pid) continue;
            products[pid] = products.GetValueOrDefault(pid) ||
                UsbInterface.InterfaceNumber(path) == HidProfile.Aerox.Interface;
        }
        return this with
        {
            CommonMystic = common,
            LightingUsb = models.OrderBy(m => m.Vendor).ThenBy(m => m.Product).ToArray(),
            SteelSeries = products.OrderBy(p => p.Key).Take(24)
                .Select(p => new SteelSeriesPort(p.Key, p.Value, lampProducts?.Contains(p.Key))).ToArray()
        };
    }

    internal Inventory RefreshUsb()
    {
        string[] paths;
        try { paths = AuraHid.PresentPaths(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return this; }
        ushort[]? lamps = null;
        if (paths.Any(p => SteelSeriesUsb.Product(p).HasValue))
        {
            try
            {
                using var timeout = new CancellationTokenSource(800);
                lamps = LampNative.Find(timeout.Token).Select(d => SteelSeriesUsb.Product(d.Id))
                    .OfType<ushort>().ToArray();
            }
            catch (Exception e) when (e is COMException or IOException or OperationCanceledException or UnauthorizedAccessException) { }
        }
        return WithUsb(paths, lamps);
    }

    // Only the device page needs the optional vendor hint. No watcher or extra tray polling.
    internal static Inventory ForDevices()
    {
        var inventory = Read().RefreshUsb();
        return inventory.Aura && OutputFactory.Service("LightingService") == OutputFactory.ServiceState.Running
            ? inventory with { SavedAura = AuraProfile.Read().Preset } : inventory;
    }

    internal static string BoardProduct()
    {
        try
        {
            return (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS",
                "BaseBoardProduct", "") as string)?.Trim() ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return ""; }
    }

    public static Inventory Read()
    {
        var memory = Modules();
        var displays = GetAdapters();
        var board = BoardProduct();
        var aura = false;
        try
        {
            aura = AuraHid.Enumerate().Any(d => d.Compatible || d.Error is 5 or 32);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return new(board, memory, displays, aura);
    }

    internal static DisplayAdapter[] GetAdapters()
    {
        var result = new List<DisplayAdapter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint index = 0; index < 64; index++)
        {
            var item = new Display { Size = (uint)Marshal.SizeOf<Display>() };
            if (!EnumDisplayDevicesW(null, index, ref item, 0)) break;
            if (item.Id is not { Length: > 0 } id || !id.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase))
                continue;
            // Windows can expose a display device for every connector of one adapter.
            if (!seen.Add(id)) continue;
            var device = Number(id, "DEV_", 4) << 16 | Number(id, "VEN_", 4);
            result.Add(new(item.Name.Trim(), device, Number(id, "SUBSYS_", 8)));
        }
        return result.ToArray();
    }

    private static uint Number(string id, string key, int length)
    {
        var index = id.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        return index >= 0 && index + key.Length + length <= id.Length &&
            uint.TryParse(id.AsSpan(index + key.Length, length), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out var number) ? number : 0;
    }

    internal static MemoryModule[] Modules()
    {
        const uint rawSmbios = 0x52534D42;
        var size = GetSystemFirmwareTable(rawSmbios, 0, null, 0);
        if (size is < 8 or > 4_194_304) return [];
        var buffer = new byte[size];
        try
        {
            return GetSystemFirmwareTable(rawSmbios, 0, buffer, size) == size ? MemoryInventory.Read(buffer) : [];
        }
        finally { Array.Clear(buffer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Display
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint index, ref Display display, uint flags);
    [DllImport("kernel32.dll")]
    private static extern uint GetSystemFirmwareTable(uint provider, uint table, [Out] byte[]? buffer, uint length);
}

internal sealed record SteelSeriesPort(ushort Product, bool Interface3, bool? LampArray)
{
    internal string? Receiver => SteelSeriesUsb.Receiver(Product);
    internal string Label => "赛睿  ·  " + (SteelSeriesUsb.Mouse(Product) ?? Receiver ?? "USB 外设") + $"  ·  1038:{Product:X4}";
}
