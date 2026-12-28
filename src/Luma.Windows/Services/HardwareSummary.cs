using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using ServiceState = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.Windows.Services;

internal static class HardwareSummary
{
    internal const string AuraDark = "华硕 Aura · 工作状态灯效已关闭";
    internal const string AuraRecovery = "在 Armoury Crate → 灯效 & Aura Sync → Aura 灯效中选「恒亮」，再恢复原输出。此设置可能影响下次开机。";

    internal sealed record Background(OutputFactory.EnvironmentState? Controllers,
        ServiceState SignalService, bool Trcc, ServiceState OpenRgbService, ServiceState PawnService,
        PackageState? Engine = null, PackageState? Driver = null, ControlEvidence? Evidence = null);

    // Both reports use the same public labels. Multiple device families can
    // refer to one controller, e.g. CAM covering an NZXT hub and a Kraken.
    internal static IEnumerable<string> UsbPrograms(UsbOwner owners)
    {
        if ((owners & (UsbOwner.Nzxt | UsbOwner.Kraken)) != 0) yield return "NZXT CAM / liquidctl";
        if ((owners & UsbOwner.Corsair) != 0) yield return "iCUE / liquidctl";
        if ((owners & UsbOwner.Polychrome) != 0) yield return "华擎 Polychrome";
        if ((owners & UsbOwner.Chroma) != 0) yield return "雷蛇 Synapse / Chroma SDK";
        if ((owners & UsbOwner.Logitech) != 0) yield return "罗技 G HUB / LGS / Options+";
        if ((owners & UsbOwner.UniHub) != 0) yield return "联力 L-Connect";
        if ((owners & UsbOwner.Wooting) != 0) yield return "Wootility";
        if ((owners & UsbOwner.Keychron) != 0) yield return "VIA / Keychron 工具";
    }

    internal static string DisplayName(LightDevice device, Inventory? machine, DeviceReport? report)
    {
        if (device.MemoryAddress is not byte address) return device.Name;
        string title = device.Name;
        // Slot names don't map to controller addresses. Show a common retail
        // label only when we can account for the whole kit, regardless of brand.
        if (title == "ENE DRAM" && device.Category == DeviceClass.Memory &&
            machine?.Memory is { Length: > 0 } modules && EneMemory.CanGroup(modules) &&
            report?.Devices.Count(d => d.Category == DeviceClass.Memory) == modules.Length &&
            report.Devices.Where(d => d.Category == DeviceClass.Memory && d.MemoryAddress is >= 0x70 and <= 0x73)
                .Select(d => d.MemoryAddress).Distinct().Count() == modules.Length)
        {
            string vendor = Clean(modules[0].Manufacturer);
            if (vendor.Equals("Gloway", StringComparison.OrdinalIgnoreCase)) vendor = "光威";
            if (vendor.Length is > 0 and <= 32 && vendor.Any(char.IsLetter))
                title = $"{vendor} {modules[0].Standard}";
        }
        return $"{title}  ·  0x{address:X2}";
    }

    // Only the report button requests this snapshot. Hashing component files never
    // runs during a device refresh or as part of the controller watchdog.
    internal static Background Inspect(ComponentStore? store)
    {
        OutputFactory.EnvironmentState? state = null;
        bool trcc = false;
        try
        {
            state = OutputFactory.Inspect();
            trcc = OutputFactory.Controllers().Trcc;
        }
        catch (Exception e) when (e is DeviceBusyException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException) { }
        var service = OutputFactory.EngineService();
        PackageState? InspectFile(ComponentPackage package)
        {
            try { return store?.Inspect(package); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Security.SecurityException or System.Security.Cryptography.CryptographicException)
            { return PackageState.Damaged; }
        }
        return new(state, OutputFactory.Service("SignalRgb.Service"), trcc, service, OutputFactory.Service("PawnIO"),
            InspectFile(ComponentStore.Engine), InspectFile(ComponentStore.Driver), ControlEvidence.Inspect());
    }

