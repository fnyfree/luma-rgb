using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using System.Net.Http;
using Microsoft.Win32;
using static Luma.Windows.Controls.Elements;
using ServiceState = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.Windows.Pages;

internal sealed partial class DevicesPage
{
    private sealed record ExtensionState(PackageState Engine, PackageState Driver, ServiceState Service,
        ServiceState Pawn, bool OtherEngine, PawnLibrary? Library = null);
    private bool _hardware, _checking;
    private ExtensionState? _components;
    private string? _transferStatus;
    private CancellationTokenSource? _transfer;
    private bool _importing;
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
                OutputFactory.EngineService(), OutputFactory.Service("PawnIO"), OutputFactory.Inspect().OpenRgb,
                PawnBus.InspectLibrary()));
            Model.Record(LogEvent.Package(LogArea.OpenRgbFile, _components.Engine));
            Model.Record(LogEvent.Package(LogArea.PawnIoFile, _components.Driver));
            Model.Record(LogEvent.Service(LogArea.OpenRgbService, _components.Service));
            Model.Record(LogEvent.Service(LogArea.PawnIoService, _components.Pawn));
        }
        catch (Exception error)
        {
            Model.Record(LogEvent.Failure(LogArea.Engine, error));
            _components = null;
            _transferStatus = "无法读取组件状态，可稍后重新检测。";
        }
        finally { _checking = false; Refresh(); }
    }

    private static string Source(PackageState? package) => package switch
    {
        PackageState.Bundled => "离线包已校验", PackageState.Downloaded => "本机文件已校验",
        PackageState.Damaged => "文件损坏或不可读", PackageState.Missing => "未找到安装包", _ => "未检测"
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
        var log = Button("脱敏日志", "", () => ShowLog(_window), "Quiet");
        log.IsEnabled = !Model.IsPreviewSession;
        if (Model.IsPackaged)
        {
            _stack.Children.Add(Header("硬件扩展", back, log));
            AddDeviceOptions();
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
        _stack.Children.Add(Header("硬件扩展", back, log, detect));
        AddDeviceOptions();

        var status = _components;
        bool haveEngine = status?.Engine is PackageState.Bundled or PackageState.Downloaded;
        bool haveDriver = status?.Driver is PackageState.Bundled or PackageState.Downloaded;
        bool external = engine?.Running != true && (status?.OtherEngine == true || status?.Service == ServiceState.Running);
        bool live = engine?.Running == true;
        bool ready = !preview && status != null && !Working && !Model.ChangingHeaders;
        bool manual = Settings.Output is not (OutputKind.Auto or OutputKind.OpenRgb);
        bool canInstall = ready && !external && !live;
        var modules = _machine?.Memory ?? [];
        bool eligible = EneMemory.SupportedSlots(modules);
        bool selected = Settings.Output == OutputKind.Ene ||
            Settings.Output == OutputKind.Auto && OutputFactory.UseMemory(modules, Settings.DirectMemory);
        var memory = new StackPanel();
        int direct = Model.Report.Devices.Count(d => d.Id.StartsWith("ene-", StringComparison.Ordinal));
        string hint = Model.Report.Devices.Any(d => d.Id == "ene-77") ? "已直连共享灯区  ·  PawnIO" :
            direct > 0 ? $"已直连 {direct} / {modules.Length} 条  ·  PawnIO" :
            !eligible ? "支持匹配 ENE 灯控的 DDR4 / DDR5。" :
            Settings.Output is not (OutputKind.Auto or OutputKind.Ene) ? "切换至「自动连接」后可用。" :
            !selected ? "仅连接能识别固件与灯珠布局的 ENE 内存。" :
            live || external ? "OpenRGB 正在运行，已暂停直连。" :
            status?.Pawn == ServiceState.Absent ? "需先安装 PawnIO 驱动。" :
            status?.Library is { } lib && lib != PawnLibrary.Verified ?
                $"PawnIO {ControlEvidence.LibraryLabel(lib)}，请核对 {ComponentStore.Driver.Version} x64 安装版本。" :
            !PawnBus.Elevated ? "需要管理员权限访问内存灯控。" :
            "未连上内存，请查看脱敏日志。";
        var toggle = Switch("内存灯光直连", selected, on =>
            Model.Set(Settings with { DirectMemory = on }));
        toggle.IsEnabled = ready && eligible && Settings.Output == OutputKind.Auto;
        memory.Children.Add(Row("Dimm", "内存灯光直连", hint, toggle));
        memory.Children.Add(Line());
        var driver = haveDriver ? Button("安装驱动", "Open", SetupDriver) :
            Button("获取驱动", "Down", () => Download(ComponentStore.Driver));
        driver.IsEnabled = haveDriver ? canInstall : ready;
        bool needDriver = status?.Pawn is not (ServiceState.Running or ServiceState.Changing or ServiceState.Stopped) ||
            status is { Pawn: ServiceState.Running or ServiceState.Stopped, Library: PawnLibrary.Missing };
        memory.Children.Add(Row("Settings", $"PawnIO  ·  {HardwareSummary.ServiceLabel(status?.Pawn)}",
            needDriver ? $"SMBus 驱动  ·  {Source(status?.Driver)}" :
            status?.Pawn == ServiceState.Stopped ? "直连时按需启动" :
            status?.Library is { } library ? ControlEvidence.LibraryLabel(library) : null, needDriver ? driver : null));
        if (!preview && eligible && selected && !live && !external && !needDriver &&
            status?.Library == PawnLibrary.Verified && !PawnBus.Elevated)
        {
            var elevate = Button("以管理员身份重启", "Refresh", async () =>
            {
                if (Working || !Model.CanRetire) return;
                Model.Flush();
                var result = await UpdateGate.ElevateAsync(LaunchIntent.Switch, UpdateGate.CurrentScope());
                if (result != Handoff.Ready) _window.ToastMessage(UpdateGate.Explain(result));
            });
            elevate.IsEnabled = ready && Model.CanRetire;
            memory.Children.Add(Line());
            memory.Children.Add(Row("Dimm", "管理员权限", "确认后保存当前设置并重新连接。", elevate));
        }
        _stack.Children.Add(Card(memory));

        string? message = _transferStatus ?? engine?.Status;
        if (message != null)
        {
            var cancel = _transfer == null ? null : Button(_importing ? "取消导入" : "取消下载", "", () => _transfer?.Cancel());
            _stack.Children.Add(Card(Row("Info", message, null, cancel), new(18, 9, 18, 9)));
        }
        if (Model.Report.Skipped.Any(s => Session.IsInactiveBoard(s.Device)) && !Working)
            _stack.Children.Add(Card(Row("Strip", "已找到主板，灯口长度为 0",
                "返回「设备 → 设置灯口」，填写已接线接口的灯珠数。")));

        _stack.Children.Add(Text("其他设备", "Heading", new(0, 4, 0, 10)));
        var general = new StackPanel();
        Button? action;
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
        else if (PawnBus.Elevated && !preview) action = null;
        else if (!haveEngine && !preview)
        {
            action = Button("获取引擎", "Down", () => Download(ComponentStore.Engine));
            action.IsEnabled = ready;
        }
        else
        {
            action = Button("启动引擎", "Start", () => ChangeEngine(true));
            action.IsEnabled = ready && !manual;
        }
        string? info = preview ? "仅预览" :
            manual ? "请先切换到「自动连接」或「OpenRGB SDK」。" :
            live ? "随 Luma 退出" : external ? "可连接本机接口" :
            PawnBus.Elevated ? "临时兼容引擎仅可在普通权限下启动。" : "按需启动，随 Luma 退出。";
        string engineTitle = external ? "OpenRGB  ·  已在运行" : "OpenRGB 兼容模式" +
            (live ? "  ·  运行中" : haveEngine ? $"  ·  {Source(status?.Engine)}" : "");
        general.Children.Add(Row("Plug", engineTitle, info, action));
        general.Children.Add(Line());
        var check = Button(_testing ? "检查中…" : "检查接口", "Refresh", CheckSdk);
        check.IsEnabled = !_testing && !preview && !Working;
        general.Children.Add(Row("Device", $"检查灯区  ·  127.0.0.1:{Settings.SdkPort}", _probe, check));
        _stack.Children.Add(Card(general));
    }

    private async void ChangeEngine(bool start)
    {
        if (Model.Engine is not { } engine || Working) return;
        if (start && !Prompt.Ask(_window, "启动扩展引擎？",
            "先释放直连，再用已校验的 OpenRGB 1.1 扫描设备。" +
            (MysticPresent ? KeepMystic ? "本次跳过微星主板。" : "扫描微星主板可能暂时熄灯，接入后请核对灯口长度。" :
                "自动连接会给已接入的华硕主板保留直连。") +
            "引擎未签名，只以当前普通用户权限运行。" +
            $"其他本机程序也能连接 127.0.0.1:{Settings.SdkPort}。找不到可用设备或可配置的灯口时会退回原连接。", "启动引擎")) return;
        _transferStatus = null;
        if (start) await engine.StartAsync();
        else await engine.StopAsync();
        InspectComponents();
    }

    private async void SetupDriver()
    {
        if (Model.Engine is not { Running: false } engine || Working) return;
        if (!Prompt.Ask(_window, "打开驱动安装向导？",
            "PawnIO 2.2.0 系统驱动由 namazso 签名，安装需要管理员确认。\n\n安装期间将暂停灯光输出。",
            "打开官方向导")) return;
        _transferStatus = null;
        await engine.InstallAsync(ComponentStore.Driver);
        InspectComponents();
    }

    private async void Download(ComponentPackage package)
    {
        if (Model.Engine is not { } engine || Working) return;
        string title = package == ComponentStore.Engine ? "OpenRGB" : "PawnIO";
        var prompt = new Prompt(_window, $"获取 {title} {package.Version}", "下载并校验", 460);
        prompt.Body.Children.Add(Text($"从 {new Uri(package.Url).Host} 下载约 {package.Size / 1048576d:0.0} MiB。" +
            "文件校验后保存在本机，安装和启动需另行确认。"));
        prompt.Body.Children.Add(Text(package.Name, "Hint", new(0, 8, 0, 14)));
        string? local = null;
        var choices = new WrapPanel();
        var notice = Text("", "Hint", new(0, 5, 0, 0));
        choices.Children.Add(Button("选择本机安装包", "Open", () =>
        {
            try
            {
                var picker = new OpenFileDialog
                {
                    Title = $"选择 {title} {package.Version} 官方安装包",
                    Filter = package == ComponentStore.Engine ? "OpenRGB 安装包|*.msi" : "PawnIO 安装包|*.exe",
                    CheckFileExists = true, Multiselect = false, AddToRecent = false
                };
                if (picker.ShowDialog(prompt) != true) return;
                local = picker.FileName;
                prompt.DialogResult = true;
            }
            catch (Exception) { notice.Text = "无法打开文件选择器，请重试。"; }
        }));
        choices.Children.Add(Button("复制官方链接", "", () =>
        {
            try { Clipboard.SetText(package.Url); notice.Text = "已复制，可用浏览器下载后选择本机安装包。"; }
            catch (System.Runtime.InteropServices.COMException) { notice.Text = "剪贴板暂时不可用，请重试。"; }
        }, "Quiet"));
        prompt.Body.Children.Add(choices);
        prompt.Body.Children.Add(notice);
        if (prompt.ShowDialog() != true || Working) return;
        using var cancel = _transfer = new CancellationTokenSource();
        Model.Downloading = true;
        _importing = local != null;
        var area = package == ComponentStore.Engine
            ? _importing ? LogArea.OpenRgbImport : LogArea.OpenRgbDownload
            : _importing ? LogArea.PawnIoImport : LogArea.PawnIoDownload;
        Model.Record(new(area, LogState.Start));
        _transferStatus = _importing ? $"正在校验 {title} 安装包…" : $"正在获取 {title}…";
        Refresh();
        try
        {
            var progress = new Progress<int>(percent =>
            {
                if (_transfer != cancel || percent % 5 != 0) return;
                _transferStatus = $"正在获取 {title}  ·  {percent}%";
                if (_hardware && IsVisible) Refresh();
            });
            var store = engine.Store;
            if (local != null) await Task.Run(() => store.Import(package, local, cancel.Token), cancel.Token);
            else await Task.Run(() => store.DownloadAsync(package, progress, cancel.Token), cancel.Token);
            Model.Record(new(area, LogState.Ok));
            _transferStatus = $"{title} 已通过 SHA-256 校验，尚未安装。";
        }
        catch (Exception error)
        {
            Model.Record(LogEvent.Failure(area, error, cancel.IsCancellationRequested));
            _transferStatus = $"{title}  ·  " + TransferError(error, _importing, cancel.IsCancellationRequested);
        }
        finally
        {
            _transfer = null;
            _importing = false;
            Model.Downloading = false;
            InspectComponents();
        }
    }

    private bool _readingLog;
    private Inventory? _logInventory;

    private async Task<string> ReadDiagnostics()
    {
        // Refresh PnP and known services on request, off the UI and RGB threads.
        // Never re-hash packages, open a device handle or send colors here.
        HardwareSummary.Background? background = null;
        var machine = _machine;
        try
        {
            (background, machine) = await Task.Run(() => (HardwareSummary.Inspect(null),
                (machine ?? new Inventory("", [], [], false)).RefreshUsb())).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException) { }
        if (background != null && !_checking && _components is { } checkedFiles)
            background = background with { Engine = checkedFiles.Engine, Driver = checkedFiles.Driver };
        var log = await Model.ReadLogAsync();
        _logInventory = machine;
        return DiagnosticSnapshot.WithEnvironment(log, machine, background, Model.Report, Settings, Model.IsPackaged);
    }

    private async void ShowLog(Window owner)
    {
        if (_readingLog) return;
        _readingLog = true;
        try
        {
            string log = await ReadDiagnostics();
            if (!owner.IsVisible) return;
            var prompt = LogPrompt(owner, log, ReadDiagnostics, Model.Inform, out var content,
                async () =>
                {
                    string values;
                    try { values = await Model.ReadOutputValuesAsync(); }
                    catch (TimeoutException) { values = "暂未取得最近输出值，请刷新重试。"; }
                    return await AdapterReport.WithInterfacesAsync(_logInventory, values, Settings, Model.State, Model.DisplayHid);
                });
            if (prompt.ShowDialog() != true) return;
            try { Clipboard.SetText(content.Text); Model.Inform("已复制脱敏日志。"); }
            catch (System.Runtime.InteropServices.ExternalException) { Model.Inform("剪贴板正忙，请稍后重试。"); }
        }
        catch (TimeoutException) { Model.Inform("托盘暂未响应，请稍后重试。"); }
        finally { _readingLog = false; _logInventory = null; }
    }

    internal static Prompt LogPrompt(Window owner, string log, Func<Task<string>> read, Action<string> inform,
        out TextBox viewer, Func<Task<string>>? details = null)
    {
        var prompt = new Prompt(owner, "脱敏日志", "复制日志", Math.Min(694, SystemParameters.WorkArea.Width - 24));
        var content = viewer = new TextBox
        {
            Text = log, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap, FontSize = 14,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(148, prompt.MaxHeight - 276),
            Padding = new(12, 10, 12, 10)
        };
        System.Windows.Automation.AutomationProperties.SetName(content, "脱敏日志内容");
        var actions = new DockPanel { Margin = new(0, 0, 0, 12) };
        var save = Button("另存为 .log", "", () =>
        {
            try
            {
                var picker = new SaveFileDialog
                {
                    Title = "保存脱敏日志", Filter = "日志文件|*.log", FileName = "Luma-RGB.log",
                    DefaultExt = ".log", AddToRecent = false, OverwritePrompt = true
                };
                if (picker.ShowDialog(prompt) != true) return;
                File.WriteAllText(picker.FileName, content.Text, new System.Text.UTF8Encoding(true));
                prompt.DialogResult = false;
                inform("已保存脱敏日志。");
            }
            catch (Exception) { inform("日志保存失败，请重试或复制日志。"); }
        }, "Quiet");
        DockPanel.SetDock(save, Dock.Right);
        actions.Children.Add(save);
        string description = $"保留上次成功接口和本次最近 {DiagnosticLog.Capacity} 条事件。";
        var hint = Text(description, "Hint");
        hint.VerticalAlignment = VerticalAlignment.Center;
        bool include = false;
        FrameworkElement? options = null;
        var refresh = Button("刷新", "Refresh", RefreshLog, "Quiet");
        void Busy(bool busy)
        {
            prompt.Accept.IsEnabled = actions.IsEnabled = !busy;
            if (options != null) options.IsEnabled = !busy;
            hint.Text = busy ? "正在读取最新状态…" : description;
        }
        void IncludeDetails(bool value)
        {
            include = value;
            // Re-sample both views on opt-in. Remove all extra data immediately
            // on opt-out even if the tray is unavailable.
            if (value) RefreshLog();
            else
            {
                content.Text = log;
                content.ScrollToHome();
            }
        }
        async void RefreshLog()
        {
            Busy(true);
            bool timeout = false;
            try
            {
                var updated = await read();
                string prefix = include && details != null
                    ? await details() + Environment.NewLine + Environment.NewLine : "";
                log = updated;
                content.Text = prefix + log;
                content.ScrollToHome();
            }
            catch (TimeoutException) { timeout = true; }
            finally
            {
                Busy(false);
                if (timeout) hint.Text = "刷新超时，仍显示上次的日志。";
            }
        }
        DockPanel.SetDock(refresh, Dock.Right);
        actions.Children.Add(refresh);
        actions.Children.Add(hint);
        prompt.Body.Children.Add(actions);
        if (details != null)
        {
            var attach = Switch("附带适配参数", false, IncludeDetails);
            options = Row("Device", "附带适配参数", "包含 USB / PCI 编号、固件、色值及本机 OpenRGB 的灯口、总线和检测设置。", attach);
            options.Margin = new(0, 0, 0, 12);
            prompt.Body.Children.Add(options);
        }
        prompt.Body.Children.Add(content);
        return prompt;
    }

    internal static string TransferError(Exception error, bool local, bool cancelled) => error switch
    {
        OperationCanceledException when cancelled => local ? "已取消导入。" : "已取消下载。",
        OperationCanceledException => "下载超时。可重试或选择本机安装包。",
        HttpRequestException { StatusCode: { } code } => $"下载站返回 HTTP {(int)code}。可稍后重试或选择本机安装包。",
        HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } =>
            "下载中断，文件未收齐。可重试或选择本机安装包。",
        HttpRequestException => "无法连接下载站。可复制官方链接，用浏览器下载后选择本机安装包。",
        InvalidDataException => "文件校验未通过。请核对官方版本，或重新解压完整离线包。",
        FileNotFoundException when local => "所选文件已移走，请重新选择。",
        IOException when (error.HResult & 0xffff) is 39 or 112 => "磁盘空间不足，请清理空间后重试。",
        IOException when (error.HResult & 0xffff) is 32 or 33 => "文件正被占用。请关闭安装向导后重试。",
        UnauthorizedAccessException or IOException => $"文件读写失败（0x{error.HResult:X8}）。" +
            "请检查「设置 → 配置目录」下的 Hardware\\Packages，或把官方文件放在 Luma.exe 旁的 Components 文件夹中。",
        _ => $"获取失败（0x{error.HResult:X8}）。请重试或使用完整离线包。"
    };
}
