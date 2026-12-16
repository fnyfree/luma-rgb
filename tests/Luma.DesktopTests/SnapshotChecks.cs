using System.Runtime.InteropServices;
using System.Text;
using Luma.Windows.Hardware;
using Entry = Luma.Windows.Hardware.ControllerSnapshot.Entry;
using RunningApps = Luma.Windows.Hardware.OutputFactory.RunningApps;

namespace Luma.DesktopTests;

internal static class SnapshotChecks
{
    private const int Stride = 128;
    private const int Address = 0x100000;
    private const int Self = 500;

    private static byte[] Buffer(params string[] names)
    {
        var bytes = new byte[names.Length * Stride];
        for (int i = 0; i < names.Length; ++i)
        {
            int offset = i * Stride;
            var size = (ushort)Encoding.Unicode.GetBytes(names[i], bytes.AsSpan(offset + 48));
            var entry = new Entry
            {
                Next = i == names.Length - 1 ? 0u : Stride,
                Pid = i == 0 ? Self : Self + i,
                NameBytes = size, MaxBytes = (ushort)(size + 2), Name = Address + offset + 48
            };
            MemoryMarshal.Write(bytes.AsSpan(offset), in entry);
        }
        return bytes;
    }

    private static void Expect(byte[] bytes, RunningApps expected)
    {
        if (!ControllerSnapshot.TryParse(bytes, Address, Self, out var actual) || actual != expected)
            throw new InvalidOperationException($"Conflict detection mismatch. Expected {expected}, got {actual}.");
    }

    internal static void Run()
    {
        if (IntPtr.Size != 8) return; // 32-bit Windows uses Toolhelp.
        if (Marshal.SizeOf<Entry>() != 48 || Marshal.OffsetOf<Entry>(nameof(Entry.Name)) != 40)
            throw new InvalidOperationException("Unexpected SYSTEM_BASICPROCESS_INFORMATION layout.");
        Expect(Buffer("Luma.exe", "OpenRGB.exe.bak", "notSignalRGB.exe", "TRCC2.exe"), default);
        Expect(Buffer("Luma.exe", "OpenRgb.EXE", "SignalRGB.exe", "LightingService.EXE",
            "iGameCenter.exe", "USBLCdNew.exe"), new RunningApps(true, true, true, true, true)
            { SoleEnginePid = Self + 1 });
        Expect(Buffer("Luma.exe", "OpenRGB.exe", "OpenRGB.exe", "OpenRGB.exe", "iGameCenterService.exe", "TRCC.exe"),
            new RunningApps(false, true, false, true, true));
        Expect(Buffer("Luma.exe", "USBLCD.exe"), new RunningApps(false, false, false, false, true));
        Expect(Buffer("Luma.exe", "LedKeeper2.exe", "SteelSeriesGG.exe"),
            new RunningApps() { MysticLight = true, SteelSeries = true });
        Expect(Buffer("Luma.exe", "Mystic_Light_Service.exe", "SteelSeriesEngine3.exe"),
            new RunningApps() { MysticLight = true, SteelSeries = true });
        Expect(Buffer("Luma.exe", "LedKeeper2.exe.disabled", "notSteelSeriesGG.exe"), default);

        static void Invalid(ReadOnlySpan<byte> data, int pid = Self)
        {
            if (ControllerSnapshot.TryParse(data, Address, pid, out var result) || result != default)
                throw new InvalidOperationException("Partial snapshot accepted.");
        }
        var bytes = Buffer("Luma.exe", "SignalRGB.exe", "OpenRGB.exe");
        Invalid(bytes, Self + 100);
        Invalid(bytes.AsSpan(0, 45));
        Invalid(bytes.AsSpan(0, 2 * Stride + 4));
        Invalid(Buffer("Luma.exe", "TRCC\0.exe"));
        Invalid(Buffer("Luma.exe", ""));
        ref var entry = ref MemoryMarshal.AsRef<Entry>(bytes.AsSpan(2 * Stride));
        var valid = entry;
        entry.Next = uint.MaxValue; Invalid(bytes);
        entry.Next = 8; Invalid(bytes);
        entry.Next = 49; Invalid(bytes);
        entry = valid; entry.Pid = -1; Invalid(bytes);
        entry = valid; entry.Name = Address - 2; Invalid(bytes);
        entry = valid; entry.Name = Address + bytes.Length - 2; Invalid(bytes);
        entry = valid; entry.Name++; Invalid(bytes);
        entry = valid; entry.NameBytes--; Invalid(bytes);
        entry = valid; entry.MaxBytes = 0; Invalid(bytes);
    }
}