    internal static string ServiceLabel(ServiceState? service) => service switch
    {
        ServiceState.Running => "运行中", ServiceState.Absent => "未安装", ServiceState.Stopped => "已安装，未运行",
        ServiceState.Changing => "状态变化中", ServiceState.Unknown => "状态不可读", _ => "未检测"
    };

    internal static string Connector(LightDevice device, SdkHeader header) => device.Detail switch
    {
        "MSI" when device.Headers.Length == 4 => header.Number == 4 ? "JAF" : $"JARGB {header.Number}",
        "MSI" => $"JRAINBOW{header.Number}",
        "Gigabyte" => device.Headers.Length == 3 ? $"ARGB_V2_{header.Number}" : $"D_LED{header.Number}",
        _ => $"{header.Number} 号"
    };

    internal static string BoardVendor(LightDevice board) => board.Detail switch
    {
        "MSI" => "微星", "Gigabyte" => "技嘉", "ASUS" => "华硕", _ => "主板"
    };

    internal static string SteelStatus(SteelSeriesPort port, DeviceReport? report, Preferences? direct = null)
    {
        if (report?.Devices.Any(d => d.SteelSeriesProduct == port.Product) == true) return "已接入灯区";
        if (report?.Skipped.Any(s => s.Device.SteelSeriesProduct == port.Product) == true) return "已跳过，见上方原因";
        if (port.Receiver != null && !port.Interface3) return "未发现接收器的灯控接口，请唤醒外设并重新连接接收器。";
        bool sdk = report?.Sources.Any(s => s.Kind == OutputKind.OpenRgb && s.SdkVersion > 0) == true;
        if (direct is { Output: OutputKind.Auto } && !sdk && SteelSeriesUsb.Native(port.Product) &&
            report?.Sources.Any(s => s.Kind == OutputKind.AuraSdk) != true)
        {
            if (!port.Interface3) return "未发现鼠标灯控接口，请检查 USB 连接。";
            bool extra = SteelSeriesUsb.Extra(port.Product);
            bool opted = extra ? (direct.DirectUsb & UsbLighting.SteelExtra) != 0 : direct.DirectSteelSeries;
            if (opted) return SteelSeriesUsb.Radio(port.Product)
                ? "已开启直连。请唤醒鼠标、退出 GG，再点「重新连接」。"
                : "已开启直连。请退出 GG，检查 USB 连接后再试。";
            return extra ? "退出 GG 后可启用「赛睿扩展鼠标直连」。"
                : "退出 GG 后可启用「赛睿 Aerox 2.4 GHz 直连」。";
        }
        if (port.LampArray == true) return "可用 Windows 动态照明。请先退出其他灯控，再切换输出方式。";
        if (port.Receiver == null) return sdk ? "OpenRGB 未返回匹配灯区，请核对设备型号。" :
            "尚未取得灯控。请在「硬件扩展」检查接口。";
        return sdk ? "OpenRGB 未返回匹配灯区。请唤醒外设，检查 GG 灯光同步后重新扫描。" :
            "已匹配 OpenRGB 1.1 接收器。请唤醒外设，在「硬件扩展」检查接口。";
    }

    internal static string EngineLabel(PackageState? package) =>
        package == PackageState.Missing ? "  ·  可选兼容引擎未下载" : PackageLabel(package);

    internal static string PackageLabel(PackageState? package) => package switch
    {
        PackageState.Bundled => "  ·  随附离线包",
        PackageState.Downloaded => "  ·  本机缓存",
        PackageState.Missing => "  ·  未找到安装包",
        PackageState.Damaged => "  ·  安装包损坏或不可读",
        _ => ""
    };

    internal static string Edition(Background? background) =>
          background is { Driver: PackageState.Bundled }
            ? OutputFactory.Compact ? "精简离线版" : "完整离线版"
            : OutputFactory.Compact ? "精简版" : "便携版";

