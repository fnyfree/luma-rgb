using System.Net;
using System.Net.Sockets;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

internal interface IHardwareEngine
{
    bool Busy { get; }
    bool Installing { get; }
    bool Running { get; }
    bool PreservingMsi { get; }
    string? Status { get; }
    ComponentStore Store { get; }
    Task StartAsync();
    Task StopAsync();
    Task InstallAsync(ComponentPackage package);
    void Cancel();
}

/// <summary>Single UI-thread owner. The device router, profile store and companion all have independent lifetimes.</summary>
internal sealed class HardwareEngine(Session session, OutputRouter router, OutputFactory outputs) : IHardwareEngine
{
    private OwnedEngine? _owned;
    private CancellationTokenSource? _pending;
    private Task _operation = Task.CompletedTask;
    private bool _closing;
    public bool Busy => _pending != null;
    public bool Installing { get; private set; }
    public bool Running => _owned != null;
    public bool PreservingMsi => _owned?.PreservingMsi == true;
    public string? Status { get; private set; }
    public ComponentStore Store => new(AppContext.BaseDirectory, session.DataFolder!);
    public event Action? Changed;

    internal static DeviceBusyException? Blocked(OutputFactory.EnvironmentState other, bool auraInUse = false)
    {
        if (other.Signal) return new("请先退出 SignalRGB。", OutputProblem.SignalRgb);
        if (other.OpenRgb) return new("OpenRGB 已运行，请检查接口。", OutputProblem.OpenRgb);
        if (other.IGame) return new("请先退出 iGame Center。", OutputProblem.IGame);
        if (other.Lighting && !other.IdleGroup) return new("华硕灯效服务运行中，已暂停扫描。", OutputProblem.Aura);
        if (auraInUse) return new("华硕 SDK 尚未释放设备，请稍后重试。", OutputProblem.Aura);
        return null;
    }

    internal static void CheckPort(int port)
    {
        if (port is < 1024 or > 65535) throw new InvalidDataException("请将 SDK 端口设为 1024 到 65535。");
        try
        {
            using var test = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            test.Start();
        }
        catch (SocketException)
        {
            throw new IOException($"本机端口 {port} 已被占用或不可用。可检查已有接口或更改端口。");
        }
    }

    // Scanning can change the device before the SDK lists it. Protect active
    // vendor controllers in the temporary profile, or decline the scan.
    internal static bool? ScanPolicy(OutputFactory.EnvironmentState other, bool? preserveMsi)
    {
        if (other.Fusion) throw new DeviceBusyException("扩展扫描前请先退出 RGB Fusion 或 GCC。", OutputProblem.Fusion);
        if (other.SteelSeries) throw new DeviceBusyException("扩展扫描前请先退出 SteelSeries GG 和 Engine。", OutputProblem.SteelSeries);
        // The temporary engine scans USB and RAM even when the corresponding
        // Luma route is disabled. Reuse the native conflict checks before
        // preparing it and again after draining the previous transports.
        foreach (var family in LightingPort.Independent)
            if (OutputFactory.ExtensionConflict(family.Kind, other) is { } conflict) throw conflict;
        if (other.OtherMemory)
            throw new DeviceBusyException("扩展扫描前请先退出其他内存灯控软件。", OutputProblem.MemoryConflict);
        if (!other.MysticLight) return preserveMsi;
        if (preserveMsi == false)
            throw new DeviceBusyException("请先开启「由微星控制主板灯光」，或退出 Mystic Light。");
        return true;
    }

    internal static bool CanReserveAura(AuraInterface device) =>
        AuraProtocol.Supported(device.Product) && device.Compatible;

    private static bool? CheckCurrent(int port, bool afterPause, bool? preserveMsi)
    {
        var other = OutputFactory.Inspect();
        if (Blocked(other, afterPause && AuraSdkOutput.InUse) is { } conflict) throw conflict;
        var policy = ScanPolicy(other, preserveMsi);
        CheckPort(port);
        return policy;
    }

    public Task StartAsync() => Request(true);
    public Task StopAsync() => Request(false);
    public void Cancel() => _pending?.Cancel();

    public Task InstallAsync(ComponentPackage package)
    {
        if (package != ComponentStore.Driver) throw new InvalidDataException("仅支持安装 PawnIO 驱动。");
        if (_closing || session.DesktopPaused || Busy || Running || session.ChangingHeaders) return _operation;
        _pending = new CancellationTokenSource();
        Installing = true;
        return _operation = ShowSetupAsync(package, _pending);
    }

