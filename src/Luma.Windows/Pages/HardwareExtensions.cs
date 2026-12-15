using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using static Luma.Windows.Controls.Elements;
using ServiceState = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.Windows.Pages;

internal sealed partial class DevicesPage
{
    private sealed record ExtensionState(PackageState Engine, PackageState Driver, ServiceState Service,
        ServiceState Pawn, bool OtherEngine);
    private bool _hardware, _checking;
    private ExtensionState? _components;
    private string? _transferStatus;
    private CancellationTokenSource? _transfer;
    private bool Working => _checking || _transfer != null || Model.Engine?.Busy == true;

    private void OpenHardware()
    {
        _hardware = true;
        _window.PageTop();
        if (Model.Engine == null) Refresh();
        else InspectComponents();
    }

    private async void InspectComponents()
    {
        if (Model.Engine == null || Working) return;
        _checking = true;
        _probe = null;
        Refresh();
        try
        {
            var store = Model.Engine.Store;
            _components = await Task.Run(() => new ExtensionState(
                store.Inspect(ComponentStore.Engine), store.Inspect(ComponentStore.Driver),
                OutputFactory.Service("OpenRGB"), OutputFactory.Service("PawnIO"), OutputFactory.Inspect().OpenRgb));
        }
        catch (Exception)
        {
            _components = null;
            _transferStatus = "无法读取组件状态，可稍后重新检测。";
        }
        finally { _checking = false; Refresh(); }
    }

    internal static string ServiceLabel(ServiceState? service) => service switch
    {
        ServiceState.Running => "运行中", ServiceState.Absent => "未安装", ServiceState.Stopped => "已安装，未运行",
        ServiceState.Changing => "状态变化中", ServiceState.Unknown => "状态不可读", _ => "未检测"
    };

    private static string Source(PackageState? package) => package switch
    {
        PackageState.Bundled => "离线包已校验", PackageState.Downloaded => "本机文件已校验",
        PackageState.Damaged => "校验失败，已阻止使用", PackageState.Missing => "按需获取", _ => "未检测"
    };

    private void HardwarePage()
    {
        var engine = Model.Engine;
        bool preview = engine == null;
        var back = Button("返回设备", "Back", () =>
        {
            _hardware = false;
            _window.PageTop();
            Refresh();
        }, "Quiet");
        if (Model.IsPackaged)
        {
            _stack.Children.Add(Header("硬件扩展", back));
            _stack.Children.Add(Card(Row("Plug", "连接已有的本机 OpenRGB",
                "在设备页选择「自动连接」或「OpenRGB SDK」。")));
            var probe = Button(_testing ? "检查中…" : "检查接口", "Refresh", CheckSdk);
            probe.IsEnabled = !_testing && !Model.IsPreviewSession;
            _stack.Children.Add(Card(Row("Device", $"检查灯区  ·  127.0.0.1:{Settings.SdkPort}",
                _probe, probe)));
            return;
        }
        var detect = Button(_checking ? "检测中…" : "重新检测", "Refresh", InspectComponents);
        detect.IsEnabled = !preview && !Working;
        _stack.Children.Add(Header("硬件扩展", back, detect));

        var status = _components;
        bool haveEngine = status?.Engine is PackageState.Bundled or PackageState.Downloaded;
        bool haveDriver = status?.Driver is PackageState.Bundled or PackageState.Downloaded;
        bool external = engine?.Running != true && (status?.OtherEngine == true || status?.Service == ServiceState.Running);
        bool live = engine?.Running == true;
        bool ready = !preview && status != null && !Working && !Model.ChangingHeaders;
        bool manual = Settings.Output is not (OutputKind.Auto or OutputKind.OpenRgb);
        bool canInstall = ready && !external && !live;
        var general = new StackPanel();
        Button action;
        if (engine is { Busy: true, Installing: false }) action = Button("取消切换", "", engine.Cancel);
        else if (live)
        {
            action = Button("停止引擎", "Power", () => ChangeEngine(false));
            action.IsEnabled = ready;
        }
        else if (external)
        {
            action = Button("重新连接", "Refresh", Reconnect);
            action.IsEnabled = ready && !manual;
        }
        else if (!haveEngine && !preview)
        {
            action = Button("获取引擎", "Down", () => Download(ComponentStore.Engine));
            action.IsEnabled = ready;
        }
        else
        {
            action = Button("启动引擎", "Start", () => ChangeEngine(true), "Primary");
            action.IsEnabled = ready && !manual;
        }
        string? info = preview ? "仅预览" :
            manual ? "请先切换到「自动连接」或「OpenRGB SDK」。" :
            live ? "随 Luma 退出" : null;
        var engineTitle = external ? "OpenRGB  ·  已在运行" :
            $"OpenRGB {ComponentStore.Engine.Version}  ·  {(live ? "运行中" : Source(status?.Engine))}";
        general.Children.Add(Row("Plug", engineTitle, info, action));
        general.Children.Add(Line());
        var launch = Switch("随 Luma 启动扩展引擎", Settings.StartHardwareEngine, on =>
            Model.Set(Settings with { StartHardwareEngine = on }));
        launch.IsEnabled = ready && (Settings.StartHardwareEngine || (haveEngine && live && !manual));
        general.Children.Add(Row("Power", "随 Luma 启动扩展引擎",
            external ? "已有引擎，自动跳过" : !live && !launch.IsEnabled ? "请先启动一次引擎" : null, launch));
        _stack.Children.Add(Card(general));

        string? message = _transferStatus ?? engine?.Status;
        if (message != null)
        {
            var cancel = _transfer == null ? null : Button("取消下载", "", () => _transfer?.Cancel());
            _stack.Children.Add(Card(Row("Info", message, null, cancel), new(18, 9, 18, 9)));
        }

        int ram = Model.Report.Devices.Count(d => d.Category == DeviceClass.Memory);
        _stack.Children.Add(Text(ram > 0 ? $"内存灯光  ·  已连接 {ram} 个灯区" : "内存灯光", "Heading", new(0, 4, 0, 10)));
        var memory = new StackPanel();
        var driver = haveDriver ? Button("安装驱动", "Open", () => Setup(ComponentStore.Driver)) :
            Button("获取驱动", "Down", () => Download(ComponentStore.Driver));
        driver.IsEnabled = haveDriver ? canInstall : ready;
        memory.Children.Add(Row("Dimm", $"PawnIO  ·  {ServiceLabel(status?.Pawn)}",
            status?.Pawn == ServiceState.Running ? null : $"SMBus 驱动  ·  {Source(status?.Driver)}",
            status?.Pawn is ServiceState.Running or ServiceState.Changing ? null : driver));
        memory.Children.Add(Line());
        var service = haveEngine ? Button("安装服务", "Open", () => Setup(ComponentStore.Engine)) :
            Button("获取安装包", "Down", () => Download(ComponentStore.Engine));
        service.IsEnabled = haveEngine ? canInstall : ready;
        memory.Children.Add(Row("Settings", $"OpenRGB 系统服务  ·  {ServiceLabel(status?.Service)}",
            status?.Service == ServiceState.Running ? ram > 0 ? null : "未发现内存灯区，请检查 PawnIO 和接口。" :
            "在安装向导中选择系统服务组件。",
            status?.Service is ServiceState.Running or ServiceState.Changing ? null : service));
        memory.Children.Add(Line());
        var check = Button(_testing ? "检查中…" : "检查接口", "Refresh", CheckSdk);
        check.IsEnabled = !_testing && !preview && !Working;
        memory.Children.Add(Row("Device", $"检查灯区  ·  127.0.0.1:{Settings.SdkPort}",
            _probe, check));
        _stack.Children.Add(Card(memory));
        if ((live || external) && (driver.Parent != null || service.Parent != null))
            _stack.Children.Add(Text("安装前请先停止引擎。", "Hint", new(2, 0, 2, 10)));
    }

