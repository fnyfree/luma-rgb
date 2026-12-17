using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Luma.Windows.Hardware;

// Only the pinned, headless, non-elevated companion belongs to this job. Never attach to,
// stop, reconfigure or terminate a pre-existing OpenRGB instance or Windows service.
internal sealed class OwnedEngine : IDisposable
{
    private readonly SafeFileHandle _job;
    private readonly Process _child;
    private readonly IDisposable _files;
    private readonly DirectoryInfo _session;
    public bool Exited => _child.HasExited;
    internal bool PreservingMsi { get; private init; }
    internal int Id => _child.Id;
    public int ExitCode => _child.ExitCode;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? buffer, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool sort, uint family, uint table, uint reserved);

    // The loopback port alone doesn't establish that the server is our child.
    // Check the PID on connect, never in the frame loop. Windows x64, IPv4,
    // TCP_TABLE_OWNER_PID_LISTENER with MIB_TCPROW_OWNER_PID (six DWORDs).
    internal static bool OwnsListener(int pid, int port)
    {
        if (pid < 1 || port is < 1024 or > 65535) return false;
        const int rowSize = 24;
        int size = 0;
        byte[]? buffer = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
            if (result == 122 && size is >= 4 and <= 4 * 1024 * 1024)
            {
                buffer = new byte[size];
                continue;
            }
            if (result != 0 || buffer == null || size < 4 || size > buffer.Length) return false;
            int count = BitConverter.ToInt32(buffer);
            if (count < 0 || count > (size - 4) / rowSize) return false;
            bool found = false;
            for (int i = 0, p = 4; i < count; i++, p += rowSize)
            {
                if ((buffer[p + 8] << 8 | buffer[p + 9]) != port) continue;
                uint address = BitConverter.ToUInt32(buffer, p + 4);
                if (address == 0) return false;
                if (address != 0x0100007f) continue;
                if (BitConverter.ToInt32(buffer, p + 20) != pid || found) return false;
                found = true;
            }
            return found;
        }
        return false;
    }

    private OwnedEngine(SafeFileHandle job, Process child, IDisposable files, DirectoryInfo session) =>
        (_job, _child, _files, _session) = (job, child, files, session);

    // OpenRGB release_1.1 MSIMotherboardControllerDetect.cpp. Names are exact
    // detector keys, not a ban on MSI GPUs, keyboards or other vendor products.
    private const string MysticModels =
        "1720 7B12 7B16 7B17 7B18 7B50 7B85 7B92 7B93 7C02 7C34 7C35 7C36 7C37 7C56 7C59 " +
        "7C60 7C67 7C71 7C73 7C75 7C76 7C77 7C79 7C80 7C81 7C82 7C83 7C84 7C86 7C87 7C90 " +
        "7C91 7C92 7C94 7C95 7C98 7D03 7D04 7D06 7D07 7D08 7D09 7D13 7D14 7D15 7D17 7D18 " +
        "7D19 7D20 7D25 7D27 7D28 7D29 7D30 7D31 7D32 7D33 7D36 7D37 7D38 7D40 7D41 7D42 " +
        "7D43 7D46 7D50 7D51 7D52 7D53 7D54 7D59 7D67 7D69 7D70 7D73 7D74 7D75 7D76 7D77 " +
        "7D78 7D86 7D88 7D89 7D90 7D91 7D93 7D96 7D97 7D98 7D99 7E01 7E03 7E06 7E07 7E09 " +
        "7E10 7E20 7E30 7E32 7E34 7E59 7E66 7E70 7E76 7E80 7E81 7E86 B926";

    // The optional engine is for locally attached lights. Do not inherit a user's
    // bridge list or probe household lights when scanning the PC. The keys match
    // the detector registrations in the pinned 1.1 release.
    internal static void PrepareProfile(string session, bool reserveAura = false, bool? preserveMsi = null)
    {
        var config = Directory.CreateDirectory(Path.Combine(session, "OpenRGB"));
        var disabled = new[]
        {
            "DDP", "E1.31", "ElgatoKeyLight", "Elgato Light Strip", "Espurna", "Govee",
            "KasaSmart", "LIFX", "Nanoleaf", "Philips Hue", "Philips Wiz", "Yeelight",
            "Debug Controllers"
        }.ToDictionary(name => name, _ => false);
        // The headless engine starts with a blank profile (zero-length ARGB headers).
        // For Auto only, leave the matching motherboard detector off in this private
        // profile so the existing, individually addressable USB outputs are retained.
        if (reserveAura) disabled.Add("ASUS Aura Motherboard", false);
        // 0DB0:0076 uses two detector names. SetupZones can push a zero-length
        // configuration during discovery, before any SDK client gets a chance
        // to skip this board. Only scan these ports on an explicit opt-in.
        if (preserveMsi != false)
        {
            disabled.Add("MSI Mystic Light Common", false);
            disabled.Add("MSI Mystic Light X870", false);
            if (preserveMsi == true)
                foreach (string model in MysticModels.Split(' '))
                    disabled.Add("MSI Mystic Light MS_" + model, false);
        }
        var settings = new
        {
            Server = new { all_controllers = false },
            Detectors = new { detectors = disabled }
        };
        using var file = new FileStream(Path.Combine(config.FullName, "OpenRGB.json"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        System.Text.Json.JsonSerializer.Serialize(file, settings);
    }

    internal static ProcessStartInfo Command(string directory, string profile, int port, bool noDetection)
    {
        if (port is < 1024 or > 65535) throw new InvalidDataException("扩展引擎的端口范围是 1024 到 65535。");
        string config = Path.Combine(profile, "OpenRGB");
        var command = new ProcessStartInfo(Path.Combine(directory, "OpenRGB.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory
        };
        foreach (var arg in new[] { "--config", config, "--server", "--server-host", "127.0.0.1",
            "--server-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--noautoconnect", "--loglevel", "1" })
            command.ArgumentList.Add(arg);
        if (noDetection) command.ArgumentList.Add("--nodetect");
        // Upstream reads APPDATA once before it parses --config. Isolate both lookups.
        command.Environment["APPDATA"] = profile;
        command.Environment["PATH"] = Environment.SystemDirectory;
        command.Environment.Remove("QT_PLUGIN_PATH");
        command.Environment.Remove("QT_QPA_PLATFORM_PLUGIN_PATH");
        command.Environment.Remove("QT_QPA_PLATFORM");
        return command;
    }

    internal static OwnedEngine Start(string directory, int port, CancellationToken token, bool noDetection = false,
        bool reserveAura = false, bool? preserveMsi = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new IOException("仅可在普通权限下启动临时兼容引擎。");
        token.ThrowIfCancellationRequested();
        var session = Directory.CreateTempSubdirectory("LumaEngine-");
        IDisposable? files = null;
        SafeFileHandle? job = null;
        Process? child = null;
        try
        {
            PrepareProfile(session.FullName, reserveAura, preserveMsi);
            var command = Command(directory, session.FullName, port, noDetection);
            files = ComponentStore.LockRuntime(directory, token);
            job = CreateJobObjectW(0, null);
            var info = new ExtendedLimit { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<ExtendedLimit>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            token.ThrowIfCancellationRequested();
            child = Process.Start(command) ?? throw new IOException("无法启动扩展引擎。");
            if (!AssignProcessToJobObject(job, child.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new(job, child, files, session) { PreservingMsi = preserveMsi == true };
        }
        catch
        {
            job?.Dispose();
            try
            {
                if (child is { HasExited: false }) { child.Kill(); child.WaitForExit(1500); }
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
            child?.Dispose();
            files?.Dispose();
            Cleanup(session);
            throw;
        }
    }

    private static void Cleanup(DirectoryInfo session)
    {
        // Only ephemeral engine-generated settings, never the user's own OpenRGB profile.
        try
        {
            if (!session.Exists || (session.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var config = new DirectoryInfo(Path.Combine(session.FullName, "OpenRGB"));
            if (config.Exists && (config.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                foreach (var item in config.EnumerateFiles())
                    if ((item.Attributes & FileAttributes.ReparsePoint) == 0) item.Delete();
                foreach (var dir in config.EnumerateDirectories())
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (dir.Name == "logs")
                        foreach (var item in dir.EnumerateFiles("*.log")) item.Delete();
                    if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete(false);
                }
                config.Delete(false);
            }
            session.Delete(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_job.IsClosed) return;
        _job.Dispose();
        try { _child.WaitForExit(1800); }
        finally
        {
            _child.Dispose();
            _files.Dispose();
            Cleanup(_session);
        }
    }

    // Luma ships for x64. The full structure size is required even though only the flags are set.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct ExtendedLimit { [FieldOffset(16)] public uint LimitFlags; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimit limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
