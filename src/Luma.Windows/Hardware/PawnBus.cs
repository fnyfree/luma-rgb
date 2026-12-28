using Luma.Core.Hardware;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;

namespace Luma.Windows.Hardware;

internal enum MemoryChipset { Unknown, Amd, Intel }
internal enum PawnLibrary { Missing, Unreadable, Different, Verified }

// No third-party executable, socket, permanent helper, writable plugin folder
// or new kernel component. Use the x64 library from the signed PawnIO setup.
internal sealed partial class PawnBus : IEneBus
{
    private const string LockName = @"Global\Access_SMBUS.HTP.Method";
    private readonly MemoryChipset _host;
    private readonly Mutex _mutex;
    private nint _executor;
    private bool _held;
    private readonly PawnWait _wait = new(timeBeginPeriod, timeEndPeriod);
    public IEneTiming Timing => _wait;
    [DllImport("winmm.dll", ExactSpelling = true)] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll", ExactSpelling = true)] private static extern uint timeEndPeriod(uint period);
    private readonly ulong[] _input = new ulong[9], _result = new ulong[5];
    public string Name => _host == MemoryChipset.Amd ? "PawnIO · PIIX4" : "PawnIO · i801";

    internal static bool Elevated { get; } = IsElevated();

    private static bool IsElevated()
    {
        try
        {
            using var token = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(token).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }

    internal static MemoryChipset Chipset()
    {
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "VendorIdentifier", "") switch
            {
                "AuthenticAMD" => MemoryChipset.Amd,
                "GenuineIntel" => MemoryChipset.Intel,
                _ => MemoryChipset.Unknown
            };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { return MemoryChipset.Unknown; }
    }

    internal static bool IsController(MemoryChipset chipset, ulong name, ulong pci) => chipset switch
    {
        MemoryChipset.Amd => name == 0x3458494950 && (uint)pci == 0x790B1022,
        MemoryChipset.Intel => name == 0x31303869 && (ushort)pci == 0x8086 &&
            (ushort)(pci >> 16) is not (0 or 0xffff),
        _ => false
    };

    internal static byte[] Module(MemoryChipset chipset)
    {
        string file = chipset switch
        {
            MemoryChipset.Amd => "SmbusPIIX4.bin",
            MemoryChipset.Intel => "SmbusI801.bin",
            _ => throw Unsupported()
        };
        return ReadPinnedModule(file);
    }

