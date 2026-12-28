using Luma.Core.Hardware;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

internal sealed class OutputFactory(bool allowDirectMemory = true, bool allowLan = true) : IOutputFactory, IOutputPlanner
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
    private volatile UsbOwner _usbOwners;
    private volatile SteelOutput? _receiver;
    private bool _steelMouse;
    private bool _fusionBoard;
    private bool _addressable;
    private UsbOwner _extensions;
    private readonly LightingPort.ChromaScan _chroma = new();
    private (bool Fusion, bool Addressable, bool Steel, UsbLighting Extra, bool ReserveMsi)? _lastScan;

    internal sealed record EnvironmentState(bool Signal, bool OpenRgb, bool Lighting, bool IGame, bool IdleGroup)
    {
        public UsbOwner OtherUsb { get; init; }
        public bool OtherMemory { get; init; }
        public int SoleEnginePid { get; init; }
        public AuraPreset Aura { get; init; }
        public bool OpenRgbService { get; init; }
        public bool MysticLight { get; init; }
        public bool SteelSeries { get; init; }
        public bool Fusion { get; init; }
    }

    internal void ReserveAuraFor(int pid) => _reservedEngine = pid;
    internal bool RequestReceiverRefresh() => _receiver?.RequestReceiverRefresh() == true ||
        _sdk?.RequestReceiverRefresh() == true;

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
    private const string OpenRgbConflict = "OpenRGB 正在运行。请选择自动连接，或先退出它。";
    private static readonly OutputPlan OpenRgbPaused = OutputPlan.Paused(OpenRgbConflict,
        new(OutputStage.Conflict, OutputProblem.OpenRgb, RetrySeconds: 1));
    private static readonly OutputPlan SignalPaused = OutputPlan.Paused(SignalConflict,
        new(OutputStage.Routing, OutputProblem.SignalRgb, RetrySeconds: 1));
    private static bool SignalActive(RunningApps apps) =>
        apps.Signal || FindWindowW(null, "SignalRGB") != IntPtr.Zero;

    // A live, exclusive SDK session only needs a fresh conflict check. Querying
    // unrelated vendor services can stall behind the Windows service manager.
    internal static bool ExclusiveSdk(OutputKind kind, bool refresh, bool available, bool splitMemory, int reserved) =>
        !refresh && available && (kind == OutputKind.OpenRgb ||
            kind == OutputKind.Auto && !splitMemory && reserved == 0);

    public void ResetRetries() => _chroma.ResetRetries();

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
        if (settings.Output == OutputKind.Ene && !allowDirectMemory)
            return OutputPlan.None("当前版本不提供内存驱动直连。");
        if (settings.Output != OutputKind.Auto) return Manual(state, settings.Output, settings.PreserveMsiBoard == true);
        _ramPlan = !refresh && settings.OpenRgbMemoryOnly && _sdk is { OnlyMemory: true, IsAvailable: true };
        var keepBoard = !refresh && CanRetainAura(state, _sdk);
        if (state.OpenRgb && !_ramPlan && !keepBoard) return new([OutputKind.OpenRgb]);
        if (_inventory == null || refresh || Environment.TickCount64 >= _nextInventory)
        {
            _inventory = Inventory.Read();
            _nextInventory = Environment.TickCount64 + 60_000;
            _lastScan = null;
        }
        if (_lastScan != settings.UsbScan)
        {
            _fusionBoard = settings.DirectFusion && GigabyteHeaders.Product(_inventory.Board) != 0;
            _steelMouse = false;
            _extensions = UsbOwner.None;
            var requested = LightingPort.Requested(settings, _inventory.Board);
            if (settings.DirectSteelSeries || requested != UsbOwner.None)
            {
                try
                {
                    var paths = AuraHid.PresentPaths();
                    _steelMouse = settings.DirectSteelSeries && paths.Any(SteelOutput.Candidate);
                    if (requested != UsbOwner.None) _extensions = LightingPort.Present(paths, requested, _chroma);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
            _addressable = false;
            if (settings.DirectAddressable && !_inventory.Aura && !_fusionBoard)
            {
                try { _addressable = AuraHid.Enumerate(addressable: true).Any(d => d.Compatible || d.Error is 5 or 32); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
            var reserved = (_inventory.Aura ? UsbOwner.Aura : UsbOwner.None) |
                (_fusionBoard ? UsbOwner.Fusion : UsbOwner.None) | (_steelMouse ? UsbOwner.Steel : UsbOwner.None) |
                (_addressable ? UsbOwner.Addressable : UsbOwner.None) | _extensions;
            _windowsLights = LampOutput.HasDevices(reserved);
            _lastScan = settings.UsbScan;
        }
        var vendorLeds = _inventory.Adapters.Any(a => (a.Device & 65535) == 0x10DE && !a.IsColorful);
        return Automatic(state, _inventory.Aura, _inventory.Adapters.Any(a => a.IsColorful), _windowsLights,
            vendorLeds, _ramPlan, keepBoard,
            DirectMemoryEligible(allowDirectMemory, PawnBus.Elevated, _inventory.Memory, settings.DirectMemory) &&
            (settings.DirectMemory == true || HasNativeDriver(refresh)), _fusionBoard, _steelMouse, _addressable,
            _extensions, settings.PreserveMsiBoard == true, allowLan && settings.WledAddress != null)
            with { ChromaRevision = _chroma.Revision };
    }

    private long _nextDriver;
    private bool _installed;
    private bool HasNativeDriver(bool refresh)
    {
        if (refresh || Environment.TickCount64 >= _nextDriver)
        {
            _installed = NativeDriverAvailable();
            _nextDriver = Environment.TickCount64 + 60_000;
        }
        return _installed;
    }

    internal static bool NativeDriverAvailable() => PawnBus.Chipset() != MemoryChipset.Unknown &&
        Service("PawnIO") is ServiceState.Running or ServiceState.Stopped;

    internal static bool UseMemory(MemoryModule[] slots, bool? option) =>
        option != false && EneMemory.SupportedSlots(slots);

    internal static bool DirectMemoryEligible(bool allowed, bool elevated, MemoryModule[] slots, bool? option) =>
        allowed && elevated && UseMemory(slots, option);

    public void Activate(OutputPlan plan)
    {
        bool mixed = plan.Kinds.Contains(OutputKind.OpenRgb) && plan.Kinds.Length > 1;
        _sharingMemory = mixed && _ramPlan;
        _sharingAura = mixed && !_ramPlan && plan.Kinds.Contains(OutputKind.Aura);
        _usbOwners = plan.LampOwners;
    }

    internal static UsbOwner VendorReservations(EnvironmentState state, bool preserveMsi) =>
        (state.Lighting && !state.IdleGroup ? UsbOwner.Aura | UsbOwner.Addressable : UsbOwner.None) |
        state.OtherUsb | (state.MysticLight || preserveMsi ? UsbOwner.Mystic : UsbOwner.None) |
        (state.Fusion ? UsbOwner.Fusion : UsbOwner.None) |
        (state.SteelSeries ? UsbOwner.Steel | UsbOwner.SteelExtra : UsbOwner.None);

    internal static OutputPlan Manual(EnvironmentState state, OutputKind kind, bool preserveMsi)
    {
        // Auto is the only mode that can negotiate split ownership with a live SDK.
        if (state.OpenRgb && kind != OutputKind.OpenRgb) return OpenRgbPaused;
        if (kind == OutputKind.Windows)
            return new([kind]) { LampFilter = VendorReservations(state, preserveMsi) };
        return Available(state, [kind]);
    }

    internal static OutputPlan Automatic(EnvironmentState state, bool board, bool gpu, bool lamps,
        bool nvidia = false, bool ramOnly = false, bool keepBoard = false, bool memory = false,
        bool fusion = false, bool steel = false, bool addressable = false, UsbOwner extensions = UsbOwner.None,
        bool preserveMsi = false, bool wled = false)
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
            return Available(state, sdk);
        }
        var targets = new List<OutputKind>();
        if (state.Lighting && !state.IdleGroup) targets.Add(OutputKind.AuraSdk);
        else if (board) targets.Add(OutputKind.Aura);
        else if (fusion) targets.Add(OutputKind.Fusion);
        else
        {
            // The standalone ASUS controller has its own USB collection, even on an MSI board.
            if (!preserveMsi && (extensions & UsbOwner.Mystic) != 0) targets.Add(OutputKind.Mystic);
            if (addressable) targets.Add(OutputKind.AuraAddressable);
        }
        if (gpu) targets.Add(OutputKind.Colorful);
        if (nvidia && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.Nvidia);
        if (lamps && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.Windows);
        if (memory && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.Ene);
        bool extra = (extensions & UsbOwner.SteelExtra) != 0;
        if ((steel || extra) && !targets.Contains(OutputKind.AuraSdk)) targets.Add(OutputKind.SteelSeries);
        if (extensions != UsbOwner.None && !targets.Contains(OutputKind.AuraSdk))
            foreach (var entry in LightingPort.Independent)
                if ((extensions & entry.Kind.ClaimedBy()) != 0) targets.Add(entry.Kind);
        if (wled) targets.Add(OutputKind.Wled);
        if (targets.Count == 0)
            return OutputPlan.None("系统暂未提供可用灯区。可以连接本机 OpenRGB SDK，或在下方查看硬件详情。");
        var reserved = VendorReservations(state, preserveMsi);
        foreach (var target in targets)
        {
            if (target != OutputKind.SteelSeries) reserved |= target.ClaimedBy();
            else
            {
                if (steel) reserved |= UsbOwner.Steel;
                if (extra) reserved |= UsbOwner.SteelExtra;
            }
        }
        // Compute LampArray exclusions before removing direct writers. A
        // device ceded to another application cannot be reclaimed via Windows.
        return Available(state, targets, reserved);
    }

    private static OutputPlan Available(EnvironmentState state, List<OutputKind> targets, UsbOwner? reserved = null)
    {
        List<(OutputKind Kind, DeviceBusyException Busy)>? conflicts = null;
        for (int i = 0; i < targets.Count;)
        {
            var kind = targets[i];
            if (VendorConflict(kind, state) is not { } busy) { i++; continue; }
            targets.RemoveAt(i);
            (conflicts ??= []).Add((kind, busy));
        }
        if (conflicts == null) return new(targets.ToArray()) { LampFilter = reserved };
        int retry = targets.Count == 0 ? 1 : 3;
        var blocked = conflicts.Select(c => new SourceStatus(c.Kind, ConnectionState.Paused, c.Busy.Message,
            Fault: OutputFault.From(c.Busy, OutputStage.Conflict, retry))).ToArray();
        if (targets.Count == 0)
        {
            var first = blocked[0];
            var idle = new DeviceReport(ConnectionState.Paused, first.Message, [])
                { Fault = first.Fault, Sources = blocked };
            return new([], idle) { LampFilter = reserved };
        }
        return new(targets.ToArray()) { LampFilter = reserved, Blocked = blocked };
    }

    public string? Conflict(OutputKind kind) => FindConflict(kind)?.Message;
    public bool WaitForInventory(OutputKind kind, OutputStage stage, Exception error) =>
        _chroma.WaitForInventory(kind, stage, error);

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
            return new(OpenRgbConflict, OutputProblem.OpenRgb);
        if (kind == OutputKind.Ene && AuraSdkOutput.InUse)
            return new("其他灯控正在使用内存，请先退出对应软件。", OutputProblem.MemoryConflict);
        if (kind is (OutputKind.Aura or OutputKind.AuraAddressable) && AuraSdkOutput.InUse)
            return new("正在等待 Aura SDK 释放主板灯光。", OutputProblem.Aura);
        return VendorConflict(kind, state);
    }

    // The planner and worker must agree. Waiting for the worker's cached
    // check alone would leave its animation queue live after a known conflict.
    private static DeviceBusyException? VendorConflict(OutputKind kind, EnvironmentState state)
    {
        if (kind == OutputKind.Colorful && state.IGame)
            return new("iGame Center 正在运行。退出后会自动恢复显卡灯光。", OutputProblem.IGame);
        if (kind == OutputKind.Fusion && state.Fusion)
            return new("技嘉灯控正在运行，请先退出 RGB Fusion 或 GCC。", OutputProblem.Fusion);
        if (ExtensionConflict(kind, state) is { } conflict) return conflict;
        if (kind == OutputKind.SteelSeries && state.SteelSeries)
            return new("请先退出 SteelSeries GG 和 Engine。", OutputProblem.SteelSeries);
        if (kind == OutputKind.Ene && MemoryConflict(state, false))
            return new("其他灯控正在使用内存，请先退出对应软件。", OutputProblem.MemoryConflict);
        if (kind is (OutputKind.Aura or OutputKind.AuraAddressable) && state.Lighting && !state.IdleGroup)
            return new("华硕灯效服务运行中。请选择自动连接或 ASUS Aura SDK。", OutputProblem.Aura);
        return null;
    }

    internal static DeviceBusyException? ExtensionConflict(OutputKind kind, EnvironmentState state)
    {
        if (kind == OutputKind.Mystic && state.MysticLight)
            return new("微星正在控制主板，请先退出 Mystic Light。");
        if (kind is OutputKind.Nzxt or OutputKind.Kraken && (state.OtherUsb & kind.ClaimedBy()) != 0)
            return new("NZXT 控制器正忙，请先退出 CAM 和 liquidctl。");
        if (kind == OutputKind.Polychrome && (state.OtherUsb & UsbOwner.Polychrome) != 0)
            return new("华擎正在控制灯光，请先退出 Polychrome。");
        if (kind == OutputKind.Corsair && (state.OtherUsb & UsbOwner.Corsair) != 0)
            return new("海盗船控制器正忙，请先退出 iCUE 和 liquidctl。");
        if (kind == OutputKind.Chroma && (state.OtherUsb & UsbOwner.Chroma) != 0)
            return new("雷蛇灯控正忙，请先退出 Synapse 和 Chroma SDK。");
        if (kind == OutputKind.Logitech && (state.OtherUsb & UsbOwner.Logitech) != 0)
            return new("罗技灯控正忙，请先退出 G HUB、LGS 和 Options+。");
        if (kind == OutputKind.UniHub && (state.OtherUsb & UsbOwner.UniHub) != 0)
            return new("联力灯控正忙，请先退出 L-Connect。");
        if (kind == OutputKind.Wooting && (state.OtherUsb & UsbOwner.Wooting) != 0)
            return new("Wooting 灯控正忙，请先退出 Wootility。");
        if (kind == OutputKind.Keychron && (state.OtherUsb & UsbOwner.Keychron) != 0)
            return new("请先退出 Keychron Launcher、VIA 和 Vial。");
        return null;
    }

    internal static bool MemoryConflict(EnvironmentState state, bool auraInUse) =>
        state.Signal || state.OpenRgb || state.MysticLight || state.Fusion || state.OtherMemory ||
        (state.Lighting && !state.IdleGroup) || auraInUse;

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
                MysticLight = apps.MysticLight, SteelSeries = apps.SteelSeries, Fusion = apps.Fusion,
                OtherUsb = apps.OtherUsb, OtherMemory = apps.OtherMemory };
    }

    internal readonly record struct RunningApps(bool Signal, bool OpenRgb, bool Lighting, bool IGame, bool Trcc)
    {
        internal UsbOwner OtherUsb { get; init; }
        internal bool OtherMemory { get; init; }
        internal int SoleEnginePid { get; init; }
        internal bool MysticLight { get; init; }
        internal bool SteelSeries { get; init; }
        internal bool Fusion { get; init; }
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

    // PawnIO is a demand-start kernel driver. Start only the installed driver,
    // never an installer, RGB service or a program named in user settings.
    internal static void EnsurePawnDriver()
    {
        var state = Service("PawnIO");
        if (state == ServiceState.Running) return;
        if (state == ServiceState.Absent)
            throw new OutputIOException(OutputProblem.DriverMissing, "请在「硬件扩展」安装 PawnIO 驱动。");
        if (state == ServiceState.Stopped && PawnBus.Elevated)
        {
            using var manager = OpenSCManagerW(null, null, 1);
            if (!manager.IsInvalid)
            {
                using var driver = OpenServiceW(manager, "PawnIO", 0x14);
                if (!driver.IsInvalid && QueryServiceStatus(driver, out var status) && status.Type == 1 &&
                    (status.State == 4 || status.State == 1 && StartServiceW(driver, 0, 0))) return;
            }
        }
        throw new OutputIOException(OutputProblem.DriverStopped, "PawnIO 驱动未就绪，请检查安装状态。");
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool StartServiceW(ServiceHandle service, uint count, nint arguments);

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
            preserveMsiBoard: settings.ReserveMsiForSdk == true).ConfigureAwait(false);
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
        OutputKind.Aura or OutputKind.AuraAddressable => await AuraOutput.ConnectAsync(settings, cancellation).ConfigureAwait(false),
        OutputKind.Colorful => ColorfulOutput.Connect(cancellation),
        OutputKind.Nvidia => NvidiaOutput.Connect(cancellation),
        OutputKind.AuraSdk => await AuraSdkOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.OpenRgb => await ConnectSdk(settings, cancellation).ConfigureAwait(false),
        OutputKind.Ene when allowDirectMemory => ConnectMemory(cancellation),
        OutputKind.Fusion => FusionOutput.Connect(cancellation),
        OutputKind.Mystic when settings.MysticEnabled => MysticOutput.Connect(cancellation),
        OutputKind.Nzxt when (settings.DirectUsb & UsbLighting.Nzxt) != 0 =>
            await NzxtOutput.ConnectAsync(UsbOwner.Nzxt, cancellation).ConfigureAwait(false),
        OutputKind.Kraken when (settings.DirectUsb & UsbLighting.Kraken) != 0 =>
            await NzxtOutput.ConnectAsync(UsbOwner.Kraken, cancellation).ConfigureAwait(false),
        OutputKind.Wled when allowLan && settings.WledAddress != null =>
            await WledOutput.ConnectAsync(settings.WledAddress, cancellation).ConfigureAwait(false),
        OutputKind.Polychrome when (settings.DirectUsb & UsbLighting.Polychrome) != 0 =>
            await PolychromeOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.Corsair when (settings.DirectUsb & UsbLighting.Corsair) != 0 =>
            await CorsairOutput.ConnectAsync(settings.CorsairLeds, cancellation).ConfigureAwait(false),
        OutputKind.Chroma when (settings.DirectUsb & UsbLighting.Chroma) != 0 =>
            await ChromaOutput.ConnectAsync(cancellation, _chroma).ConfigureAwait(false),
        OutputKind.Logitech when (settings.DirectUsb & UsbLighting.Logitech) != 0 =>
            await LogitechOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.UniHub when (settings.DirectUsb & UsbLighting.UniHub) != 0 =>
            UniHubOutput.Connect(settings.UniFans, cancellation),
        OutputKind.Wooting when (settings.DirectUsb & UsbLighting.Wooting) != 0 =>
            await WootingOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.Keychron when (settings.DirectUsb & UsbLighting.Keychron) != 0 =>
            await KeychronOutput.ConnectAsync(cancellation).ConfigureAwait(false),
        OutputKind.SteelSeries => _receiver = SteelOutput.Connect(settings, cancellation),
        OutputKind.Windows => LampOutput.Connect(cancellation, _usbOwners),
        _ => throw new ArgumentOutOfRangeException(nameof(settings))
    };

    private ILightOutput ConnectMemory(CancellationToken token)
    {
        var modules = Inventory.Modules();
        if (MemoryConflict(ReadEnvironment(true), AuraSdkOutput.InUse))
            throw new DeviceBusyException("请先退出其他内存灯控。", OutputProblem.MemoryConflict);
        return PawnBus.Connect(modules, token);
    }
}