    // Explicitly compose the fields to share. Device paths, serials, SDK-provided names, free-form
    // errors and user settings can contain identifying data and are never copied into the report.
    internal static string Describe(Inventory? machine, DeviceReport report, OutputKind output,
        Background? background = null, bool companion = false, Preferences? direct = null)
    {
        var version = typeof(App).Assembly.GetName().Version?.ToString(3);
        var text = new StringBuilder().AppendLine($"Luma RGB {version}  ·  {Edition(background)}")
            .AppendLine($"Windows {Environment.OSVersion.Version.Build}  ·  x64")
            .AppendLine($"模式  {Mode(output)}  ·  {State(report.State)}  ·  {report.Devices.Count} 个已连接灯区");
        if (machine != null)
        {
            text.AppendLine();
            if (machine.Board.Length > 0) text.AppendLine($"主板  {Clean(machine.Board)}");
            if (machine.Aura) text.AppendLine("发现 ASUS Aura USB 接口");
            if (machine.CommonMystic) text.AppendLine("发现微星 Mystic Light USB 接口");
            foreach (var port in machine.SteelSeries)
                text.AppendLine($"{port.Label}  ·  {SteelStatus(port, report, direct)}");
            foreach (var group in machine.Memory.GroupBy(m => (m.Manufacturer, m.Part, m.Standard, m.Capacity)))
            {
                var m = group.Key;
                text.AppendLine($"内存  {Clean(m.Manufacturer)} {Clean(m.Part)} {m.Standard}  {group.Count()} × {m.Capacity}");
            }
            foreach (var gpu in machine.Adapters)
                text.AppendLine($"显卡  {Clean(gpu.Name)}  {gpu.Device & 65535:X4}:{gpu.Device >> 16:X4}  {gpu.Subsystem & 65535:X4}:{gpu.Subsystem >> 16:X4}");
        }
        if (report.Sources.Count > 0 || report.Devices.Count > 0 || report.Skipped.Count > 0) text.AppendLine();
        foreach (var source in report.Sources)
            text.AppendLine($"{Mode(source.Kind)}  ·  {State(source.State)}");
        foreach (var group in report.Devices.GroupBy(d => d.Category))
            text.AppendLine($"{Category(group.Key)}  ·  {group.Count()} 个灯区");
        var empty = report.Devices.Sum(d => d.UnconfiguredZones);
        if (empty > 0) text.AppendLine($"OpenRGB  ·  另有 {empty} 路灯区长度为 0");
        var sections = report.Devices.Sum(d => d.Sections.Length);
        if (sections > 0) text.AppendLine($"OpenRGB  ·  {sections} 个独立分区");
        foreach (var group in report.Skipped.GroupBy(d => d.Device.Category))
            text.AppendLine($"{Category(group.Key)}  ·  跳过 {group.Count()} 个控制器");
        var headers = report.Devices.Count(Session.IsHeader);
        if (headers > 0)
            text.AppendLine($"华硕 ARGB  ·  {headers} 路直连输出");
        foreach (var board in Session.ConfigurableBoards(report))
        {
            var sizes = string.Join("、", board.Headers.Select(h => $"{Connector(board, h)} {h.Count}"));
            text.AppendLine($"{BoardVendor(board)} ARGB  ·  灯珠数  ·  {sizes}");
        }
        if (background != null)
        {
            var state = background.Controllers;
            text.AppendLine().AppendLine("灯控程序与服务");
            var owner = companion ? "  ·  Luma 扩展引擎运行中" :
                state is { OpenRgb: true, OpenRgbService: false } && background.OpenRgbService != ServiceState.Running
                    ? "  ·  外部引擎运行中" : "";
            text.AppendLine($"OpenRGB  ·  系统服务{ServiceLabel(background.OpenRgbService)}{EngineLabel(background.Engine)}{owner}");
            text.AppendLine($"PawnIO  ·  驱动服务{ServiceLabel(background.PawnService)}{PackageLabel(background.Driver)}");
            if (state != null)
            {
                var signal = state.Signal ? "主程序运行中" : background.SignalService == ServiceState.Running
                    ? "仅后台服务运行中" : "主程序未运行";
                text.AppendLine($"SignalRGB  ·  {signal}");
            }
            if (state is { Lighting: true })
            {
                text.AppendLine(state.IdleGroup
                    ? "ASUS LightingService  ·  运行中  ·  同步组已关闭"
                    : "ASUS LightingService  ·  运行中");
                if (state.Aura == AuraPreset.Dark)
                    text.AppendLine(AuraDark);
                else if (state.Aura == AuraPreset.Static)
                    text.AppendLine("华硕 Aura  ·  工作状态预设  ·  恒亮");
            }
            if (state is { IGame: true }) text.AppendLine("iGame Center  ·  正在运行");
            if (state is { Fusion: true }) text.AppendLine("技嘉 RGB Fusion / GCC  ·  正在运行");
            if (state is { MysticLight: true }) text.AppendLine("MSI Mystic Light  ·  正在运行");
            foreach (string program in UsbPrograms(state?.OtherUsb ?? UsbOwner.None))
                text.Append(program).AppendLine("  ·  正在运行");
            if (state is { SteelSeries: true }) text.AppendLine("SteelSeries GG / Engine  ·  正在运行");
            if (background.Trcc) text.AppendLine("TRCC  ·  正在运行");
        }
        return text.ToString().TrimEnd();
    }