    private async Task ShowSetupAsync(ComponentPackage package, CancellationTokenSource source)
    {
        var token = source.Token;
        const LogArea area = LogArea.PawnIoSetup;
        session.Record(new(area, LogState.Start));
        try
        {
            Show("请在官方安装向导中操作。完成或取消后将重新检测。");
            using var hold = await router.PauseAsync("正在等待官方安装向导…", token);
            var store = Store;
            await Task.Run(async () =>
            {
                if (Blocked(OutputFactory.Inspect(), AuraSdkOutput.InUse) is { } conflict) throw conflict;
                await store.OpenInstallerAsync(package, token).ConfigureAwait(false);
            }, token);
            session.Record(new(area, LogState.Closed));
            Show("请重新检测设备。");
        }
        catch (Exception e)
        {
            session.Record(LogEvent.Failure(area, e, source.IsCancellationRequested));
            Show(e switch
            {
                DeviceBusyException or InvalidDataException => e.Message,
                OperationCanceledException or System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "已取消安装。",
                _ => $"无法打开官方安装向导（0x{e.HResult:X8}）。请检查文件和系统权限。"
            });
        }
        finally
        {
            Installing = false;
            _pending = null;
            source.Dispose();
            if (!_closing) Changed?.Invoke();
        }
    }

    private Task Request(bool start)
    {
        if (_closing || start && session.DesktopPaused || Busy || session.ChangingHeaders || start == Running) return _operation;
        _pending = new CancellationTokenSource();
        return _operation = ChangeAsync(start, _pending);
    }

    private void Show(string message)
    {
        Status = message;
        if (!_closing) Changed?.Invoke();
    }

    private async Task ChangeAsync(bool start, CancellationTokenSource source)
    {
        var token = source.Token;
        var stage = LogArea.Engine;
        try
        {
            if (start)
            {
                if (PawnBus.Elevated) throw new DeviceBusyException("仅可在普通权限下启动临时兼容引擎。");
                session.Record(new(LogArea.Engine, LogState.Start));
                int port = session.Settings.SdkPort;
                bool? preserveMsi = session.Settings.ReserveMsiForSdk;
                var output = session.Settings.Output;
                if (output is not (OutputKind.Auto or OutputKind.OpenRgb))
                    throw new DeviceBusyException("先把输出方式切换为「自动连接」或「OpenRGB SDK」。");
                Show("正在校验本机扩展组件…");
                var store = Store;
                stage = LogArea.Extract;
                var (path, policy) = await Task.Run(() =>
                {
                    var policy = CheckCurrent(port, false, preserveMsi);
                    return (store.Prepare(token), policy);
                }, token);
                session.Record(new(stage, LogState.Ok));
                stage = LogArea.Engine;
                var reserveAura = output == OutputKind.Auto &&
                    (session.Report.Sources.Any(s => s.Kind == OutputKind.Aura && s.State == ConnectionState.Ready)
                    || (session.Report.State == ConnectionState.Searching &&
                        await Task.Run(() => AuraHid.Enumerate().Any(CanReserveAura), token)));
                using var gate = await router.PauseAsync("正在移交灯光控制权…", token);
                token.ThrowIfCancellationRequested();
                if (session.Settings.SdkPort != port || session.Settings.ReserveMsiForSdk != preserveMsi ||
                    session.Settings.Output != output)
                    throw new DeviceBusyException("输出方式已改变，取消本次启动。");
                Show("正在查找更多设备，可随时取消…");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                // A timeout can discard a complete list of skipped devices before
                // the router gets to see it. Keep the last completed probe only.
                LogEvent[]? lastProbe = null;
                try
                {
                    _owned = await Task.Run(() => StartAndInspectAsync(path, port, reserveAura, policy, timeout.Token,
                        events => lastProbe = events), token);
                }
                finally
                {
                    if (_owned == null && lastProbe != null)
                        foreach (var entry in lastProbe) session.Record(entry);
                }
                outputs.ReserveAuraFor(reserveAura ? _owned.Id : 0);
                session.Record(new(LogArea.Engine, LogState.Ok));
                Show($"已在本机端口 {port} 启动。" + (reserveAura ? "已为华硕主板保留 USB 直连。" : "") +
                    (PreservingMsi && preserveMsi == null ? "本次已跳过微星主板。" : "") +
                    "完全退出 Luma 时一并关闭。");
            }
            else
            {
                Show("正在切回直连…");
                using var gate = await router.PauseAsync("正在释放扩展引擎…", token);
                await ReleaseAsync();
                session.Record(new(LogArea.Engine, LogState.Closed));
                Show("已关闭本次扩展引擎，设备将重新连接。");
            }
        }
        catch (Exception ex)
        {
            session.Record(LogEvent.Failure(stage, ex, source.IsCancellationRequested));
            string message = ex switch
            {
                OperationCanceledException when source.IsCancellationRequested => "本次切换已取消。",
                OperationCanceledException => "45 秒内未发现可调色设备，已退回原连接。",
                UnauthorizedAccessException => "无法读取或准备扩展组件，请检查配置目录。",
                DeviceBusyException or InvalidDataException or IOException => ex.Message,
                _ => $"扩展引擎不可用（0x{ex.HResult:X8}），请检查组件或使用外部接口。"
            };
            Show(message);
        }
        finally
        {
            _pending = null;
            source.Dispose();
            if (!_closing)
            {
                Changed?.Invoke();
                session.Inform(Status ?? "已更新硬件连接。");
            }
        }
    }