    private static byte[] ReadPinnedModule(string file)
    {
        var expected = ComponentStore.Native.Modules.Single(f => f.Path == file);
        using var stream = typeof(PawnBus).Assembly.GetManifestResourceStream("Luma.PawnIO." + file);
        if (stream == null || stream.Length != expected.Size) throw BadModule();
        var bytes = new byte[expected.Size];
        stream.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected.Hash, StringComparison.Ordinal))
            throw BadModule();
        return bytes;
    }

    private static OutputIOException Unsupported() =>
        new(OutputProblem.MemoryUnsupported, "此平台没有可用的内存灯控接口。");
    private static OutputIOException BadModule() =>
        new(OutputProblem.MemoryModule, "无法验证或加载内置的 PawnIO 总线模块。");
    private static OutputIOException Access() =>
        new(OutputProblem.MemoryAccess, "请在「设置」中选择「以管理员身份重启」以控制内存。");
    private static OutputIOException Driver() =>
        new(OutputProblem.DriverVersion, "未匹配到 PawnIO 2.2.0 x64 组件，请在硬件扩展中检查驱动。");

    internal static ILightOutput Connect(MemoryModule[] memory, CancellationToken token)
    {
        if (!Environment.Is64BitProcess || !EneMemory.SupportedSlots(memory)) throw Unsupported();
        var chipset = Chipset();
        if (chipset == MemoryChipset.Unknown) throw Unsupported();
        token.ThrowIfCancellationRequested();
        if (!Elevated) throw Access();
        OutputFactory.EnsurePawnDriver();
        var driver = new PawnBus(chipset);
        try
        {
            driver.Initialize(token);
            return EneMemory.Connect(driver, memory.Length, token, EneMemory.CanGroup(memory));
        }
        catch { driver.Dispose(); throw; }
    }

    private PawnBus(MemoryChipset host)
    {
        _host = host;
        _mutex = new(false, LockName);
    }

    private void Initialize(CancellationToken token)
    {
        var image = Module(_host);
        token.ThrowIfCancellationRequested();
        var library = Api;
        var status = library.Open(out _executor);
        if (status == unchecked((int)0x80070005)) throw Access();
        if (status != 0 || _executor == 0) throw Driver();
        Acquire(token);
        try
        {
            if (library.Load(_executor, image, (nuint)image.Length) != 0) throw BadModule();
            if (!Execute("ioctl_identity", 0, 3) || !IsController(_host, _result[0], _result[2]))
                throw Unsupported();
            _input[0] = PawnWait.Mode;
            if (!Execute("ioctl_set_sleep_mode", 1, 0)) throw BadModule();
        }
        finally { Leave(); }
    }

    private void Acquire(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { _held = _mutex.WaitOne(200); }
        catch (AbandonedMutexException) { _held = true; }
        if (!_held) throw new DeviceBusyException("内存总线正忙，稍后重试。", OutputProblem.MemoryConflict);
    }

    public void Enter(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_executor == 0, this);
        Acquire(token);
        try
        {
            token.ThrowIfCancellationRequested();
            // Query only. The primary bus must already be selected. Do not
            // switch a port under an unrelated application or touch bus timing.
            if (_host == MemoryChipset.Amd)
            {
                _input[0] = ulong.MaxValue;
                if (!Execute("ioctl_piix4_port_sel", 1, 1) || _result[0] != 0)
                    throw new DeviceBusyException("内存主总线暂不可用。", OutputProblem.MemoryConflict);
            }
            _wait.Begin();
        }
        catch { Leave(); throw; }
    }

    public void Leave()
    {
        if (!_held) return;
        _held = false;
        try { _wait.End(); }
        finally { _mutex.ReleaseMutex(); }
    }

    private bool Execute(string operation, nuint inputCount, nuint outputCount)
    {
        if (!_held || _executor == 0) throw new InvalidOperationException();
        return Api.Execute(_executor, operation, _input, inputCount, _result, outputCount,
            out var returned) == 0 && returned == outputCount;
    }

    public bool TryTransfer(EneTransfer operation, out byte value)
    {
        operation.Pack(_input);
        _wait.Transfer();
        bool ok = Execute("ioctl_smbus_xfer", 9, 5);
        value = ok && operation.IsRead ? (byte)_result[0] : (byte)0;
        return ok;
    }

    public void Dispose()
    {
        Leave();
        var executor = Interlocked.Exchange(ref _executor, 0);
        if (executor != 0) Api.Close(executor);
        _mutex.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int OpenExecutor(out nint executor);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int LoadModule(nint executor, [In] byte[] bytes, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate int ExecuteFunction(nint executor, string operation, [In] ulong[] input, nuint inputCount,
        [Out] ulong[] output, nuint outputCount, out nuint returned);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CloseExecutor(nint executor);

    private sealed record Library(OpenExecutor Open, LoadModule Load, ExecuteFunction Execute, CloseExecutor Close);
    // Keep the small verified API loaded for the life of the tray. Never search
    // PATH, an application directory or a path supplied by configuration.
    // Cache successes only. A missing file must be recoverable after the
    // user runs the official installer and requests a fresh device scan.
    private static Library? _api;
    private static object? _gate;
    private static Library Api => LazyInitializer.EnsureInitialized(ref _api, ref _gate, OpenLibrary);

    private static string LibraryPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Path.IsPathFullyQualified(root) ? Path.Combine(root, "PawnIO", "PawnIOLib.dll") : "";
    }

    // The diagnostics and the loader verify the same file. Only the loader
    // can call NativeLibrary.Load, with its fixed path and the file pinned.
    private static FileStream Pin(string file, ComponentFile expected)
    {
        if (!Path.IsPathFullyQualified(file) || (File.GetAttributes(Path.GetDirectoryName(file)!) &
                FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException();
        var pinned = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (pinned.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(pinned)).Equals(expected.Hash,
                StringComparison.Ordinal)) throw new InvalidDataException();
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    internal static PawnLibrary InspectLibrary() => InspectLibrary(LibraryPath(), ComponentStore.Native.Library);

    internal static PawnLibrary InspectLibrary(string file, ComponentFile expected)
    {
        try
        {
            using var pinned = Pin(file, expected);
            return PawnLibrary.Verified;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return PawnLibrary.Missing; }
        catch (InvalidDataException) { return PawnLibrary.Different; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or System.Security.SecurityException) { return PawnLibrary.Unreadable; }
    }

    private static Library OpenLibrary()
    {
        var file = LibraryPath();
        try
        {
            using var pinned = Pin(file, ComponentStore.Native.Library);
            nint handle = NativeLibrary.Load(file, typeof(PawnBus).Assembly, DllImportSearchPath.System32);
            T Symbol<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
            try
            {
                return new(Symbol<OpenExecutor>("pawnio_open"), Symbol<LoadModule>("pawnio_load"),
                    Symbol<ExecuteFunction>("pawnio_execute"), Symbol<CloseExecutor>("pawnio_close"));
            }
            catch { NativeLibrary.Free(handle); throw; }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or System.Security.SecurityException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException) { throw Driver(); }
    }
}