    internal static string Mode(OutputKind kind) => kind switch
    {
        OutputKind.Auto => "自动连接", OutputKind.Aura => "ASUS Aura USB",
        OutputKind.AuraAddressable => "华硕独立 ARGB（实验）",
        OutputKind.AuraSdk => "ASUS Aura SDK", OutputKind.Colorful => "七彩虹 iGame",
        OutputKind.Nvidia => "NVIDIA 灯区",
        OutputKind.Ene => "ENE 内存直连",
        OutputKind.Fusion => "技嘉 USB（实验）",
        OutputKind.Mystic => "微星 Mystic Light USB（实验）",
        OutputKind.Nzxt => "NZXT HUE 2 / RGB 2023（实验）",
        OutputKind.Kraken => "NZXT Kraken X3 / Z3（实验）",
        OutputKind.Wled => "WLED 局域网（实验）",
        OutputKind.Polychrome => "华擎 Polychrome USB（实验）",
        OutputKind.Corsair => "海盗船 Lighting Node / Commander Pro（实验）",
        OutputKind.Chroma => "雷蛇 Chroma USB（实验）",
        OutputKind.Logitech => "罗技 LIGHTSYNC USB（实验）",
        OutputKind.UniHub => "联力 SL V2 灯控（实验）",
        OutputKind.Wooting => "Wooting RGB 键盘（实验）",
        OutputKind.Keychron => "Keychron VIA 键盘（实验）",
        OutputKind.SteelSeries => "赛睿鼠标直连（实验）",
        OutputKind.OpenRgb => "OpenRGB SDK", OutputKind.Windows => "Windows 动态照明", _ => "仅预览"
    };

    private static string State(ConnectionState state) => state switch
    {
        ConnectionState.Preview => "仅预览", ConnectionState.Searching => "正在检查",
        ConnectionState.Ready => "已连接", ConnectionState.Paused => "已暂停", _ => "未连接"
    };

    internal static string Category(DeviceClass kind) => kind switch
    {
        DeviceClass.Motherboard => "主板", DeviceClass.Graphics => "显卡", DeviceClass.Strip => "灯带或接口",
        DeviceClass.Memory => "内存", DeviceClass.Peripheral => "外设", DeviceClass.Cooler => "散热器",
        DeviceClass.Keyboard => "键盘", DeviceClass.Mouse => "鼠标", DeviceClass.Mousemat => "鼠标垫",
        DeviceClass.Headset => "耳机", DeviceClass.HeadsetStand => "耳机架", DeviceClass.Gamepad => "手柄",
        DeviceClass.Light => "灯具", DeviceClass.Speaker => "音箱", DeviceClass.Virtual => "虚拟设备",
        DeviceClass.Storage => "存储设备", DeviceClass.Case => "机箱", DeviceClass.Microphone => "麦克风",
        DeviceClass.Accessory => "配件", DeviceClass.Keypad => "小键盘", DeviceClass.Laptop => "笔记本",
        DeviceClass.Monitor => "显示器", _ => "其他设备"
    };

    private static string Clean(string input)
    {
        if (input.Contains('\\') || input.Contains('/') || input.Contains('@')) return "—";
        return new string(input.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(96).ToArray());
    }
}
