using System.ComponentModel;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal sealed record AuraInterface(string Path, ushort Product, ushort UsagePage, ushort Usage,
    ushort InputSize, ushort OutputSize, int Error)
{
    internal bool Compatible => (AuraProtocol.Supported(Product) || AuraProtocol.Addressable(Product)) &&
        HidProfile.Aura.Matches(new HidShape(UsagePage, Usage, InputSize, OutputSize, Error: Error));

    // A connected writer already has the exact interface path. Probe that path
    // afresh so removal or a descriptor change still triggers full rediscovery.
    internal bool StillPresent(Func<string, HidShape> read) => Compatible && HidProfile.Aura.Matches(read(Path));
}

internal static class AuraHid
{
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Caps
    {
        [FieldOffset(0)] internal ushort Usage;
        [FieldOffset(2)] internal ushort Page;
        [FieldOffset(4)] internal ushort InputLength;
        [FieldOffset(6)] internal ushort OutputLength;
        [FieldOffset(8)] internal ushort FeatureLength;
        [FieldOffset(58)] internal ushort FeatureButtons;
        [FieldOffset(60)] internal ushort FeatureValues;
    }

    // HIDP_VALUE_CAPS from hidpi.h. These are fixed-width descriptor fields.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct ValueCaps
    {
        [FieldOffset(2)] internal byte ReportId;
        [FieldOffset(3)] internal byte Alias;
        [FieldOffset(18)] internal ushort Bits;
        [FieldOffset(20)] internal ushort Count;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr data);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, out Caps caps);

    [DllImport("hid.dll")]
    private static extern int HidP_InitializeReportForID(int type, byte id, nint data, [Out] byte[] buffer, int length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int type, [Out] ValueCaps[] values, ref ushort length, nint data);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out int size, ref Guid type, IntPtr device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid type, IntPtr device, [Out] char[] buffer, int size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr attributes,
        FileMode mode, uint flags, IntPtr template);

    internal static string BoardName =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardProduct", null)
        as string ?? "ASUS Aura";

    internal static string[] PresentPaths()
    {
        HidD_GetHidGuid(out var guid);
        if (CM_Get_Device_Interface_List_SizeW(out var length, ref guid, IntPtr.Zero, 0) != 0 ||
            length is <= 0 or > 2_097_152) throw new IOException("无法读取 Windows HID 设备列表。");
        var buffer = new char[length];
        if (CM_Get_Device_Interface_ListW(ref guid, IntPtr.Zero, buffer, length, 0) != 0)
            throw new IOException("设备列表发生变化，请重试。");

        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    // Metadata only. No read/write access, feature report, input event or serial number.
    // Feature-only access never requests GENERIC_READ or GENERIC_WRITE and
    // cannot read input events. Check report zero against the live descriptor.
    internal static SafeFileHandle OpenFeatureZero(string path, int length)
    {
        var file = CreateFileW(path, 0, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
        try
        {
            if (file.IsInvalid || !HidD_GetPreparsedData(file, out var data)) throw new Win32Exception();
            try
            {
                if (HidP_GetCaps(data, out var caps) < 0 || caps.FeatureLength != length ||
                    HidP_InitializeReportForID(2, 0, data, new byte[length], length) < 0)
                    throw new InvalidDataException("灯控特征报告不匹配。");
                return file;
            }
            finally { HidD_FreePreparsedData(data); }
        }
        catch { file.Dispose(); throw; }
    }

    internal static HidShape Shape(string path) => Shape(path, false);

    // HidP initialises an in-memory packet from the descriptor. This sends
    // nothing to the device. A maximum length alone cannot prove an ID exists.
    internal static bool AcceptsRgbReports(SafeFileHandle file, UsbOwner owner)
    {
        if (owner is not (UsbOwner.UniHub or UsbOwner.Wooting or UsbOwner.Keychron)) return true;
        if (!HidD_GetPreparsedData(file, out var data)) return false;
        try
        {
            bool Report(int kind, byte id, int bytes) =>
                HidP_InitializeReportForID(kind, id, data, new byte[bytes], bytes) >= 0;
            if (owner == UsbOwner.Keychron)
                return Report(0, 0, KeychronProtocol.Bytes) && Report(1, 0, KeychronProtocol.Bytes);
            return owner == UsbOwner.UniHub
                ? Report(1, UniHubProtocol.Report, UniHubProtocol.Size)
                : Report(2, 1, 8) && Report(1, WootingProtocol.OutputReport, WootingProtocol.Size);
        }
        finally { HidD_FreePreparsedData(data); }
    }

    internal static HidShape Shape(string path, bool features)
    {
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        return Metadata(handle, features);
    }

    internal static HidShape Metadata(SafeFileHandle handle, bool features = false)
    {
        if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out var data))
            return new(Error: Math.Max(1, Marshal.GetLastWin32Error()));
        try
        {
            if (HidP_GetCaps(data, out var caps) < 0) return new(Error: 13);
            var shape = new HidShape(caps.Page, caps.Usage, caps.InputLength, caps.OutputLength, caps.FeatureLength);
            ushort count = caps.FeatureValues;
            if (!features || caps.Page < 0xFF00 || caps.FeatureLength <= 1 || count is 0 or > 128) return shape;
            const int hidFeature = 2;
            var fields = new ValueCaps[count];
            if (HidP_GetValueCaps(hidFeature, fields, ref count, data) < 0 || count > fields.Length) return shape;
            if (HidProfile.Mystic.Matches(shape) && (caps.FeatureButtons != 0 || count != fields.Length ||
                fields.Any(f => f.Alias != 0))) return shape;
            return shape with { Fields = HidFields.From(caps.FeatureLength, fields.Take(count)
                .Where(f => f.Alias == 0).Select(f => (f.ReportId, f.Bits, f.Count))) };
        }
        finally { HidD_FreePreparsedData(data); }
    }

    internal static UsbInterface[] LightingMetadata(CancellationToken token, HidShape? active = null) =>
        LightingMetadata(PresentPaths(), path => Shape(path, true), token, active);

    internal static UsbInterface[] LightingMetadata(string[] paths, Func<string, HidShape> read,
        CancellationToken token, HidShape? active)
    {
        // The display owns an exclusive handle. Reopening it to read the
        // descriptor would report our own lock as a sharing violation.
        if (active is not { } shape || !HidProfile.Screen.Matches(shape) || paths.Count(CoolerHid.MatchesPath) != 1)
            return UsbInterface.Inspect(paths, read, token);
        return UsbInterface.Inspect(paths, path => CoolerHid.MatchesPath(path)
            ? shape with { FromScreen = true } : read(path), token);
    }

    internal static AuraInterface[] Enumerate(bool addressable = false)
    {
        var interfaces = new List<AuraInterface>();
        foreach (var path in PresentPaths())
        {
            // Filter paths before opening even a metadata-only handle. Never open unrelated HID collections.
            if (UsbModel.Parse(path) is not { Vendor: AuraProtocol.Vendor, Product: var product } ||
                AuraProtocol.Addressable(product) != addressable) continue;
            var caps = Shape(path);
            interfaces.Add(new(path, product, caps.Page, caps.Usage, caps.Input, caps.Output, caps.Error));
        }
        return interfaces.ToArray();
    }

    internal static FileStream Open(AuraInterface device)
    {
        if (!device.Compatible) throw new InvalidDataException("不匹配的 Aura HID 接口。");
        var handle = CreateFileW(device.Path, 0xC0000000, FileShare.ReadWrite, IntPtr.Zero,
            FileMode.Open, 0x40000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var code = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (code is 5 or 32) throw new DeviceBusyException("Aura 接口被占用，请先退出其他灯控软件。");
            throw new IOException(new Win32Exception(code).Message);
        }
        try
        {
            if (!HidProfile.Aura.Matches(Metadata(handle)))
                throw new InvalidDataException("Aura 接口描述已变化，请重新连接。");
            return new FileStream(handle, FileAccess.ReadWrite, bufferSize: 1, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }
}