    private async void ChangeEngine(bool start)
    {
        if (Model.Engine is not { } engine || Working) return;
        if (start && !Prompt.Ask(_window, "启动扩展引擎？",
            "先释放直连，再用已校验的 OpenRGB 1.1 扫描设备。自动连接会给已接入的华硕主板保留直连。" +
            "引擎未签名，只以当前普通用户权限运行。" +
            $"其他本机程序也能连接 127.0.0.1:{Settings.SdkPort}。没有可用灯区时会退回原连接。", "启动引擎")) return;
        _transferStatus = null;
        if (start) await engine.StartAsync();
        else
        {
            if (Settings.StartHardwareEngine) Model.Set(Settings with { StartHardwareEngine = false });
            await engine.StopAsync();
        }
        InspectComponents();
    }

    private async void Setup(ComponentPackage component)
    {
        if (Model.Engine is not { Running: false } engine || Working) return;
        bool driver = component == ComponentStore.Driver;
        var text = driver
            ? "PawnIO 2.2.0 系统驱动由 namazso 签名，安装需要管理员确认。"
            : "OpenRGB 1.1 官方 MSI 未签名，已核对 SHA-256。请选择系统服务组件。此服务需要管理员权限，退出 Luma 后仍会运行。";
        if (!Prompt.Ask(_window, driver ? "打开驱动安装向导？" : "打开服务安装向导？",
            text + "\n\n安装期间将暂停灯光输出。", "打开官方向导")) return;
        _transferStatus = null;
        await engine.InstallAsync(component);
        InspectComponents();
    }

    private async void Download(ComponentPackage package)
    {
        if (Model.Engine is not { } engine || Working) return;
        string title = package == ComponentStore.Engine ? "OpenRGB" : "PawnIO";
        if (!Prompt.Ask(_window, $"获取 {title} {package.Version}？",
            $"从 {new Uri(package.Url).Host} 下载约 {package.Size / 1048576d:0.0} MB。下载后仅校验并保存在配置目录，安装和启动都需另行选择。",
            "下载并校验")) return;
        using var cancel = _transfer = new CancellationTokenSource();
        Model.Downloading = true;
        _transferStatus = $"正在获取 {title}…";
        Refresh();
        try
        {
            var progress = new Progress<int>(percent =>
            {
                if (_transfer != cancel || percent % 5 != 0) return;
                _transferStatus = $"正在获取 {title}  ·  {percent}%";
                if (_hardware && IsVisible) Refresh();
            });
            await engine.Store.DownloadAsync(package, progress, cancel.Token);
            _transferStatus = $"{title} 已通过 SHA-256 校验，尚未安装。";
        }
        catch (Exception error)
        {
            _transferStatus = error switch
            {
                OperationCanceledException => cancel.IsCancellationRequested ? "下载已取消。" : "下载超时，请稍后重试。",
                InvalidDataException => "组件校验未通过，未使用此文件。可改用离线包。",
                IOException or UnauthorizedAccessException => "无法保存组件，请检查配置目录或使用离线包。",
                _ => "下载未完成。可稍后重试或使用离线包。"
            };
        }
        finally
        {
            _transfer = null;
            Model.Downloading = false;
            InspectComponents();
        }
    }
}