    private static async Task<OwnedEngine> StartAndInspectAsync(string path, int port, bool reserveAura, bool? preserveMsi,
        CancellationToken token, Action<LogEvent[]> observe)
    {
        preserveMsi = CheckCurrent(port, true, preserveMsi);
        var engine = OwnedEngine.Start(path, port, token, reserveAura: reserveAura, preserveMsi: preserveMsi);
        try
        {
            var board = Inventory.BoardProduct();
            for (;;)
            {
                token.ThrowIfCancellationRequested();
                if (engine.Exited) throw new IOException($"扩展引擎已退出（0x{engine.ExitCode:X8}）。");
                try
                {
                    using var sdk = await OpenRgbOutput.ConnectAsync(port, token, allowEmpty: true, localBoard: board).ConfigureAwait(false);
                    observe(LogEvent.Probe(sdk.Version, sdk.Devices, sdk.Skipped).ToArray());
                    // Keep a confirmed, configurable but inactive board available for explicit setup.
                    if (sdk.Devices.Count != 0 || sdk.Skipped.Any(s => Session.IsInactiveBoard(s.Device)))
                    {
                        // Some detectors return their first device before the LIST_UPDATED
                        // notification. Never hand over a snapshot invalidated during startup.
                        await Task.Delay(950, token).ConfigureAwait(false);
                        if (!sdk.IsAvailable) continue;
                        if (engine.Exited) throw new IOException("引擎已退出。");
                        if (!OwnedEngine.OwnsListener(engine.Id, port))
                            throw new InvalidDataException("无法确认本机端口由本次引擎提供，已停止切换。");
                        if (reserveAura && !sdk.ExcludesMotherboards)
                            throw new InvalidDataException("无法确认主板连接互不冲突，已退回直连。可选择 OpenRGB SDK 统一控制。");
                        return engine;
                    }
                }
                catch (DeviceBusyException) { /* The engine's initial scan is still in progress. */ }
                catch (IOException e) when (e.InnerException is SocketException || e is EndOfStreamException)
                { /* The service starts listening before its device scan has completed. */ }
                await Task.Delay(850, token).ConfigureAwait(false);
            }
        }
        catch { engine.Dispose(); throw; }
    }

    public void CheckExit()
    {
        if (_closing || Busy || _owned is not { Exited: true }) return;
        outputs.ReserveAuraFor(0);
        session.Record(new(LogArea.Engine, LogState.Unavailable, _owned.ExitCode));
        _owned.Dispose();
        _owned = null;
        Show("扩展引擎已退出，将重新检查设备。");
        session.Inform(Status!);
    }

    public async Task BeginShutdownAsync()
    {
        _closing = true;
        _pending?.Cancel();
        await _operation;
    }

    public async Task ReleaseAsync()
    {
        var owned = _owned;
        outputs.ReserveAuraFor(0);
        _owned = null;
        if (owned != null) await Task.Run(owned.Dispose).ConfigureAwait(false);
    }
}
