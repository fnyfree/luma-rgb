using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

internal static class HardwareSummary
{
    internal const string AuraDark = "华硕 Aura · 工作状态灯效已关闭";
    internal const string AuraRecovery = "在 Armoury Crate → 灯效 & Aura Sync → Aura 灯效中选「恒亮」，再恢复原输出。此设置可能影响下次开机。";

    internal sealed record Background(OutputFactory.EnvironmentState Controllers,
        OutputFactory.ServiceState SignalService, bool Trcc);

    internal static string DisplayName(LightDevice device, Inventory? machine, DeviceReport? report)
    {
        if (device.MemoryAddress is not byte address) return device.Name;
        string title = device.Name;
        // SMBIOS slots cannot be matched to an I²C address. Only attach a common model
        // label when every populated DIMM agrees and all are represented in the SDK.
        if (title == "ENE DRAM" && machine?.Memory is { Length: > 0 } modules &&
            report?.Devices.Count(d => d.MemoryAddress.HasValue) == modules.Length &&
            modules.All(m => m.Part == modules[0].Part && m.Standard == modules[0].Standard &&
                m.Manufacturer.Equals("Gloway", StringComparison.OrdinalIgnoreCase)))
            title = $"光威 {modules[0].Standard}";
        return $"{title}  ·  0x{address:X2}";
    }

    internal static Background? Inspect()
    {
        try
        {
            var state = OutputFactory.Inspect();
            return new(state, OutputFactory.Service("SignalRgb.Service"), OutputFactory.Controllers().Trcc);
        }
        catch (Exception e) when (e is DeviceBusyException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException) { return null; }
    }

    // Explicitly compose the fields to share. Device paths, serials, SDK-provided names, free-form
    // errors and user settings can contain identifying data and are never copied into the report.
    internal static string Describe(Inventory? machine, DeviceReport report, OutputKind output,
        Background? background = null, bool companion = false)
    {
        var version = typeof(App).Assembly.GetName().Version?.ToString(3);
        var edition = OutputFactory.Compact ? "精简版" : "便携版";
        var text = new StringBuilder().AppendLine($"Luma RGB {version}  ·  {edition}")
            .AppendLine($"Windows {Environment.OSVersion.Version.Build}  ·  x64")
            .AppendLine($"模式  {Mode(output)}  ·  {State(report.State)}  ·  {report.Devices.Count} 个已连接灯区");
        if (machine != null)
        {
            text.AppendLine();
            if (machine.Board.Length > 0) text.AppendLine($"主板  {Clean(machine.Board)}");
            if (machine.Aura) text.AppendLine("发现 ASUS Aura USB 接口");
            foreach (var group in machine.Memory.GroupBy(m => (m.Manufacturer, m.Part, m.Standard, m.Capacity)))
            {
                var m = group.Key;
                text.AppendLine($"内存  {Clean(m.Manufacturer)} {Clean(m.Part)} {m.Standard}  {group.Count()} × {m.Capacity}");
            }
            foreach (var gpu in machine.Adapters)
                text.AppendLine($"显卡  {Clean(gpu.Name)}  {gpu.Device & 65535:X4}:{gpu.Device >> 16:X4}  {gpu.Subsystem & 65535:X4}:{gpu.Subsystem >> 16:X4}");
        }
        text.AppendLine();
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
        foreach (var board in report.Devices.Where(d => d.Headers.Length > 0))
        {
            var sizes = string.Join("、", board.Headers.Select(h => $"{h.Number} 号 {h.Count}"));
            text.AppendLine($"华硕 ARGB  ·  灯珠数  ·  {sizes}");
        }
        if (background != null)
        {
            var state = background.Controllers;
            text.AppendLine().AppendLine("灯控程序与服务");
            var signal = state.Signal ? "主程序运行中" : background.SignalService == OutputFactory.ServiceState.Running
                ? "仅后台服务运行中" : "主程序未运行";
            text.AppendLine($"SignalRGB  ·  {signal}");
            if (state.Lighting)
            {
                text.AppendLine(state.IdleGroup
                    ? "ASUS LightingService  ·  运行中  ·  同步组已关闭"
                    : "ASUS LightingService  ·  运行中");
                if (state.Aura == AuraPreset.Dark)
                    text.AppendLine(AuraDark);
                else if (state.Aura == AuraPreset.Static)
                    text.AppendLine("华硕 Aura  ·  工作状态预设  ·  恒亮");
            }
            if (state.OpenRgb)
                text.AppendLine(companion ? "OpenRGB  ·  Luma 扩展引擎运行中" :
                    state.OpenRgbService ? "OpenRGB  ·  系统服务运行中" : "OpenRGB  ·  外部引擎运行中");
            if (state.IGame) text.AppendLine("iGame Center  ·  正在运行");
            if (background.Trcc) text.AppendLine("TRCC  ·  正在运行");
        }
        return text.ToString().TrimEnd();
    }

    internal static string Mode(OutputKind kind) => kind switch
    {
        OutputKind.Auto => "自动连接", OutputKind.Aura => "ASUS Aura USB",
        OutputKind.AuraSdk => "ASUS Aura SDK", OutputKind.Colorful => "七彩虹 iGame",
        OutputKind.Nvidia => "NVIDIA 灯区",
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
