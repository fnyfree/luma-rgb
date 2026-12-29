using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed partial class DevicesPage : UserControl, IPage
{
    private readonly MainWindow _window;
    private readonly StackPanel _stack = new();
    private Session Model => _window.Session;
    private Preferences Settings => Model.Settings;
    private Inventory? _machine;
    private bool _memoryCandidate, _usbOpen;
    private TextBlock? _screenStatus;
    private bool _loading, _reload, _expanded, _wide = true, _testing, _reporting;
    private string? _probe;
    private string? _wledDraft;

    internal DevicesPage(MainWindow window)
    {
        _window = window;
        Content = _stack;
        Loaded += (_, _) => ReadInventory();
        SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 715;
            if (wide == _wide) return;
            _wide = wide;
            Refresh();
        };
    }

    private async void ReadInventory()
    {
        if (Model.IsPreviewSession) return;
        if (_loading) { _reload = true; return; }
        _loading = true;
        Inventory? machine;
        bool checkMemory = !Model.IsPackaged && !PawnBus.Elevated;
        try
        {
            (machine, _memoryCandidate) = await Task.Run(() =>
            {
                var inventory = Inventory.ForDevices();
                // Auto omits ENE entirely before elevation. Check the installed
                // library on this page only, without starting or opening the driver.
                return (inventory, checkMemory && EneMemory.SupportedSlots(inventory.Memory) &&
                    OutputFactory.NativeDriverAvailable() && PawnBus.InspectLibrary() == PawnLibrary.Verified);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            machine = null;
            _memoryCandidate = false;
        }
        finally { _loading = false; }
        if (_reload)
        {
            _reload = false;
            if (IsLoaded) ReadInventory();
            return;
        }
        ApplyInventory(machine);
    }

    internal void ApplyInventory(Inventory? machine)
    {
        _machine = machine;
        if (_window.ActivePage == this) Refresh();
    }

    internal static bool OfferMemoryRestart(Preferences settings, DeviceReport report, bool candidate)
    {
        if (settings.Output is not (OutputKind.Auto or OutputKind.Ene) ||
            settings.Output == OutputKind.Auto && settings.DirectMemory == false ||
            report.State is not (ConnectionState.Ready or ConnectionState.Unavailable) ||
            report.Devices.Any(d => d.Category == DeviceClass.Memory) ||
            report.Sources.Any(s => s.Kind is OutputKind.OpenRgb or OutputKind.AuraSdk)) return false;
        return settings.Output == OutputKind.Auto && candidate ||
            report.Fault?.Problem == OutputProblem.MemoryAccess ||
            report.Sources.Any(s => s.Fault?.Problem == OutputProblem.MemoryAccess);
    }

    private void Reconnect()
    {
        _probe = null;
        ReadInventory();
        Model.Refresh();
        Model.Inform("正在检查设备，将重新发送当前灯效。");
    }

    // The panel's USB handshake can finish after the RGB device list has arrived.
    // A new caption must not rebuild unrelated controls or close an open selector.
    internal void UpdateScreenStatus()
    {
        if (_hardware || Model.IsPreviewSession) return;
        if (Model.HasScreen != (_screenStatus != null)) Refresh();
        else if (_screenStatus != null && _screenStatus.Text != Model.Screen.Message)
            _screenStatus.Text = Model.Screen.Message;
    }

    public void Refresh()
    {
        var report = Model.Report;
        _stack.Children.Clear();
        _screenStatus = null;
        if (_hardware) { HardwarePage(); return; }
        var retry = Button("重新连接", "Refresh", Reconnect);
        retry.IsEnabled = !Model.IsPreviewSession && Model.Engine?.Busy != true && !Model.ChangingHeaders;
        var summary = Button("设备报告", "Info", ShowSummary, "Quiet");
        summary.IsEnabled = !Model.IsPreviewSession && _machine != null;
        var extension = Button("硬件扩展", "Plug", OpenHardware, "Quiet");
        _stack.Children.Add(Header("设备", extension, summary, retry));
        var outputs = OutputOptions(Model.IsPackaged);
        var combo = Combo("输出方式", outputs.Select(OptionName), Array.IndexOf(outputs, Settings.Output), 192);
        combo.IsEnabled = !Model.IsPreviewSession && !Model.ChangingHeaders &&
            Model.Engine is not ({ Running: true } or { Busy: true });
        if (Model.Engine is { Running: true }) combo.ToolTip = "请先在硬件扩展中停止本次引擎。";
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0 || Model.IsPreviewSession) return;
            _probe = null;
            _expanded = false;
            bool resume = Settings.Output == OutputKind.Preview && outputs[combo.SelectedIndex] != OutputKind.Preview;
            Model.Set(Settings with { Output = outputs[combo.SelectedIndex] });
            if (resume) ReadInventory();
        };
        var title = report.State switch
        {
            ConnectionState.Ready => $"已连接 {report.Devices.Count} 个灯区",
            ConnectionState.Searching => "正在检查设备",
            ConnectionState.Paused => "灯光控制已暂停",
            ConnectionState.Unavailable when report.Skipped.Any(s => Session.IsInactiveBoard(s.Device)) => "已找到主板，灯口尚未启用",
            ConnectionState.Unavailable => "暂未连接灯光",
            _ => "仅预览"
        };
        var subtitle = report.State == ConnectionState.Unavailable && report.Skipped.Any(s => Session.IsInactiveBoard(s.Device))
            ? "点击「设置灯口」，填写已接线接口的灯珠数。"
            : report.State == ConnectionState.Ready && Settings.Output == OutputKind.Auto && report.Sources.Count != 0
            ? string.Join("  ·  ", report.Sources.Where(s => s.State == ConnectionState.Ready)
                .Select(s => HardwareSummary.Mode(s.Kind)))
            : report.Message;
        _stack.Children.Add(Card(Row(report.State == ConnectionState.Ready ? "Check" : "Info", title, subtitle, combo)));
        if (!Model.IsPreviewSession && !Model.IsPackaged && !PawnBus.Elevated && Model.Engine?.Running != true &&
            OfferMemoryRestart(Settings, report, _memoryCandidate))
        {
            var restart = _window.AdministratorButton();
            restart.IsEnabled &= !Working;
            _stack.Children.Add(Card(Row("Dimm", "直连内存灯光需要管理员权限",
                "重启后检测内存灯控。可在「设置」里调整登录启动方式。", restart)));
        }
        AddDeviceOptions();

        if (_machine is { Aura: true, SavedAura: AuraPreset.Dark })
        {
            var hint = report.State == ConnectionState.Preview
                ? HardwareSummary.AuraRecovery
                : (Model.Engine?.Running == true ? "先停止扩展引擎，" : "") +
                    "将输出切到「仅预览」，" + HardwareSummary.AuraRecovery;
            var warning = Card(Row("Warning", HardwareSummary.AuraDark, hint), new(17, 12, 17, 12));
            warning.SetResourceReference(Border.BackgroundProperty, "WarningSurface");
            warning.SetResourceReference(Border.BorderBrushProperty, "WarningBorder");
            _stack.Children.Add(warning);
        }

        if (report.Devices.Count > 0)
        {
            var grid = new Grid();
            int columns = _wide && report.Devices.Count > 1 ? 2 : 1;
            for (int col = 0; col < columns; col++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            int index = 0;
            foreach (var device in report.Devices.OrderBy(d => d.Category == DeviceClass.Strip ? 1 : 0))
            {
                var column = index % columns;
                if (column == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var tile = Zone(device);
                Grid.SetRow(tile, index / columns);
                Grid.SetColumn(tile, column);
                if (columns == 2 && column == 0 && index == report.Devices.Count - 1)
                    Grid.SetColumnSpan(tile, 2);
                else if (columns > 1) tile.Margin = new(column == 0 ? 0 : 6, 0, column == 0 ? 6 : 0, 12);
                grid.Children.Add(tile);
                index++;
            }
            _stack.Children.Add(grid);
        }

        if (!Model.IsPreviewSession) AddHeaderControls(report);

        if (!Model.IsPreviewSession && report.Devices.Any(SteelSeriesUsb.CanResend))
        {
            var resend = Button("重发灯效", "Refresh", Model.RefreshReceiver);
            resend.IsEnabled = Model.State.IsLit && !Model.ChangingHeaders && Model.HeaderTest == HeaderPhase.None &&
                Model.Engine?.Busy != true && report.Devices.Any(d => SteelSeriesUsb.CanResend(d) &&
                    !Settings.Excluded.Contains(d.Id));
            _stack.Children.Add(Card(Row("Plug", "赛睿  ·  2.4 GHz 接收器",
                "唤醒外设后仍未变色，可单独重发当前灯效。", resend), new(17, 12, 17, 12)));
        }

        if (report.State == ConnectionState.Ready)
        {
            foreach (var item in report.Sources.Where(s => s.State is ConnectionState.Paused or ConnectionState.Unavailable))
                _stack.Children.Add(Card(Row("Info", OptionName(item.Kind) + " 暂不可用", item.Message), new(18, 12, 18, 12)));
        }

        if (!Model.IsPreviewSession && Model.HasScreen)
            _stack.Children.Add(Card(Row("Panel", "利民水冷屏  ·  TRCC", Model.Screen.Message,
                Button("管理屏幕", "Chevron", () => _window.Go(5)), out _screenStatus), new(18, 12, 18, 12)));
        if (!Model.IsPreviewSession) AddInventory(report);
        AddOptions();
    }

    internal static string DeviceIcon(DeviceClass category) => category switch
    {
        DeviceClass.Graphics => "Gpu", DeviceClass.Motherboard => "Chip", DeviceClass.Memory => "Dimm",
        DeviceClass.Strip => "Strip", DeviceClass.Mouse => "Mouse", DeviceClass.Mousemat => "Mousemat",
        DeviceClass.Peripheral or DeviceClass.Keyboard or DeviceClass.Keypad => "Keyboard",
        DeviceClass.Headset or DeviceClass.HeadsetStand => "Headphones", DeviceClass.Monitor => "Device",
        DeviceClass.Speaker => "Speaker", DeviceClass.Microphone => "Mic", DeviceClass.Case => "Case",
        DeviceClass.Cooler => "Fan", DeviceClass.Gamepad => "Gamepad", DeviceClass.Laptop => "Laptop",
        DeviceClass.Storage => "Drive", DeviceClass.Accessory => "Plug", DeviceClass.Virtual => "Virtual",
        _ => "Light"
    };

    private bool SdkHasMsiBoard => Model.Report.Devices.Concat(Model.Report.Skipped.Select(s => s.Device))
        .Any(d => d is { Detail: "MSI", Category: DeviceClass.Motherboard });

    private bool MysticPresent => _machine?.IsMsi == true || SdkHasMsiBoard;

    private bool UsesExternalSdk => SdkHasMsiBoard ||
        Model.Report.Sources.Any(s => s.Kind == OutputKind.OpenRgb && s.SdkVersion > 0) ||
        _components is { OtherEngine: true } or { Service: OutputFactory.ServiceState.Running };

    private bool KeepMystic => Model.Engine?.PreservingMsi == true || (Settings.ReserveMsiForSdk ?? (_machine is { } machine &&
        (machine.CommonMystic || OpenRgbOutput.HasCommonMsiLayout(machine.Board)) &&
        (Model.Engine?.Running == true || !Model.IsPackaged && !UsesExternalSdk)));

    private Preferences? DirectOptions => Settings.Output == OutputKind.Auto && !UsesExternalSdk &&
        Model.Engine?.Running != true ? Settings : null;

    private string BoardStatus(Inventory machine)
    {
        if (machine.Aura) return "ASUS Aura USB";
        if (machine.IsMsi)
        {
            // A direct opt-in reserves this board against an SDK scan. That
            // reservation alone does not mean Mystic Light owns the board.
            if (DirectOptions is { MysticEnabled: true })
                return !machine.CommonMystic || MysticProtocol.PortCount(machine.Board) == 0
                    ? "已开启微星直连，未找到匹配的灯控接口。"
                    : "已开启微星直连。请核对灯口的直控模式和灯珠数。";
            if (KeepMystic) return "由微星控制主板灯光";
            if (DirectOptions != null && machine.CommonMystic && MysticProtocol.PortCount(machine.Board) > 0)
                return "退出 Mystic Light 后可启用「微星 Mystic Light USB」。";
        }
        return "尚未取得主板灯控。可在「硬件扩展」检查 OpenRGB。";
    }

    private void AddUsbExtensions(Inventory inventory)
    {
        // Keep saved opt-ins accessible even after disconnecting a device.
        // Unknown brands and other collections on the same receiver stay hidden.
        var available = inventory.LightingUsb.Aggregate(UsbOwner.None, (flags, usb) => flags | LightingPort.Owner(usb));
        var enabled = Settings.DirectUsb;
        if (!Settings.MysticEnabled) enabled &= ~UsbLighting.Mystic;
        var options = enabled;
        foreach (var (flag, kind) in LightingPort.Independent)
            if ((available & kind.ClaimedBy()) != 0) options |= flag;
        if ((available & UsbOwner.Mystic) != 0 && MysticProtocol.PortCount(inventory.Board) != 0)
            options |= UsbLighting.Mystic;
        if (inventory.SteelSeries.Any(p => p.Interface3 && SteelSeriesUsb.Extra(p.Product)))
            options |= UsbLighting.SteelExtra;

        int total = System.Numerics.BitOperations.PopCount((uint)options);
        if (total > 2)
        {
            int allowed = System.Numerics.BitOperations.PopCount((uint)enabled);
            _stack.Children.Add(Card(Row("Plug", "USB 直连", $"可选 {total} 项  ·  已允许 {allowed} 项",
                Button(_usbOpen ? "收起选项" : "管理直连", _usbOpen ? "Up" : "Chevron", () =>
                {
                    _usbOpen = !_usbOpen;
                    Refresh();
                }, "Quiet")), new(17, 12, 17, 12)));
            if (!_usbOpen) return;
        }
        if ((options & UsbLighting.Chroma) != 0)
            AddUsbOption(UsbLighting.Chroma, OutputKind.Chroma, "每台外设同步一种颜色。请先退出雷云。");
        if ((options & UsbLighting.Logitech) != 0)
            AddUsbOption(UsbLighting.Logitech, OutputKind.Logitech, "仅支持部分有线鼠标。请先退出 G HUB。");
        if ((options & UsbLighting.Wooting) != 0)
            AddUsbOption(UsbLighting.Wooting, OutputKind.Wooting, "整把键盘同色。请先关闭 Wootility 和网页控制。");
        if ((options & UsbLighting.Keychron) != 0)
            AddUsbOption(UsbLighting.Keychron, OutputKind.Keychron, "有线 Q / V 系列。请先设为常亮，再退出 VIA 和 Launcher。");
        if ((options & UsbLighting.UniHub) != 0)
            AddUniHub();
        if ((options & UsbLighting.Mystic) != 0)
            AddUsbOption(UsbLighting.Mystic, OutputKind.Mystic, "同步已配置的直控灯口。请先退出 Mystic Light。");
        if ((options & UsbLighting.Nzxt) != 0)
            AddUsbOption(UsbLighting.Nzxt, OutputKind.Nzxt, "自动识别已接线的灯口。请先退出 NZXT CAM。");
        if ((options & UsbLighting.Kraken) != 0)
            AddUsbOption(UsbLighting.Kraken, OutputKind.Kraken, "X3 灯环、标志和外接灯口，Z3 仅外接灯口。请先退出 NZXT CAM。");
        if ((options & UsbLighting.Polychrome) != 0)
            AddUsbOption(UsbLighting.Polychrome, OutputKind.Polychrome, "沿用原有灯区和色序。请先退出华擎灯控。");
        if ((options & UsbLighting.SteelExtra) != 0)
            AddUsbOption(UsbLighting.SteelExtra, OutputKind.SteelSeries,
                "支持 Aerox 有线、Aerox 9 和 Rival 3 接收器。请退出 GG，只保留一个已启用的接口。");
        if ((options & UsbLighting.Corsair) != 0)
        {
            var count = Number("海盗船灯珠数", Settings.CorsairLeds, CorsairProtocol.Limit,
                n => Model.Set(Settings with { CorsairLeds = n }));
            count.IsEnabled = CanSetUsbLayout;
            AddUsbOption(UsbLighting.Corsair, OutputKind.Corsair, "请先退出 iCUE 和 liquidctl。",
                Row("Strip", "每口灯珠数", "按最长一路填写，范围 1–204。", count));
        }
    }

    private void AddDeviceOptions()
    {
        if (Settings.Output == OutputKind.Auto && _machine is { } inventory)
            AddUsbExtensions(inventory);
        if (Settings.Output == OutputKind.Auto && _machine is { Aura: false, HasAddressable: true })
        {
            const string option = "华硕独立 ARGB 直连（实验）";
            var direct = Switch(option, Settings.DirectAddressable,
                on => Model.Set(Settings with { DirectAddressable = on }));
            direct.IsEnabled = !Model.IsPreviewSession && !Model.ChangingHeaders && !Working &&
                Model.Engine?.Running != true;
            _stack.Children.Add(Card(Row("Strip", option, UsesExternalSdk ? "退出 OpenRGB 后才能直连。" :
                "仅限独立灯口控制器。请先在连接选项核对灯珠数和色序。", direct)));
        }
        if (Settings.Output == OutputKind.Auto && _machine?.SteelSeries.Any(p =>
                p.Interface3 && SteelSeriesUsb.Direct(p.Product)) == true)
        {
            const string option = "赛睿 Aerox 2.4 GHz 直连（实验）";
            var direct = Switch(option, Settings.DirectSteelSeries,
                on => Model.Set(Settings with { DirectSteelSeries = on }));
            direct.IsEnabled = !Model.IsPreviewSession && !Model.ChangingHeaders && !Working &&
                Model.Engine?.Running != true;
            _stack.Children.Add(Card(Row("Plug", option,
                UsesExternalSdk ? "退出 OpenRGB 后才能直连。" :
                "请先退出 GG，唤醒鼠标。保留鼠标的亮度和节能设置。", direct)));
        }
        if (Settings.Output == OutputKind.Auto && _machine is { } machine &&
            GigabyteHeaders.Product(machine.Board) != 0)
        {
            const string option = "技嘉 RGB Fusion USB 直连（实验）";
            var direct = Switch(option, Settings.DirectFusion,
                on => Model.Set(Settings with { DirectFusion = on }));
            direct.IsEnabled = !Model.IsPreviewSession && !Model.ChangingHeaders && !Working &&
                Model.Engine?.Running != true;
            _stack.Children.Add(Card(Row("Chip", option,
                UsesExternalSdk ? "退出 OpenRGB 后才能直连。" :
                "主板和灯带整板同步。请先退出技嘉灯控，保留原有灯珠配置。", direct)));
        }
        if (!MysticPresent || Settings.Output is not (OutputKind.Auto or OutputKind.OpenRgb) ||
            Settings.MysticEnabled && Settings.Output == OutputKind.Auto) return;
        bool owned = Model.Engine?.Running == true;
        bool keep = KeepMystic;
        const string label = "由微星控制主板灯光";
        var toggle = Switch(label, keep, on =>
        {
            _probe = null;
            Model.Set(Settings with { PreserveMsiBoard = on, DirectUsb = Settings.DirectUsb & ~UsbLighting.Mystic });
        });
        toggle.IsEnabled = !Model.IsPreviewSession && !owned && !Model.ChangingHeaders && !Working;
        string detail = owned ? "要切换控制方式，请先停止本次扩展引擎。" :
            keep ? "Luma 跳过微星主板，其他灯区照常同步。已熄灭时在 Mystic Light 重选灯效。" :
            "OpenRGB 可接管主板。若灯口为 0 颗，扫描时灯光可能熄灭。";
        _stack.Children.Add(Card(Row("Chip", label, detail, toggle), new(17, 12, 17, 12)));
    }

    private bool CanSetUsbLayout => !Model.IsPreviewSession && !Model.ChangingHeaders && !Working &&
        Model.Engine?.Running != true && !UsesExternalSdk;

    private void AddUniHub()
    {
        var ports = new WrapPanel { Margin = new Thickness(38, 0, 0, 0) };
        for (int i = 0; i < 4; i++)
        {
            int port = i;
            var box = new StackPanel { Margin = new Thickness(0, 0, 12, 4) };
            box.Children.Add(Text($"灯口 {i + 1}"));
            var count = Combo($"联力灯口 {i + 1} 风扇数量", ["跳过", "1", "2", "3", "4", "5", "6"],
                Settings.UniFans.Count(i), 86);
            count.IsEnabled = CanSetUsbLayout;
            count.SelectionChanged += (_, _) =>
            {
                if (count.SelectedIndex < 0) return;
                var next = Settings with { UniFans = Settings.UniFans.Change(port, count.SelectedIndex) };
                Model.Set(next.UniFans == default ? next.SetUsb(UsbLighting.UniHub, false) : next);
            };
            box.Children.Add(count);
            ports.Children.Add(box);
        }
        AddUsbOption(UsbLighting.UniHub, OutputKind.UniHub, Settings.UniFans == default
            ? "请先选择各灯口的风扇数量，空口选「跳过」。" : "每口按风扇数同步。请退出 L-Connect 并关闭主板灯光同步。", ports);
    }

    private void AddUsbOption(UsbLighting flag, OutputKind kind, string detail, FrameworkElement? layout = null)
    {
        bool enabled = flag == UsbLighting.Mystic ? Settings.MysticEnabled : (Settings.DirectUsb & flag) != 0;
        string name = flag == UsbLighting.SteelExtra ? "赛睿扩展鼠标直连（实验）" : HardwareSummary.Mode(kind);
        var option = Switch(name, enabled, on =>
        {
            _probe = null;
            Model.Set(Settings.SetUsb(flag, on));
        });
        option.IsEnabled = !Model.IsPreviewSession && !Model.ChangingHeaders && !Working &&
            Model.Engine?.Running != true && (enabled || !UsesExternalSdk) &&
            (flag != UsbLighting.UniHub || Settings.UniFans != default);
        string icon = kind switch
        {
            OutputKind.Wooting or OutputKind.Keychron => "Keyboard",
            OutputKind.SteelSeries or OutputKind.Logitech => "Mouse",
            OutputKind.Mystic or OutputKind.Polychrome => "Chip",
            OutputKind.Kraken or OutputKind.UniHub => "Fan",
            OutputKind.Corsair or OutputKind.Nzxt => "Strip",
            _ => "Plug"
        };
        var row = Row(icon, name, UsesExternalSdk ? "退出 OpenRGB 后才能直连。" : detail, option);
        if (layout == null) _stack.Children.Add(Card(row));
        else
        {
            var body = new StackPanel();
            body.Children.Add(row);
            body.Children.Add(Line());
            body.Children.Add(layout);
            _stack.Children.Add(Card(body));
        }
    }

    private Border Zone(LightDevice device)
    {
        var title = HardwareSummary.DisplayName(device, _machine, Model.Report);
        var toggle = Switch(title, !ZoneSelection.Muted(device.Id, Settings.Excluded), on =>
        {
            var ids = ZoneSelection.SetEnabled(device.Id, Settings.Excluded, on);
            if (ids.Length > 512)
            {
                Model.Inform("已达到可关闭的灯区数量上限。");
                Refresh();
                return;
            }
            Model.Set(Settings with { Excluded = ids });
        });
        var icon = DeviceIcon(device.Category);
        string detail = device.Detail;
        if (device.Id.StartsWith("sdk-", StringComparison.Ordinal))
            detail = HardwareSummary.Category(device.Category) + (device.UniformColor ? "  ·  整体调色" : "  ·  OpenRGB");
        if (device.Id.StartsWith("aura-", StringComparison.Ordinal) && device.Category == DeviceClass.Motherboard &&
            _machine?.Board is { Length: > 0 } board) detail = board;
        else if (device.Category == DeviceClass.Strip && device.Id.StartsWith("aura-", StringComparison.Ordinal))
            detail = $"已设 {device.LedCount} 颗灯珠";
        else if (device.Headers.Length != 0)
            detail = $"主板  ·  ARGB 接口 {device.Headers.Count(h => h.Count > 0)}/{device.Headers.Length}";
        else if (device.LedCount > 1)
            detail = string.IsNullOrWhiteSpace(detail) ? $"{device.LedCount} 颗灯珠" : $"{detail}  ·  {device.LedCount} 颗";
        if (device.UnconfiguredZones != 0 && device.Headers.Length == 0)
            detail += $"  ·  另有 {device.UnconfiguredZones} 路长度为 0";
        FrameworkElement control = toggle;
        if (device.Sections.Length > 0)
        {
            int enabled = device.Sections.Count(s => !Settings.Excluded.Contains(s.Id));
            detail += $"  ·  分区 {enabled}/{device.Sections.Length}";
            var manage = IconButton(title + " 分区开关", "Settings", () => EditSections(device));
            manage.Margin = new(0, 0, 8, 0);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(manage);
            actions.Children.Add(toggle);
            control = actions;
        }
        var result = Card(Row(icon, title, detail, control), new(17, 14, 17, 14));
        result.ToolTip = device.Headers.Length > 0
            ? "分区开关与 ARGB 灯口设置"
            : device.UnconfiguredZones > 0
            ? "请在 OpenRGB 中设置接口灯珠数。"
            : string.IsNullOrEmpty(device.Detail) ? device.Name : device.Detail;
        return result;
    }

    internal static string[]? MergeSections(string[] current, LightSection[] sections, HashSet<string> disabled)
    {
        var keep = current.Where(id => !sections.Any(s => s.Id == id)).ToList();
        keep.AddRange(sections.Where(s => disabled.Contains(s.Id)).Select(s => s.Id));
        return keep.Count <= 512 ? keep.ToArray() : null;
    }

    private void EditSections(LightDevice device)
    {
        var prompt = new Prompt(_window, "分区开关", "应用", 460);
        prompt.Body.Children.Add(Text(device.Name, "Heading"));
        var disabled = Settings.Excluded.ToHashSet(StringComparer.Ordinal);
        foreach (var part in device.Sections)
        {
            var header = device.Headers.FirstOrDefault(h => h.Section == part.Id);
            string caption = device.Detail is "MSI" or "Gigabyte" ? part.Name :
                header != null ? $"ARGB 接口 {header.Number}" :
                device.Headers.Length > 0 && part.Name == "Aura Mainboard" ? "主板灯光" : part.Name;
            string detail = $"{part.Count} 个颜色位置";
            var toggle = Switch(caption, !disabled.Contains(part.Id), enabled =>
            {
                if (enabled) disabled.Remove(part.Id);
                else disabled.Add(part.Id);
            });
            prompt.Body.Children.Add(Row("Strip", caption, detail, toggle));
        }
        string[]? result = null;
        prompt.Validate = () =>
        {
            var active = Model.Report.Devices.FirstOrDefault(d => d.Id == device.Id);
            if (active == null || !active.Sections.SequenceEqual(device.Sections))
                return "设备布局已更改，请取消并重新打开分区。";
            result = MergeSections(Settings.Excluded, device.Sections, disabled);
            return result == null ? "关闭的分区超过 512 个，请先开启其他分区。" : null;
        };
        if (prompt.ShowDialog() == true && result != null && !result.SequenceEqual(Settings.Excluded))
            Model.Set(Settings with { Excluded = result });
    }

    private void AddInventory(DeviceReport report)
    {
        if (_machine == null && report.Skipped.Count == 0) return;
        var machine = _machine ?? new Inventory("", [], [], false);
        var rows = new StackPanel();
        void Add(string icon, string name, string detail)
        {
            if (rows.Children.Count != 0) rows.Children.Add(Line());
            rows.Children.Add(Row(icon, name, detail));
        }
        foreach (var skipped in report.Skipped)
        {
            var device = skipped.Device;
            if (Session.IsInactiveBoard(device)) continue;
            Add(DeviceIcon(device.Category), HardwareSummary.Category(device.Category) + "  ·  " + device.Name,
                skipped.Reason);
        }
        foreach (var port in machine.SteelSeries)
        {
            if (report.Devices.Any(d => d.SteelSeriesProduct == port.Product) ||
                report.Skipped.Any(s => s.Device.SteelSeriesProduct == port.Product)) continue;
            Add("Plug", port.Label, HardwareSummary.SteelStatus(port, report, DirectOptions));
        }
        if (machine.Memory.Length != 0 && !report.Devices.Any(d => d.Category == DeviceClass.Memory))
        {
            foreach (var group in machine.Memory.GroupBy(m => (m.Manufacturer, m.Part, m.Standard, m.Capacity)))
            {
                var (brand, part, type, capacity) = group.Key;
                if (brand.Equals("Gloway", StringComparison.OrdinalIgnoreCase)) brand = "光威 Gloway";
                var identity = string.Join(" ", new[] { brand, type }.Where(x => x.Length > 0));
                var size = string.IsNullOrWhiteSpace(capacity) ? $"{group.Count()} 条" : $"{group.Count()} × {capacity}";
                Add("Dimm", $"内存  ·  {identity}  ·  {size}", (part.Length > 0 ? part + "  ·  " : "") + "未连接内存灯光");
            }
        }
        if ((machine.Aura || machine.Board.Length > 0) &&
            !report.Devices.Concat(report.Skipped.Select(s => s.Device)).Any(d => d.Category == DeviceClass.Motherboard))
            Add("Chip", "主板  ·  " + machine.Board, BoardStatus(machine));
        int indirect = report.Devices.Count(d => d.Category == DeviceClass.Graphics && d.PciDevice == null);
        foreach (var gpu in machine.Adapters.Where(g => !g.IsIntegrated).OrderByDescending(a => a.IsColorful))
        {
            if (report.Devices.Any(d => d.PciDevice == gpu.Device) || indirect-- > 0) continue;
            Add("Gpu", "显卡  ·  " + gpu.Name, AdapterReport.GpuHint(gpu));
        }
        if (rows.Children.Count == 0 && (report.Devices.Count != 0 || report.Skipped.Count != 0)) return;
        var heading = new DockPanel { Margin = new(0, 4, 0, 10) };
        var help = Button("查看接入方法", "Info", OpenHardware, "Quiet");
        DockPanel.SetDock(help, Dock.Right);
        heading.Children.Add(help);
        heading.Children.Add(Text(rows.Children.Count == 0 ? "其他灯光设备" : "已识别，尚未连接", "Heading"));
        _stack.Children.Add(heading);
        if (rows.Children.Count > 0) _stack.Children.Add(Card(rows, new(18, 14, 18, 14)));
    }

    private async void ShowSummary()
    {
        if (_reporting || Model.IsPreviewSession) return;
        _reporting = true;
        HardwareSummary.Background status;
        try
        {
            var store = Model.Engine?.Store;
            status = await Task.Run(() => HardwareSummary.Inspect(store));
        }
        finally { _reporting = false; }
        if (!IsVisible || !IsLoaded || !_window.IsVisible || _hardware) return;
        var report = HardwareSummary.Describe(_machine, Model.Report, Settings.Output, status,
            Model.Engine?.Running == true, DirectOptions);
        var prompt = new Prompt(_window, "设备兼容报告", "复制报告", 510);
        var log = Button("查看脱敏日志", "", () => ShowLog(prompt), "Quiet");
        log.HorizontalAlignment = HorizontalAlignment.Left;
        log.Margin = new(0, 0, 0, 10);
        prompt.Body.Children.Add(log);
        prompt.Body.Children.Add(Text(report));
        if (prompt.ShowDialog() != true) return;
        try { Clipboard.SetText(report); Model.Inform("设备报告已复制。"); }
        catch (System.Runtime.InteropServices.ExternalException) { Model.Inform("剪贴板正忙，请稍后重试。"); }
    }

    private async void CheckSdk()
    {
        if (_testing || Model.IsPreviewSession) return;
        var port = Settings.SdkPort;
        _testing = true;
        Refresh();
        try
        {
            using var timeout = new CancellationTokenSource(6500);
            using var sdk = await OpenRgbOutput.ConnectAsync(port, timeout.Token, allowEmpty: true,
                localBoard: _machine?.Board ?? Inventory.BoardProduct(), preserveMsiBoard: Settings.ReserveMsiForSdk == true);
            foreach (var entry in LogEvent.Probe(sdk.Version, sdk.Devices, sdk.Skipped)) Model.Record(entry);
            var labels = string.Join("、", sdk.Devices.Take(5).Select(d =>
                HardwareSummary.DisplayName(d, null, null)).Select(n => n.Length > 64 ? n[..64] : n));
            if (port == Settings.SdkPort)
            {
                int memory = sdk.Devices.Count(d => d.Category == DeviceClass.Memory);
                _probe = sdk.Devices.Count == 0 ? $"SDK v{sdk.Version} 已连接，未发现可调色的控制器。" :
                    $"SDK v{sdk.Version}  ·  {sdk.Devices.Count} 个灯区  ·  内存 {memory} 个\n{labels}";
                if (sdk.Skipped.Any(s => Session.IsInactiveBoard(s.Device)))
                    _probe += "\n已找到主板。请返回「设备 → 设置灯口」填写已接线接口的灯珠数。";
                else if (sdk.Skipped.Count > 0) _probe += $"\n已跳过 {sdk.Skipped.Count} 个。{sdk.Skipped[0].Reason}";
                int empty = sdk.Devices.Sum(d => d.UnconfiguredZones);
                if (empty > 0) _probe += sdk.Devices.Any(d => d.Headers.Any(h => h.Count == 0))
                    ? $"\n{empty} 路未设长度，请在设备页设置灯口。"
                    : $"\n{empty} 路未设长度，请在 OpenRGB 核对灯珠数。";
            }
        }
        catch (Exception e)
        {
            Model.Record(LogEvent.Failure(LogArea.Sdk, e));
            if (port == Settings.SdkPort)
                _probe = e is OperationCanceledException ? "连接超时，请确认 SDK 服务器已启动。" : "未能读取设备列表。" + e.Message;
        }
        finally { _testing = false; Refresh(); }
    }

    private FrameworkElement WledOptions()
    {
        const string name = "WLED 局域网灯带（实验）";
        bool editable = !Model.IsPreviewSession && !Model.ChangingHeaders && !Working;
        if (Settings.WledAddress is { } address)
        {
            var stop = Button("停用 WLED", "", () =>
            {
                _wledDraft = null;
                Model.Set(Settings with { WledAddress = null });
            });
            stop.IsEnabled = editable;
            string note = UsesExternalSdk ? "已让出控制权，请退出 OpenRGB 后重连。" :
                "停止发送约 6 秒后，设备恢复自己的灯效。";
            return Row("Strip", name, address + "  ·  " + note, stop);
        }
        var input = Input("WLED 局域网 IPv4 地址", _wledDraft ?? "", 64, 146);
        input.ToolTip = "例如 192.168.1.50";
        input.TextChanged += (_, _) => _wledDraft = input.Text;
        var connect = Button("连接 WLED", "", () =>
        {
            var target = input.Text.Trim();
            if (!WledProtocol.PrivateAddress(target))
            {
                Model.Inform("请输入完整的局域网 IPv4 地址，例如 192.168.1.50。");
                return;
            }
            _wledDraft = null;
            Model.Set(Settings with { WledAddress = target });
        });
        input.IsEnabled = connect.IsEnabled = editable && Model.Engine?.Running != true && !UsesExternalSdk;
        connect.Margin = new(8, 0, 0, 0);
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        controls.Children.Add(input);
        controls.Children.Add(connect);
        return Row("Strip", name, UsesExternalSdk ? "请先退出 OpenRGB。" :
            "填写局域网 IPv4 地址。连接后会同步当前场景。", controls);
    }

    private void AddOptions()
    {
        var advanced = new StackPanel();
        var automatic = Settings.Output == OutputKind.Auto;
        if (automatic)
        {
            var expand = Button(_expanded ? "收起" : "连接选项", _expanded ? "Up" : "Settings",
                () => { _expanded = !_expanded; Refresh(); }, "Quiet");
            _stack.Children.Add(expand);
            if (!_expanded) return;
        }
        if (automatic && (_machine is not { Aura: false, HasAddressable: false } || Settings.DirectAddressable) ||
            Settings.Output is OutputKind.Aura or OutputKind.AuraAddressable)
        {
            advanced.Children.Add(Row("Strip", "每个 ARGB 接口的灯珠数", "华硕 USB 直连  ·  1–240 颗", Number(
                "灯珠数", Settings.HeaderLeds, 240, n => Model.Set(Settings with { HeaderLeds = n }))));
            advanced.Children.Add(Line());
            var order = Combo("ARGB 颜色顺序", Enum.GetNames<ColorOrder>(), (int)Settings.Order, 130);
            order.SelectionChanged += (_, _) =>
            {
                if (order.SelectedIndex >= 0) Model.Set(Settings with { Order = (ColorOrder)order.SelectedIndex });
            };
            advanced.Children.Add(Row("Color", "ARGB 颜色顺序", "颜色偏差时可尝试 GRB", order));
        }
        if (automatic || Settings.Output == OutputKind.OpenRgb)
        {
            if (advanced.Children.Count != 0) advanced.Children.Add(Line());
            var sdkPort = Number("SDK 端口", Settings.SdkPort, 65535, n =>
                {
                    _probe = null;
                    Model.Set(Settings with { SdkPort = n });
                });
            sdkPort.IsEnabled = Model.Engine is not ({ Busy: true } or { Running: true });
            advanced.Children.Add(Row("Settings", "OpenRGB SDK 端口", "仅连接 127.0.0.1，默认端口 6742。", sdkPort));
            if (automatic)
            {
                advanced.Children.Add(Line());
                advanced.Children.Add(Row("Dimm", "OpenRGB 仅接入内存",
                    "仅检测到内存时，保留主板与显卡直连。",
                    Switch("OpenRGB 仅接入内存", Settings.OpenRgbMemoryOnly,
                        on => Model.Set(Settings with { OpenRgbMemoryOnly = on }))));
                if (!Model.IsPackaged && !Model.IsPreviewSession)
                {
                    advanced.Children.Add(Line());
                    advanced.Children.Add(WledOptions());
                }
            }
        }
        if (Settings.Output == OutputKind.Windows)
        {
            advanced.Children.Add(Row("Settings", "系统控制权", "在 Windows 中调整动态照明优先级。",
                Button("打开设置", "Open", () =>
                {
                    try { Process.Start(new ProcessStartInfo("ms-settings:personalization-lighting") { UseShellExecute = true }); }
                    catch (Exception) { Model.Inform("请打开「设置 → 个性化 → 动态照明」。"); }
                })));
        }
        if (advanced.Children.Count > 0) _stack.Children.Add(Card(advanced));
        if (Model.IsPreviewSession)
            _stack.Children.Add(Text("关闭预览窗口后，正常启动 Luma RGB 即可设置设备。", "Hint"));
    }

    internal static OutputKind[] OutputOptions(bool packaged = false) =>
        Enum.GetValues<OutputKind>().Where(kind => Preferences.Selectable(kind) && (!packaged || kind != OutputKind.Ene)).ToArray();

    internal static string OptionName(OutputKind kind) =>
        kind == OutputKind.Auto ? "自动连接（推荐）" : HardwareSummary.Mode(kind);

    private StackPanel Number(string label, int number, int max, Action<int> save)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var input = Input(label, number.ToString(), max.ToString().Length, 72);
        void Commit()
        {
            if (int.TryParse(input.Text, out var result) && result > 0 && result <= max)
            {
                save(result);
                Model.Inform("设置已应用。");
            }
            else
            {
                input.Text = number.ToString();
                Model.Inform($"请输入 1 到 {max} 之间的整数。");
            }
        }
        input.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        panel.Children.Add(input);
        var apply = Button("应用", "", Commit);
        apply.Margin = new(8, 0, 0, 0);
        panel.Children.Add(apply);
        return panel;
    }
}
