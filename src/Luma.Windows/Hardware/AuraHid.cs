using System.ComponentModel;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal sealed record AuraInterface(string Path, ushort Product, ushort UsagePage, ushort Usage,
    ushort InputSize, ushort OutputSize, int Error)
{
    internal bool Compatible => Error == 0 && UsagePage == AuraProtocol.UsagePage && Usage == AuraProtocol.Usage
        && InputSize == AuraProtocol.Size && OutputSize == AuraProtocol.Size;
}

internal static class AuraHid
{
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Caps
    {
        internal ushort Usage, Page, InputLength, OutputLength;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr data);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, out Caps caps);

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

    internal static AuraInterface[] Enumerate()
    {
        var interfaces = new List<AuraInterface>();
        const string prefix = @"\\?\hid#vid_0b05&pid_";
        foreach (var path in PresentPaths())
        {
            // Filter paths before opening even a metadata-only handle. Never open unrelated HID collections.
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length < prefix.Length + 4 ||
                !ushort.TryParse(path.AsSpan(prefix.Length, 4), System.Globalization.NumberStyles.HexNumber,
                    null, out var product) || !AuraProtocol.Supported(product)) continue;
            using var handle = CreateFileW(path, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out var data))
            {
                interfaces.Add(new(path, product, 0, 0, 0, 0, Marshal.GetLastWin32Error()));
                continue;
            }
            try
            {
                if (HidP_GetCaps(data, out var caps) >= 0)
                    interfaces.Add(new(path, product, caps.Page, caps.Usage, caps.InputLength, caps.OutputLength, 0));
            }
            finally { HidD_FreePreparsedData(data); }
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
        try { return new FileStream(handle, FileAccess.ReadWrite, bufferSize: 1, isAsync: true); }
        catch { handle.Dispose(); throw; }
    }
}
