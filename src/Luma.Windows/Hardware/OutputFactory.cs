using Luma.Core.Hardware;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal sealed class OutputFactory : IOutputFactory, IOutputPlanner
{
    private readonly object _gate = new();
    private EnvironmentState? _state;
    private long _nextRead;
    private long _nextInventory;
    private Inventory? _inventory;
    private bool _windowsLights;
    private volatile OpenRgbOutput? _sdk;
    private volatile bool _sharingMemory;
    private volatile bool _sharingAura;
    private volatile int _reservedEngine;
    private bool _ramPlan;
    private volatile bool _omitAura;

    internal sealed record EnvironmentState(bool Signal, bool OpenRgb, bool Lighting, bool IGame, bool IdleGroup)
    {
        public int SoleEnginePid { get; init; }
        public AuraPreset Aura { get; init; }
        public bool OpenRgbService { get; init; }
        public bool MysticLight { get; init; }
        public bool SteelSeries { get; init; }
    }

    internal void ReserveAuraFor(int pid) => _reservedEngine = pid;
    internal bool RequestReceiverRefresh() => _sdk?.RequestReceiverRefresh() == true;

    internal static bool CanRetainAura(EnvironmentState state, int reserved, bool verified) =>
        reserved > 0 && state.SoleEnginePid == reserved && state.OpenRgb && !state.Signal &&
        (!state.Lighting || state.IdleGroup) && verified;

    private bool CanRetainAura(EnvironmentState state, OpenRgbOutput? sdk) => CanRetainAura(state,
        _reservedEngine, sdk is { ExcludesMotherboards: true, IsAvailable: true });

#if LUMA_COMPACT
    public static bool Compact => true;
#else
    public static bool Compact => false;
#endif
    private const string SignalConflict = "SignalRGB 正在运行。完全退出后会自动恢复当前灯效。";
    private static readonly OutputPlan SignalPaused = OutputPlan.Paused(SignalConflict,
        new(OutputStage.Routing, OutputProblem.SignalRgb, RetrySeconds: 1));
    private static bool SignalActive(RunningApps apps) =>
        apps.Signal || FindWindowW(null, "SignalRGB") != IntPtr.Zero;

    // A live, exclusive SDK session only needs a fresh conflict check. Querying
    // unrelated vendor services can stall behind the Windows service manager.
    internal static bool ExclusiveSdk(OutputKind kind, bool refresh, bool available, bool splitMemory, int reserved) =>
        !refresh && available && (kind == OutputKind.OpenRgb ||
            kind == OutputKind.Auto && !splitMemory && reserved == 0);

    public OutputPlan Plan(Preferences settings, bool refresh)
    {
        if (settings.Output == OutputKind.Preview) return OutputPlan.Preview;
        var sdk = _sdk;
        if (ExclusiveSdk(settings.Output, refresh, sdk is { IsAvailable: true },
                settings.OpenRgbMemoryOnly && sdk is { OnlyMemory: true }, _reservedEngine))
        {
            var apps = Controllers(true);
            if (apps.OpenRgb)
            {
                _ramPlan = false;
                return SignalActive(apps) ? SignalPaused : new([OutputKind.OpenRgb]);
            }
        }
        var state = ReadEnvironment(refresh);
        if (state.Signal) return SignalPaused;
        if (settings.Output != OutputKind.Auto) return new([settings.Output]);
        _ramPlan = !refresh && settings.OpenRgbMemoryOnly && _sdk is { OnlyMemory: true, IsAvailable: true };
        var keepBoard = !refresh && CanRetainAura(state, _sdk);
        if (state.OpenRgb && !_ramPlan && !keepBoard) return new([OutputKind.OpenRgb]);
        if (_inventory == null || refresh || Environment.TickCount64 >= _nextInventory)
        {
            _inventory = Inventory.Read();
            _nextInventory = Environment.TickCount64 + 60_000;
            _windowsLights = LampOutput.HasDevices(_inventory.Aura);
        }
        var vendorLeds = _inventory.Adapters.Any(a => (a.Device & 65535) == 0x10DE && !a.IsColorful);
        return Automatic(state, _inventory.Aura, _inventory.Adapters.Any(a => a.IsColorful), _windowsLights,
            vendorLeds, _ramPlan, keepBoard);
    }

    public void Activate(OutputPlan plan)
    {
        bool mixed = plan.Kinds.Contains(OutputKind.OpenRgb) && plan.Kinds.Length > 1;
        _sharingMemory = mixed && _ramPlan;
        _sharingAura = mixed && !_ramPlan && plan.Kinds.Contains(OutputKind.Aura);
        _omitAura = plan.Kinds.Contains(OutputKind.Aura);
    }

    internal static OutputPlan Automatic(EnvironmentState state, bool board, bool gpu, bool lamps,
        bool nvidia = false, bool ramOnly = false, bool keepBoard = false)
    {
        if (state.Signal) return SignalPaused;
        // An external session can only share if it reports RAM and nothing else.
        // A pinned companion can explicitly omit USB motherboards. Never share its GPU,
        // the vendor COM service or Windows LampArray through this exception.
        if (state.OpenRgb)
        {
            var sdk = new List<OutputKind> { OutputKind.OpenRgb };
            if ((ramOnly || keepBoard) && board && (!state.Lighting || state.IdleGroup)) sdk.Add(OutputKind.Aura);
            if (ramOnly)
            {
                if (gpu) sdk.Add(OutputKind.Colorful);
                if (nvidia) sdk.Add(OutputKind.Nvidia);
            }
            return new(sdk.ToArray());
        }
        var targets = new List<OutputKind>();
        if (state.Lighting && !state.IdleGroup) targets.Add(OutputKind.AuraSdk);
        else if (board) targets.Add(OutputKind.Aura);
        if (gpu) targets.Add(OutputKind.Colorful);
        if (nvidia && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.Nvidia);
        if (lamps && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.Windows);
        return targets.Count > 0 ? new(targets.ToArray()) :
            OutputPlan.None("系统暂未提供可用灯区。可以连接本机 OpenRGB SDK，或在下方查看硬件详情。");
    }

    public string? Conflict(OutputKind kind) => FindConflict(kind)?.Message;
    public void CheckConflict(OutputKind kind)
    {
        if (FindConflict(kind) is { } conflict) throw conflict;
    }

    private DeviceBusyException? FindConflict(OutputKind kind)
    {
        if (kind == OutputKind.Preview) return null;
        if (kind == OutputKind.OpenRgb) return SignalActive(Controllers(true)) ? new(SignalConflict, OutputProblem.SignalRgb) : null;
        var state = ReadEnvironment(false);
        if (state.Signal) return new(SignalConflict, OutputProblem.SignalRgb);
        if (state.OpenRgb &&
            !(_sharingAura && kind == OutputKind.Aura && CanRetainAura(state, _sdk)) &&
            !(_sharingMemory && kind is (OutputKind.Aura or OutputKind.Colorful or OutputKind.Nvidia) &&
                _sdk is { OnlyMemory: true, IsAvailable: true }))
            return new("OpenRGB 正在运行。请选择自动连接，或先退出它。", OutputProblem.OpenRgb);
        if (kind == OutputKind.Colorful && state.IGame)
            return new("iGame Center 正在运行。退出后会自动恢复显卡灯光。", OutputProblem.IGame);
        if (kind == OutputKind.Aura && AuraSdkOutput.InUse)
            return new("正在等待 Aura SDK 释放主板灯光。", OutputProblem.Aura);
        if (kind == OutputKind.Aura && state.Lighting && !state.IdleGroup)
            return new("华硕灯效服务运行中。请选择自动连接或 ASUS Aura SDK。", OutputProblem.Aura);
        return null;
    }

    private EnvironmentState ReadEnvironment(bool force)
    {
        lock (_gate)
        {
            if (!force && _state != null && Environment.TickCount64 < _nextRead) return _state;
            _state = Inspect();
            _nextRead = Environment.TickCount64 + 900;
            return _state;
        }
    }

    internal static EnvironmentState Inspect()
    {
        var apps = Controllers(true);
        // Window titles are an RGB fallback only. The LCD watchdog shares the process
        // snapshot but has no reason to enumerate desktop windows or talk to services.
        bool signal = SignalActive(apps);
        using var manager = OpenSCManagerW(null, null, 1);
        bool Running(string name)
        {
            if (manager.IsInvalid) return false;
            using var service = OpenServiceW(manager, name, 4);
            return !service.IsInvalid && QueryServiceStatus(service, out var status) && status.State is 2 or 4;
        }
        bool lighting = apps.Lighting || Running("LightingService");
        bool service = Running("OpenRGB") || Running("OpenRGBService");
        bool openRgb = apps.OpenRgb || service || FindWindowW(null, "OpenRGB") != IntPtr.Zero;
        var profile = lighting ? AuraProfile.Read() : default;
        return new(signal, openRgb, lighting,
            apps.IGame || Running("iGameCenterService"), profile.GroupDisabled)
            { SoleEnginePid = service ? 0 : apps.SoleEnginePid, Aura = profile.Preset, OpenRgbService = service,
                MysticLight = apps.MysticLight, SteelSeries = apps.SteelSeries };
    }

    internal readonly record struct RunningApps(bool Signal, bool OpenRgb, bool Lighting, bool IGame, bool Trcc)
    {
        internal int SoleEnginePid { get; init; }
        internal bool MysticLight { get; init; }
        internal bool SteelSeries { get; init; }
    }
    private static readonly Lock ProcessGate = new();
    private static RunningApps _controllers;
    private static long _nextSnapshot;

    // Both the display and RGB workers need the same information. Recheck before a
    // new connection, share recent snapshots for the background watchdog.
    internal static RunningApps Controllers(bool force = false)
    {
        lock (ProcessGate)
        {
            if (!force && Environment.TickCount64 < _nextSnapshot) return _controllers;
            _controllers = ReadProcesses();
            _nextSnapshot = Environment.TickCount64 + 600;
            return _controllers;
        }
    }

    private static RunningApps ReadProcesses()
    {
        if (ControllerSnapshot.TryRead(out var existing)) return existing;
        return ReadLegacyProcesses();
    }

    internal static RunningApps ReadLegacyProcesses()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry))
            throw new DeviceBusyException("无法检查灯控软件是否有冲突，已暂停输出。", OutputProblem.DetectFailed);
        var matches = new ControllerSnapshot.Matches();
        do
        {
            ReadOnlySpan<char> file = MemoryMarshal.Cast<ushort, char>(entry.File[..]);
            int end = file.IndexOf('\0');
            matches.Add(end >= 0 ? file[..end] : file, (int)entry.Id);
        } while (Process32NextW(snapshot, ref entry));
        if (Marshal.GetLastWin32Error() != 18) // ERROR_NO_MORE_FILES
            throw new DeviceBusyException("未能完成灯控冲突检查，已暂停输出。", OutputProblem.DetectFailed);
        return matches.Apps;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint Type, State, Accepted, ExitCode, ServiceCode, Checkpoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll")]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint service);

    internal static ServiceState EngineService()
    {
        var service = Service("OpenRGB");
        return service == ServiceState.Absent ? Service("OpenRGBService") : service;
    }

    internal static ServiceState Service(string name)
    {
        using var manager = OpenSCManagerW(null, null, 1);
        if (manager.IsInvalid) return ServiceState.Unknown;
        using var service = OpenServiceW(manager, name, 4);
        if (service.IsInvalid) return Marshal.GetLastWin32Error() == 1060 ? ServiceState.Absent : ServiceState.Unknown;
        return !QueryServiceStatus(service, out var status) ? ServiceState.Unknown : status.State switch
        {
            4 => ServiceState.Running, 1 => ServiceState.Stopped, _ => ServiceState.Changing
        };
    }

    internal enum ServiceState { Absent, Running, Stopped, Changing, Unknown }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        public FileName File;
    }

    [InlineArray(260)]
    private struct FileName { private ushort _first; }

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? className, string title);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(SafeFileHandle handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle handle, ref ProcessEntry entry);

    private async Task<OpenRgbOutput> ConnectSdk(Preferences settings, CancellationToken token)
    {
        int port = settings.SdkPort;
        var session = await OpenRgbOutput.ConnectAsync(port, token, localBoard: Inventory.BoardProduct(),
            preserveMsiBoard: settings.PreserveMsiBoard == true).ConfigureAwait(false);
        try
        {
            int reserved = _reservedEngine;
            if (reserved != 0 && !OwnedEngine.OwnsListener(reserved, port))
                throw new DeviceBusyException("正在等待本次扩展引擎提供本机接口。", OutputProblem.SdkHandover);
            // A re-scan may have exposed the same GPU or motherboard. Wait for the
            // router to release the direct connections before the first mixed frame.
            if ((_sharingMemory && !session.OnlyMemory) || (_sharingAura && !CanRetainAura(ReadEnvironment(true), session)))
                throw new DeviceBusyException("OpenRGB 新增了其他设备，正在切换为统一控制。", OutputProblem.SdkHandover);
            _sdk = session;
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) => settings.Output switch
    {
        OutputKind.Aura => await AuraOutput.ConnectAsync(settings, cancellation).ConfigureAwait(false),
        OutputKind.Colorful => ColorfulOutput.Connect(cancellation),
        OutputKind.Nvidia => NvidiaOutput.Connect(cancellation),
        OutputKind.AuraSdk => await AuraSdkOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.OpenRgb => await ConnectSdk(settings, cancellation).ConfigureAwait(false),
        OutputKind.Windows => LampOutput.Connect(cancellation, _omitAura),
        _ => throw new ArgumentOutOfRangeException(nameof(settings))
    };
}
