using System.Runtime.Intrinsics.X86;
using Luma.Windows.Services;

namespace Luma.Windows.Hardware;

internal sealed partial class PawnBus
{
    internal static byte[] ThermalModule(MemoryChipset chip) => ReadPinnedModule(chip switch
    {
        MemoryChipset.Amd => "AMDFamily17.bin",
        MemoryChipset.Intel => "IntelMSR.bin",
        _ => throw Unsupported()
    });

    // Separate executor from ENE. No shared buffers or SMBus waits on the LCD thread.
    // Neither a scene nor a panel message can supply a module, operation or address.
    internal sealed class Thermal : CpuThermometer.IReader
    {
        private readonly ulong[] _input = new ulong[1], _output = new ulong[1];
        private readonly Mutex? _pci;
        private readonly Library _api;
        private nint _executor;
        private uint _target;
        public MemoryChipset Vendor { get; }

        private Thermal(MemoryChipset vendor, Library library)
        {
            Vendor = vendor;
            _api = library;
            if (vendor == MemoryChipset.Amd) _pci = new(false, @"Global\Access_PCI");
        }

        internal static bool Supported(MemoryChipset vendor, int signature, int thermal)
        {
            int family = (signature >> 8) & 15;
            if (family == 15) family += (signature >> 20) & 255;
            return vendor switch
            {
                MemoryChipset.Amd => family is 0x17 or 0x19 or 0x1A,
                MemoryChipset.Intel => family == 6 && (thermal & (1 << 6)) != 0,
                _ => false
            };
        }

        internal static CpuThermometer.IReader? Open()
        {
            if (DesktopPackage.Installed || !Environment.Is64BitProcess || !X86Base.IsSupported || !Elevated)
                return null;
            var vendor = Chipset();
            int max = X86Base.CpuId(0, 0).Eax;
            if (max < 1 || !Supported(vendor, X86Base.CpuId(1, 0).Eax,
                    max >= 6 ? X86Base.CpuId(6, 0).Eax : 0) ||
                OutputFactory.Service("PawnIO") != OutputFactory.ServiceState.Running) return null;

            byte[] image = ThermalModule(vendor);
            var reader = new Thermal(vendor, Api);
            try
            {
                if (reader._api.Open(out reader._executor) != 0 || reader._executor == 0 ||
                    reader._api.Load(reader._executor, image, (nuint)image.Length) != 0) throw BadModule();
                if (vendor == MemoryChipset.Intel)
                {
                    reader._input[0] = 0x1A2; // IA32_TEMPERATURE_TARGET
                    if (!reader.ReadValue(out reader._target) || !ValidTarget(reader._target)) throw Unsupported();
                    reader._input[0] = 0x1B1; // IA32_PACKAGE_THERM_STATUS
                }
                else reader._input[0] = 0x00059800; // Zen reporting temperature
                return reader;
            }
            catch { reader.Dispose(); throw; }
        }

        private bool ReadValue(out uint value)
        {
            value = 0;
            if (_executor == 0 || _api.Execute(_executor,
                Vendor == MemoryChipset.Intel ? "ioctl_read_msr" : "ioctl_read_smn",
                _input, 1, _output, 1, out var count) != 0 || count != 1) return false;
            value = (uint)_output[0];
            return true;
        }

        public int? Read()
        {
            if (_pci == null) return ReadValue(out uint status) ? Intel(_target, status) : null;
            // The AMD module selects the fixed SMN index via PCI configuration space.
            // Never contend with other readers or hold this mutex across a frame.
            try { if (!_pci.WaitOne(0)) return null; }
            catch (AbandonedMutexException) { }
            try { return ReadValue(out uint raw) ? Ryzen(raw) : null; }
            finally { _pci.ReleaseMutex(); }
        }

        private static bool ValidTarget(uint raw) => ((raw >> 16) & 255) is >= 60 and <= 125;

        internal static int? Intel(uint target, uint status)
        {
            if (!ValidTarget(target) || (status & (1U << 31)) == 0) return null;
            int celsius = (int)((target >> 16) & 255) - (int)((status >> 16) & 255);
            return celsius is > 0 and <= 125 ? celsius : null;
        }

        internal static int? Ryzen(uint raw)
        {
            int eighths = (int)(raw >> 21);
            if ((raw & (1 << 19)) != 0 || (raw & 0x30000) == 0x30000) eighths -= 49 * 8;
            return eighths is >= 8 and <= 130 * 8 ? (eighths + 4) / 8 : null;
        }

        public void Dispose()
        {
            var executor = Interlocked.Exchange(ref _executor, 0);
            if (executor != 0) _api.Close(executor);
            _pci?.Dispose();
        }
    }
}

// Owned exclusively by the screen worker. No background timers, subscriptions or stale temperatures.
internal sealed class CpuThermometer(Func<CpuThermometer.IReader?> open, TimeProvider time) : IDisposable
{
    internal interface IReader : IDisposable
    {
        MemoryChipset Vendor { get; }
        int? Read();
    }

    private IReader? _reader;
    private long _retry;
    private int _misses;

    internal MonitorSample Sample(bool requested, MonitorSample fallback)
    {
        if (!requested)
        {
            Dispose();
            return fallback;
        }
        if (time.GetTimestamp() < _retry) return fallback;
        try
        {
            _reader ??= open();
            if (_reader != null)
            {
                if (_reader.Read() is int value and > 0 and <= 130)
                {
                    _misses = 0;
                    return fallback with { CpuTemp = value, CpuDirect = _reader.Vendor, CoreTemp = false };
                }
                if (++_misses < 3) return fallback;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or WaitHandleCannotBeOpenedException or System.Security.SecurityException
            or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception)
        { }
        Dispose();
        _retry = time.GetTimestamp() + time.TimestampFrequency * 60;
        return fallback;
    }

    public void Dispose()
    {
        _reader?.Dispose();
        _reader = null;
        _misses = 0;
        _retry = 0;
    }
}
