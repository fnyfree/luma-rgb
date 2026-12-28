using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Luma.Windows.Hardware;

// Read-only ADL2. One caller (the LCD worker), one private driver context.
// No Overdrive changes, polling sessions, WMI subscriptions or background task.
internal sealed class RadeonSensors : IDisposable
{
    // Windows AdapterInfo, ADLPMLogDataOutput from AMD's public ADL headers.
    internal const int AdapterSize = 1572, SampleSize = 4 + 256 * 8;
    private const int Edge = 8, Activity = 19;
    private readonly Func<ILibrary?> _open;
    private readonly TimeProvider _time;
    private long _retry;
    private ILibrary? _library;
    private int _adapter;
    private string? _name;
    private byte[]? _buffer;

    internal interface ILibrary : IDisposable
    {
        int Count();
        bool Adapters(byte[] records);
        bool Read(int index, byte[] sample);
    }

    internal RadeonSensors() : this(Library.Open, TimeProvider.System) { }
    internal RadeonSensors(Func<ILibrary?> open, TimeProvider time)
    {
        _open = open;
        _time = time;
    }

    private static int Number(ReadOnlySpan<byte> bytes, int at) =>
        BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);

    internal static (int Id, string? Name) Choose(ReadOnlySpan<byte> adapters)
    {
        (int Id, string? Name) choice = (-1, null);
        if (adapters.Length % AdapterSize != 0 || adapters.Length > 64 * AdapterSize) return choice;
        int best = -1;
        while (!adapters.IsEmpty)
        {
            var row = adapters[..AdapterSize];
            adapters = adapters[AdapterSize..];
            int id = Number(row, 4);
            // The Windows ADL adapter vendor field can be a decimal rendering
            // of the PCI vendor digits. Neither the UDID nor path is needed.
            if (Number(row, 0) != AdapterSize || id is < 0 or > 65535 ||
                Number(row, 276) is not (1002 or 0x1002) || Number(row, 792) != 1) continue;
            var bytes = row.Slice(280, 256);
            int count = bytes.IndexOf((byte)0);
            if (count is < 1 or > 96 || bytes[..count].IndexOfAnyExceptInRange((byte)32, (byte)126) >= 0) continue;
            string name = Encoding.ASCII.GetString(bytes[..count]).Trim();
            if (!name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) continue;
            int rank = name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ? 2 :
                name.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            if (rank <= best) continue;
            best = rank;
            choice = (id, name);
        }
        return choice;
    }

    private static int? ReadValue(ReadOnlySpan<byte> data, int id, int min, int max)
    {
        int pos = 4 + id * 8;
        int number = Number(data, pos + 4);
        return Number(data, pos) == 1 && number >= min && number <= max ? number : null;
    }

    internal static MonitorSample Parse(ReadOnlySpan<byte> data, string? name)
    {
        if (data.Length != SampleSize || Number(data, 0) != SampleSize) return default;
        int? degrees = ReadValue(data, Edge, 1, 130);
        int? load = ReadValue(data, Activity, 0, 100);
        if (degrees == null && load == null) return default;
        return new(null, null, degrees, load, name, false) { Adl = true };
    }

    private bool Connect()
    {
        _library = _open();
        if (_library == null) return false;
        int count = _library.Count();
        if (count is < 1 or > 64) return false;
        var rows = new byte[count * AdapterSize];
        try
        {
            for (int n = 0; n < rows.Length; n += AdapterSize)
                BinaryPrimitives.WriteInt32LittleEndian(rows.AsSpan(n), AdapterSize);
            if (!_library.Adapters(rows)) return false;
            (_adapter, _name) = Choose(rows);
            return _adapter >= 0;
        }
        finally { Array.Clear(rows); }
    }

    internal MonitorSample Read()
    {
        long now = _time.GetTimestamp();
        if (_retry != 0 && now < _retry) return default;
        try
        {
            if (_library != null || Connect())
            {
                var sample = _buffer ??= new byte[SampleSize];
                Array.Clear(sample);
                BinaryPrimitives.WriteInt32LittleEndian(sample, SampleSize);
                if (_library!.Read(_adapter, sample) && Parse(sample, _name) is { Adl: true } current)
                    return current;
            }
        }
        catch (Exception e) when (Missing(e)) { }
        Dispose();
        _retry = now + 60 * _time.TimestampFrequency;
        return default;
    }

    private static bool Missing(Exception e) => e is DllNotFoundException or EntryPointNotFoundException or
        BadImageFormatException or UnauthorizedAccessException or System.Security.SecurityException or IOException;

    public void Dispose()
    {
        var library = _library;
        _library = null;
        _name = null;
        _buffer = null;
        try { library?.Dispose(); }
        catch (Exception e) when (Missing(e)) { }
    }

    private sealed class Library : ILibrary
    {
        private const string Dll = "atiadlxx.dll";
        private nint _context;
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint Allocate(int size);
        private static readonly Allocate Memory = AllocateBuffer;

        private static nint AllocateBuffer(int size)
        {
            if (size is < 1 or > 16777216) return 0;
            try { return Marshal.AllocHGlobal(size); }
            catch (OutOfMemoryException) { return 0; }
        }

        internal static ILibrary? Open()
        {
            if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(Environment.SystemDirectory, Dll)) ||
                !Inventory.GetAdapters().Any(card => (card.Device & 65535) == 0x1002)) return null;
            var result = new Library();
            if (ADL2_Main_Control_Create(Memory, 1, out result._context) == 0 && result._context != 0) return result;
            result.Dispose();
            return null;
        }

        public int Count() => ADL2_Adapter_NumberOfAdapters_Get(_context, out int count) == 0 ? count : 0;
        public bool Adapters(byte[] records) =>
            ADL2_Adapter_AdapterInfo_Get(_context, records, records.Length) == 0;
        public bool Read(int index, byte[] sample) =>
            ADL2_New_QueryPMLogData_Get(_context, index, sample) == 0;
        public void Dispose()
        {
            nint context = _context;
            _context = 0;
            if (context != 0) ADL2_Main_Control_Destroy(context);
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, ExactSpelling = true)]
        private static extern int ADL2_Main_Control_Create(Allocate allocate, int connected, out nint context);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, ExactSpelling = true)]
        private static extern int ADL2_Adapter_NumberOfAdapters_Get(nint context, out int count);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, ExactSpelling = true)]
        private static extern int ADL2_Adapter_AdapterInfo_Get(nint context, [In, Out] byte[] adapters, int bytes);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, ExactSpelling = true)]
        private static extern int ADL2_New_QueryPMLogData_Get(nint context, int index, [In, Out] byte[] sample);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, ExactSpelling = true)]
        private static extern int ADL2_Main_Control_Destroy(nint context);
    }
}
