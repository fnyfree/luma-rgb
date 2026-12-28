using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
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

    private enum App
    {
        OpenRgb, Signal, Lighting, IGame, Trcc, Mystic, Nzxt, Corsair, CorsairUsb, Polychrome,
        Liquidctl, UniHub, Wooting, Keychron, Logitech, Chroma, Steel, Fusion
    }

    // Resolve the executable names directly from the native snapshot. No
    // process strings, lowercase copies or new dictionaries on each scan.
    private static FrozenDictionary<string, App> BuildIndex()
    {
        var names = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        void Register(App kind, params ReadOnlySpan<string> aliases)
        {
            foreach (var alias in aliases) names.Add(alias, kind);
        }
        Register(App.OpenRgb, "OpenRGB.exe");
        Register(App.Signal, "SignalRGB.exe");
        Register(App.Lighting, "LightingService.exe");
        Register(App.IGame, "iGameCenter.exe", "iGameCenterService.exe");
        Register(App.Trcc, "TRCC.exe", "USBLCD.exe", "USBLCDNEW.exe");
        Register(App.Mystic, "LEDKeeper2.exe", "LEDKeeper.exe", "Mystic_Light_Service.exe", "MysticLight.exe");
        Register(App.Nzxt, "NZXT CAM.exe", "NZXT CAM Helper.exe", "cam_helper.exe");
        Register(App.Corsair, "iCUE.exe", "Corsair.Service.exe");
        Register(App.CorsairUsb, "Corsair.Service.CpuIdRemote64.exe");
        Register(App.Polychrome, "AsrPolychromeRGB.exe", "AsrPolychromeRGB64.exe", "AsrPolychromeRGBService.exe", "AsrLed.exe");
        Register(App.Liquidctl, "liquidctl.exe");
        Register(App.UniHub, "L-Connect 3.exe", "L-Connect.exe", "L-Connect-Service.exe", "LConnectService.exe");
        Register(App.Wooting, "Wootility.exe", "Wootility Beta.exe");
        Register(App.Keychron, "Keychron Launcher.exe", "VIA.exe", "Vial.exe", "Keychron Engine.exe");
        Register(App.Logitech, "lghub.exe", "lghub_agent.exe", "LCore.exe", "logioptionsplus_agent.exe");
        Register(App.Chroma, "Razer Synapse.exe", "RazerAppEngine.exe", "Razer Synapse Service.exe", "RazerSynapse.exe",
            "RzSDKService.exe", "RzChromaStreamServer.exe", "RzChromaConnectServer.exe");
        Register(App.Steel, "SteelSeriesGG.exe", "SteelSeriesEngine3.exe", "SteelSeriesGGClient.exe");
        // gcc.exe is also a compiler. Match only the vendor's lighting programs.
        Register(App.Fusion, "RGBFusion.exe", "RGBFusionRun.exe", "GCCService.exe", "GvLedService.exe");
        return names.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly FrozenDictionary<string, App>.AlternateLookup<ReadOnlySpan<char>> Programs =
        BuildIndex().GetAlternateLookup<ReadOnlySpan<char>>();

    internal struct Matches
    {
        private int _openRgb;
        private bool _signal, _lighting, _igame, _trcc, _mystic, _steel, _fusion, _otherMemory;
        private UsbOwner _otherUsb;
        internal readonly RunningApps Apps => new(_signal, _openRgb != 0, _lighting, _igame, _trcc)
            { SoleEnginePid = Math.Max(0, _openRgb), MysticLight = _mystic, SteelSeries = _steel, Fusion = _fusion,
                OtherUsb = _otherUsb, OtherMemory = _otherMemory };

        internal void Add(ReadOnlySpan<char> name, int pid)
        {
            if (!Programs.TryGetValue(name, out var app)) return;
            switch (app)
            {
                case App.OpenRgb: _openRgb = _openRgb == 0 ? pid : -1; break;
                case App.Signal: _signal = true; break;
                case App.Lighting: _lighting = true; break;
                case App.IGame: _igame = true; break;
                case App.Trcc: _trcc = true; break;
                case App.Mystic: _mystic = true; break;
                case App.Nzxt: _otherUsb |= UsbOwner.Nzxt | UsbOwner.Kraken; break;
                case App.Corsair: _otherUsb |= UsbOwner.Corsair; _otherMemory = true; break;
                case App.CorsairUsb: _otherUsb |= UsbOwner.Corsair; break;
                case App.Polychrome: _otherUsb |= UsbOwner.Polychrome; _otherMemory = true; break;
                case App.Liquidctl: _otherUsb |= UsbOwner.Corsair | UsbOwner.Nzxt | UsbOwner.Kraken; break;
                case App.UniHub: _otherUsb |= UsbOwner.UniHub; break;
                case App.Wooting: _otherUsb |= UsbOwner.Wooting; break;
                case App.Keychron: _otherUsb |= UsbOwner.Keychron; break;
                case App.Logitech: _otherUsb |= UsbOwner.Logitech; break;
                case App.Chroma: _otherUsb |= UsbOwner.Chroma; break;
                case App.Steel: _steel = true; break;
                case App.Fusion: _fusion = true; break;
            }
        }
    }
}
