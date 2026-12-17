using System.Runtime.InteropServices;
using RunningApps = Luma.Windows.Hardware.OutputFactory.RunningApps;

namespace Luma.Windows.Hardware;

/// <summary>Only the presence of conflicting lighting applications and the single OpenRGB
/// owner matter. On recent Windows 11 builds, skip the expensive per-thread timing snapshot.
/// The caller holds ProcessGate. Any unavailable or incomplete result uses Toolhelp instead.</summary>
internal static class ControllerSnapshot
{
    private const int BasicProcessInformation = 252; // SystemBasicProcessInformation, winternl.h
    private const int MoreData = unchecked((int)0xC0000004);
    private const int BufferLimit = 1024 * 1024;
    private static bool _supported = Environment.Is64BitProcess && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
    private static byte[]? _buffer;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry
    {
        public uint Next;
        public nint Pid, Parent;
        public ulong Sequence;
        public ushort NameBytes, MaxBytes;
        public nint Name;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(int informationClass, nint buffer, int size, out int length);

    internal static bool TryRead(out RunningApps apps)
    {
        apps = default;
        if (!_supported) return false;
        int capacity = _buffer?.Length ?? 65536;
        try
        {
            while (capacity <= BufferLimit)
            {
                // The native UNICODE_STRING values are pointers into this buffer. Pin it
                // across both the query and the bounds-checked conversion to offsets.
                if (_buffer == null || _buffer.Length < capacity)
                    _buffer = GC.AllocateArray<byte>(capacity, pinned: true);
                var buffer = _buffer;
                var address = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
                int status = NtQuerySystemInformation(BasicProcessInformation, address, buffer.Length, out int used);
                if (status == MoreData)
                {
                    buffer.AsSpan().Clear();
                    capacity = Math.Max(capacity * 2, used);
                    continue;
                }
                if (status == unchecked((int)0xC0000003)) _supported = false; // older Windows
                return status == 0 && (uint)used <= buffer.Length &&
                    TryParse(buffer.AsSpan(0, used), address, Environment.ProcessId, out apps);
            }
        }
        catch (EntryPointNotFoundException) { _supported = false; }
        finally { _buffer.AsSpan().Clear(); }
        return false;
    }

    internal static bool TryParse(ReadOnlySpan<byte> bytes, nint address, int currentPid, out RunningApps apps)
    {
        apps = default;
        bool self = false;
        var matches = new Matches();
        int header = Marshal.SizeOf<Entry>();
        var remaining = bytes;
        while (MemoryMarshal.TryRead(remaining, out Entry item))
        {
            if (item.Next > remaining.Length || (item.Next != 0 && (item.Next < header || item.Next % 8 != 0)))
                return false;
            if (item.Pid < 0 || item.Pid > int.MaxValue) return false;
            if (item.NameBytes > 0)
            {
                long offset = item.Name - address;
                if (offset < 0 || offset > bytes.Length - item.NameBytes || (offset & 1) != 0 ||
                    item.NameBytes > item.MaxBytes || (item.NameBytes & 1) != 0) return false;
                var name = MemoryMarshal.Cast<byte, char>(bytes.Slice((int)offset, item.NameBytes));
                if (name.Contains('\0')) return false;
                matches.Add(name, (int)item.Pid);
                self |= item.Pid == currentPid;
            }
            else if (item.Pid > 4) return false;
            if (item.Next == 0)
            {
                if (!self) return false;
                apps = matches.Apps;
                return true;
            }
            remaining = remaining[(int)item.Next..];
        }
        return false;
    }

    internal struct Matches
    {
        private int _openRgb;
        private bool _signal, _lighting, _igame, _trcc, _mystic, _steel, _fusion;
        internal readonly RunningApps Apps => new(_signal, _openRgb != 0, _lighting, _igame, _trcc)
            { SoleEnginePid = Math.Max(0, _openRgb), MysticLight = _mystic, SteelSeries = _steel, Fusion = _fusion };

        internal void Add(ReadOnlySpan<char> name, int pid)
        {
            const StringComparison rule = StringComparison.OrdinalIgnoreCase;
            if (name.Equals("OpenRGB.exe", rule)) _openRgb = _openRgb == 0 ? pid : -1;
            else if (name.Equals("SignalRGB.exe", rule)) _signal = true;
            else if (name.Equals("LightingService.exe", rule)) _lighting = true;
            else if (name.Equals("iGameCenter.exe", rule) || name.Equals("iGameCenterService.exe", rule))
                _igame = true;
            else if (name.Equals("TRCC.exe", rule) || name.Equals("USBLCD.exe", rule) || name.Equals("USBLCDNEW.exe", rule))
                _trcc = true;
            else if (name.Equals("LEDKeeper2.exe", rule) || name.Equals("Mystic_Light_Service.exe", rule))
                _mystic = true;
            else if (name.Equals("SteelSeriesGG.exe", rule) || name.Equals("SteelSeriesEngine3.exe", rule) ||
                name.Equals("SteelSeriesGGClient.exe", rule)) _steel = true;
            // gcc.exe is also a compiler. Use the vendor's lighting service or
            // dedicated RGB executable, never the ambiguous front-end name alone.
            else if (name.Equals("RGBFusion.exe", rule) || name.Equals("RGBFusionRun.exe", rule) ||
                name.Equals("GCCService.exe", rule) ||
                name.Equals("GvLedService.exe", rule)) _fusion = true;
        }
    }
}
