using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Service = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.Windows.Services;

// Two independent, allow-listed views. Neither view issues HID/SMBus commands,
// opens an SDK session or copies a free-form string from SMBIOS or a vendor app.
internal static class AdapterReport
{
    internal static void Requirements(StringBuilder text, Inventory machine, HardwareSummary.Background? status,
        DeviceReport? report, Preferences? settings = null, bool packaged = false)
    {
        text.AppendLine().AppendLine("适配检查");
        var apps = status?.Controllers;
        if (settings?.Output == OutputKind.Preview) text.AppendLine("仅预览  ·  当前已暂停设备输出。");
        if (apps?.Signal == true) text.AppendLine("优先释放  ·  完全退出 SignalRGB 后重新连接。");
        if (machine.Aura)
        {
            var board = report?.Sources.Any(s => s.Kind == OutputKind.Aura && s.Devices > 0) == true
                ? "Aura USB" : apps?.OpenRgb == true ? "OpenRGB SDK" :
                apps is { Lighting: true, IdleGroup: false } ? "Aura SDK" : "Aura USB";
            text.Append("华硕  ·  ").Append(board)
                .AppendLine("  ·  需要可用的工作状态灯效、ARGB 长度和色序。");
        }
        if (machine.HasAddressable)
        {
            text.AppendLine("华硕独立 ARGB  ·  需单个兼容控制器，核对灯口长度、色序和 HID 报告。");
            if (settings?.Output == OutputKind.Auto)
                text.AppendLine(machine.Aura ? "  优先使用主板 Aura USB。" : settings.DirectAddressable
                    ? "  已允许独立灯口直连。" : "  实验性独立灯口直连已关闭。");
        }
        if (machine.IsMsi)
        {
            bool reserved = report?.Skipped.Any(s => s.Cause == SkipCause.ReservedMsi) == true;
            text.AppendLine(reserved ? "微星  ·  已保留原厂控制。" :
                "微星  ·  核对主板布局、JARGB / JRAINBOW 对应插口与灯珠数。");
            if (apps?.MysticLight == true) text.AppendLine("  已检测到 Mystic Light，请保留一个主板控制来源。");
            if (machine.CommonMystic && MysticProtocol.PortCount(machine.Board) != 0)
                text.AppendLine(settings?.MysticEnabled == true
                    ? "  USB 直连需 FF00:0001、0x50 / 0x51、直控模式和非零灯珠数。"
                    : "  匹配微星 761 系列，USB 直连已关闭。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Chroma))
        {
            text.AppendLine("雷蛇  ·  核对型号、接口号、91 字节特征报告和固件回执。");
            if ((apps?.OtherUsb & UsbOwner.Chroma) == UsbOwner.Chroma) text.AppendLine("  请先退出雷云和 Chroma SDK。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Nzxt))
        {
            text.AppendLine("NZXT  ·  需 HUE 2 或 RGB 2023 灯口响应和已连接的配件。");
            if ((apps?.OtherUsb & UsbOwner.Nzxt) == UsbOwner.Nzxt) text.AppendLine("  请先退出 CAM 和 liquidctl。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Kraken))
        {
            text.AppendLine("NZXT Kraken  ·  X3 需灯环和标志分区，Z3 需外接配件。");
            if ((apps?.OtherUsb & UsbOwner.Kraken) == UsbOwner.Kraken) text.AppendLine("  请先退出 CAM 和 liquidctl。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Logitech))
        {
            text.AppendLine("罗技  ·  需有线 HID++ 8070 或 8071 接口和可用静态色。保留原有控制模式。");
            if ((apps?.OtherUsb & UsbOwner.Logitech) == UsbOwner.Logitech) text.AppendLine("  请先退出 G HUB、LGS 和 Options+。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.UniHub))
        {
            text.AppendLine("联力 SL V2  ·  MI_01，输出报告 0xE0。按接线填写各口风扇数，0 跳过该口。");
            if ((apps?.OtherUsb & UsbOwner.UniHub) == UsbOwner.UniHub) text.AppendLine("  请先退出 L-Connect。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Wooting))
        {
            text.AppendLine("Wooting  ·  需 FF55 多报告接口、RGB 初始化回执和输出报告 5。");
            if ((apps?.OtherUsb & UsbOwner.Wooting) == UsbOwner.Wooting) text.AppendLine("  请先退出 Wootility。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Keychron))
        {
            text.AppendLine("Keychron  ·  有线 VIA 12 / 13，FF60:61，RGB Matrix 通道 3，需预先选常亮。");
            if ((apps?.OtherUsb & UsbOwner.Keychron) == UsbOwner.Keychron) text.AppendLine("  请先退出 VIA、Vial 和 Launcher。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Polychrome))
        {
            text.AppendLine("华擎  ·  需灯口表、色序、有效灯区与各区回执。");
            if ((apps?.OtherUsb & UsbOwner.Polychrome) == UsbOwner.Polychrome) text.AppendLine("  请先退出 Polychrome。");
        }
        if (machine.LightingUsb.Any(p => LightingPort.Owner(p) == UsbOwner.Corsair))
        {
            text.AppendLine("海盗船  ·  需正确的固件回执和每口灯珠数。");
            if ((apps?.OtherUsb & UsbOwner.Corsair) == UsbOwner.Corsair) text.AppendLine("  请先退出 iCUE 和 liquidctl。");
        }
        if (machine.LightingUsb.Any(p => p is { Vendor: 0x048D, Product: 0x5702 or 0x5711 }))
        {
            text.AppendLine("技嘉  ·  核对 USB 版本、D_LED / ARGB_V2 插口与灯珠数。");
            if (settings?.Output == OutputKind.Auto)
                text.AppendLine(settings.DirectFusion ? "  已允许匹配的主板直连。" : "  实验性主板直连已关闭。");
        }
        if (machine.Memory.Length != 0)
        {
            text.Append("内存  ·  ").Append(string.Join("、", machine.Memory.GroupBy(m => m.Standard)
                .Select(group => $"{group.Key} × {group.Count()}"))).Append("  ·  ");
            int count = report?.Devices.Count(d => d.Category == DeviceClass.Memory) ?? 0;
            if (count > 0) text.AppendLine($"已连接 {count} 个灯区");
            else if (settings?.Output == OutputKind.Preview) text.AppendLine("仅预览");
            else if (settings?.Output == OutputKind.OpenRgb || settings?.Output is null or OutputKind.Auto && apps?.OpenRgb == true)
                text.AppendLine("检查本机 SDK 是否列出内存灯区。");
            else if (settings?.Output == OutputKind.AuraSdk || settings?.Output == OutputKind.Auto &&
                apps is { Lighting: true, IdleGroup: false })
                text.AppendLine("检查 Aura SDK 的内存灯区与同步组。");
            else if (settings?.Output is not (null or OutputKind.Auto or OutputKind.Ene))
                text.AppendLine("当前输出方式未选择内存。");
            else if (packaged) text.AppendLine("当前版本不提供驱动直连。");
            else if (settings is { Output: OutputKind.Auto, DirectMemory: false }) text.AppendLine("ENE 直连已关闭。");
            else if (!EneMemory.SupportedSlots(machine.Memory)) text.AppendLine("直连需要 1–4 条 DDR4 / DDR5。");
            else if (status?.PawnService == Service.Absent) text.AppendLine("ENE 直连缺少 PawnIO 驱动。");
            else if (status?.Evidence?.Library is { } lib && lib != PawnLibrary.Verified)
                text.AppendLine($"PawnIO {ControlEvidence.LibraryLabel(lib)}，请核对 x64 安装版本。");
            else if (apps != null && OutputFactory.MemoryConflict(apps, false)) text.AppendLine("检测到可能冲突的灯控，请检查内存同步设置。");
            else if (!PawnBus.Elevated) text.AppendLine("ENE 直连需要以管理员身份启动 Luma。");
            else text.AppendLine("检查主 SMBus、ENE 签名、固件与灯珠数量。");
        }
        int unspecified = report?.Devices.Count(d => d.Category == DeviceClass.Graphics && d.PciDevice == null) ?? 0;
        foreach (var card in machine.Adapters.Where(c => !c.IsIntegrated).OrderByDescending(c => c.IsColorful).Take(8))
        {
            if (report?.Devices.Any(d => d.PciDevice == card.Device) == true || unspecified-- > 0) continue;
            text.AppendLine("独立显卡  ·  " + GpuHint(card));
        }
        if (machine.LightingUsb.Any(p => p is { Vendor: 0x0416, Product: 0x5302 }))
            text.AppendLine("水冷屏  ·  RGB565 需 PM 36 / 0、51、52 / 0、53 或 58，宽屏 JPEG 需 PM 128 / 1。");
        if (machine.SteelSeries.Length > 0)
        {
            text.AppendLine("赛睿  ·  核对接收器、HID 接口、外设唤醒状态和 Windows 动态照明。");
            if (machine.SteelSeries.Any(port => SteelSeriesUsb.Direct(port.Product)))
            {
                text.AppendLine("  直连条件  ·  单个兼容接收器、接口 3、厂商灯控通道，退出 GG 后唤醒鼠标。");
                if (settings?.Output == OutputKind.Auto)
                    text.AppendLine(settings.DirectSteelSeries ? "  已允许接收器直连。" : "  实验性接收器直连已关闭。");
            }
            if (machine.SteelSeries.Any(port => SteelSeriesUsb.Extra(port.Product)))
            {
                text.AppendLine("  扩展鼠标直连要求接口 3、FFC0:0001 和 65 字节输入输出。请退出 GG。");
                if (settings?.Output == OutputKind.Auto)
                    text.AppendLine((settings.DirectUsb & UsbLighting.SteelExtra) != 0
                        ? "  已允许扩展鼠标直连。" : "  扩展鼠标直连已关闭。");
            }
        }
        if (status != null) text.AppendLine($"SignalRGB 服务  {HardwareSummary.ServiceLabel(status.SignalService)}");
    }

    internal static string GpuHint(DisplayAdapter card) => card.IsColorful
        ? "核对 iGame 控制器响应和独占状态。" : (card.Device & 0xFFFF) switch
        {
            0x10DE => "检查 NVIDIA 驱动提供的可写灯区，或核对厂商同步接口。",
            0x1002 when card.Device == 0x75501002 && card.Subsystem == 0x88111EAE =>
                "若为带灯的 Mercury 磁吸版，请核对 ARGB 同步线和对应的主板灯口。接线同步时，显卡随灯口变色。",
            0x1002 => "如使用 ARGB 同步线，请检查对应主板灯口。独立灯区需匹配板卡厂商和 SDK。",
            _ => "请确认板卡厂商、子系统型号和灯控接口。"
        };

    private static bool KnownFirmware(string value, OutputKind? kind) =>
        EneLayout.Known(value) ||
        kind == OutputKind.Chroma && value.Length == 12 && value.StartsWith("Chroma-", StringComparison.Ordinal) && value[9] == '.' &&
            value.AsSpan(7, 2).IndexOfAnyExcept("0123456789ABCDEF") < 0 &&
            value.AsSpan(10, 2).IndexOfAnyExcept("0123456789ABCDEF") < 0 ||
        kind == OutputKind.Corsair && value.Length is >= 5 and <= 11 && value.Split('.') is [var a, var b, var c] &&
            ValidByte(a) && ValidByte(b) && ValidByte(c) ||
        value.Length == 12 && value.StartsWith("ITE-", StringComparison.Ordinal) && value[4..].All(char.IsAsciiHexDigit) ||
        value.Length == 15 && value.StartsWith("AULA", StringComparison.Ordinal) &&
        char.IsAsciiDigit(value[4]) && value[5] == '-' && value[10] == '-' &&
        value[6..10].All(char.IsAsciiLetterOrDigit) && value[11..].All(char.IsAsciiHexDigit);

    internal static async Task<string> WithInterfacesAsync(Inventory? machine, string lightValues,
        Preferences settings, LightingState state, HidShape? screen = null)
    {
        string details = Compose(machine, lightValues, settings, state);
        // The optional collection runs only after opt-in. Read an existing
        // local layout and OS descriptors. Never poll devices or input events.
        using var limit = new CancellationTokenSource(1500);
        var token = limit.Token;
        try
        {
            string previous = await Task.Run(SavedControllerLayout.Read, token).WaitAsync(token).ConfigureAwait(false);
            if (previous.Length != 0) details += Environment.NewLine + previous;
            if (machine?.LightingUsb.Length is not > 0) return details;
            var shapes = await Task.Run(() => AuraHid.LightingMetadata(token, screen), token)
                .WaitAsync(token).ConfigureAwait(false);
            return WithInterfaces(details, shapes, machine.LightingUsb);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { return details + Environment.NewLine + "部分适配参数暂不可读"; }
    }

    private static bool ValidByte(string text) => text.Length is >= 1 and <= 3 &&
        text.All(char.IsAsciiDigit) && byte.TryParse(text, out _);

    internal static string WithInterfaces(string details, UsbInterface[] interfaces, UsbModel[]? known = null)
    {
        if (interfaces.Length == 0 && known is not { Length: > 0 }) return details;
        var text = new StringBuilder(details).AppendLine().AppendLine("HID 接口  ·  输入 / 输出 / 特征报告长度（字节）");
        var groups = interfaces.Take(64).ToLookup(item => item.Model);
        var controllers = groups.Select(g => g.Key).Union(known ?? []).Take(64);
        foreach (var usb in controllers)
        {
            var ports = groups[usb];
            text.AppendLine($"  {usb.Vendor:X4}:{usb.Product:X4}");
            foreach (var port in ports)
            {
                var shape = port.Shape;
                text.Append("    ");
                if (port.Interface is { } number) text.Append($"MI_{number:X2}  ·  ");
                if (shape.FromScreen) text.Append("来自当前水冷屏连接  ·  ");
                if (port.Collections > 1) text.Append($"相同描述 × {port.Collections}  ·  ");
                if (shape.Error != 0) text.AppendLine($"描述不可读（代码 {shape.Error}）");
                else text.AppendLine($"用途 {shape.Page:X4}:{shape.Usage:X4}" +
                    $"  ·  {shape.Input} / {shape.Output} / {shape.Feature}");
                if (shape is { Error: 0, Fields: { } fields })
                {
                    text.AppendLine($"    特征字段（位宽 × 个数）  {fields.Description}");
                    if (shape is { Page: 0xFF00, Usage: 1 } && usb is { Vendor: 0x0DB0, Product: 0x0076 })
                    {
                        if (fields.ZoneEffects && fields.PixelFields)
                            text.AppendLine("    同时有分区灯效和逐灯字段。若板载灯熄灭，请保留微星控制，并核对 SDK 的板载灯区和灯口长度。");
                        else if (fields.ZoneEffects)
                            text.AppendLine("    有分区灯效字段。请核对 Mystic Light 中启用的灯区。");
                        else if (fields.PixelFields)
                            text.AppendLine("    有逐灯字段。请核对 SDK 是否列出板载灯区和已接线的灯口。");
                    }
                    else if (shape.Page == 0xFF00 && usb.Vendor == 0x1462 && fields.LegacySettings)
                        text.AppendLine("    有微星配置字段。请核对 MS 板号与 SDK 返回的接口布局。");
                }
            }
            if (HidProfile.For(usb) is { } required)
            {
                int matching = ports.Where(port => required.Matches(port)).Sum(port => port.Collections);
                text.Append("    直连要求  ");
                if (required.Interface is { } mi) text.Append($"MI_{mi:X2}  ·  ");
                text.Append($"用途 {required.Page:X4}:{required.Usage:X4}");
                if (required.Input != null) text.Append($"  ·  输入 {required.Input}");
                if (required.Output != null) text.Append($"  ·  输出 {required.Output}");
                if (required.Feature != null) text.Append($"  ·  特征 {required.Feature}");
                text.AppendLine(matching switch
                {
                    0 when ports.Any(p => p.Shape.Error != 0) => "  ·  暂无法核对",
                    0 => "  ·  未找到匹配描述",
                    1 => "  ·  描述匹配",
                    _ => $"  ·  {matching} 个描述匹配，请核对连接数量"
                });
            }
            else if (usb.Vendor == ChromaProtocol.Vendor && ChromaProtocol.Find(usb.Product) is { } model)
            {
                int matches = ports.Where(port => port.Interface == model.Interface &&
                    ChromaOutput.Suitable(model, port.Shape)).Sum(port => port.Collections);
                text.AppendLine($"    直连要求  MI_{model.Interface:X2}  ·  特征 91  ·  通道 {model.Led}  ·  描述匹配 {matches} 个");
            }
            else if (LightingPort.Owner(usb) is { } owner && owner != UsbOwner.None)
            {
                (Func<HidShape, bool> match, string requirement) = owner switch
                {
                    UsbOwner.Mystic => ((Func<HidShape, bool>)MysticOutput.Suitable,
                        "FF00:0001  ·  64 / 64 / 761  ·  需核对两组报告和灯口模式 9"),
                    UsbOwner.Nzxt or UsbOwner.Kraken => (NzxtOutput.Suitable, "厂商用途  ·  64 / 64  ·  0x21 03 灯口信息"),
                    UsbOwner.Polychrome => (PolychromeOutput.Suitable, "厂商用途  ·  65 / 65  ·  灯区配置"),
                    UsbOwner.Corsair => (CorsairOutput.Suitable, "厂商用途  ·  17 / 65  ·  固件版本"),
                    _ => throw new InvalidOperationException()
                };
                int matches = ports.Where(item => match(item.Shape)).Sum(item => item.Collections);
                text.Append($"    直连要求  {requirement}");
                text.AppendLine(matches switch
                {
                    0 when ports.Any(p => p.Shape.Error != 0) => "  ·  暂无法核对",
                    0 => "  ·  未找到匹配描述",
                    1 => "  ·  描述匹配",
                    _ => $"  ·  {matches} 个描述匹配，请核对连接数量"
                });
                if (owner == UsbOwner.Mystic && matches != 1)
                    text.AppendLine("    使用原厂控制或检查 OpenRGB SDK 的主板灯区。");
            }
            else if (usb.Vendor == 0x1038) text.AppendLine("    当前型号未加入直连，请检查 Windows 动态照明或 OpenRGB SDK。");
            else if (usb.Vendor is 0x0DB0 or 0x1462 or 0x26CE)
                text.AppendLine("    使用原厂控制或检查 OpenRGB SDK 的主板灯区。");
        }
        return text.ToString().TrimEnd();
    }

    internal static string Details(Inventory? machine, DeviceReport report, Preferences settings, LightingState state) =>
        Compose(machine, LightValues(report), settings, state);

    private static string Compose(Inventory? machine, string lightValues, Preferences settings, LightingState state)
    {
        var text = new StringBuilder().AppendLine("适配参数（已手动附带）");
        text.AppendLine($"场景色 {state.Scene.Color} / {state.Scene.Secondary}  ·  " +
            $"有效亮度 {state.Level}%  ·  速度 {state.Scene.Speed}%");
        text.AppendLine($"Aura USB 每口 {settings.HeaderLeds} 颗  ·  色序 {settings.Order}" +
            $"  ·  SDK 本机端口 {settings.SdkPort}");
        if (machine != null)
        {
            if (MsiHeaders.CommonModel(machine.Board, 4) || MsiHeaders.CommonModel(machine.Board, 5) ||
                GigabyteHeaders.Product(machine.Board) != 0)
                text.AppendLine($"主板  {machine.Board}");
            foreach (var model in machine.LightingUsb)
            {
                text.AppendLine($"USB  {model.Vendor:X4}:{model.Product:X4}");
                var candidate = model.Vendor == FusionProtocol.Vendor
                    ? GigabyteHeaders.Candidate(machine.Board, model.Product)
                    : MsiHeaders.Candidate(machine.Board, model.Vendor, model.Product);
                if (candidate != null)
                    text.AppendLine("  SDK 候选布局（依次）  " + string.Join(" / ", candidate.Select(z =>
                        z.Number == 0 ? z.Name + "（固定）" : z.Name)));
                else if (model is { Vendor: 0x0DB0, Product: 0x0076 } or
                    { Vendor: FusionProtocol.Vendor, Product: 0x5702 or 0x5711 })
                    text.AppendLine("  缺少匹配的主板布局，请补充主板完整型号和修订版。");
            }
            foreach (var gpu in machine.Adapters.Take(8))
                text.AppendLine($"PCI  {gpu.Device & 0xffff:X4}:{gpu.Device >> 16:X4}" +
                    $"  ·  子系统 {gpu.Subsystem & 0xffff:X4}:{gpu.Subsystem >> 16:X4}");
            foreach (var group in machine.Memory.GroupBy(m => (m.Standard, m.Megabytes)).Take(8))
                text.AppendLine($"{group.Key.Standard}  ·  {group.Count()} × {group.Key.Megabytes} MiB");
            if (machine.Memory.Length > 0)
                text.AppendLine("总线候选  " + (PawnBus.Chipset() switch
                {
                    MemoryChipset.Amd => "PIIX4", MemoryChipset.Intel => "i801", _ => "未知"
                }) + "  ·  需要 PawnIO " + ComponentStore.Driver.Version + " x64");
        }
        if (lightValues.Length > 0) text.AppendLine(lightValues);
        if (settings.Screen.Enabled)
        {
            var s = settings.Screen;
            text.AppendLine($"水冷屏  ·  亮度 {s.Brightness}%  ·  旋转 {s.Angle}°  ·  " +
                $"刷新 {s.UpdateSeconds}s  ·  播放 {s.SpeedPercent}%  ·  随灯开关{(s.FollowPower ? "开" : "关")}");
            if (s.DirectCpu) text.AppendLine("CPU 温度偏好  ·  优先直读  ·  需要桌面版、管理员权限和已运行的 PawnIO");
        }
        return text.ToString().TrimEnd();
    }

    // Format the devices and the most recent successful values together in
    // the owner process. Neither live controller objects nor colors are part
    // of the normal report sent to the panel.
    internal static string LightValues(DeviceReport report, ScreenTransfer? screen = null)
    {
        var text = new StringBuilder();
        if (screen is { } sent)
            text.AppendLine($"水冷屏上次传输  ·  PM {sent.Model} / SUB {sent.Variant}  ·  " +
                $"{(sent.Model == 128 ? "本帧" : "每帧")} {sent.Blocks} 份  ·  每组最多 {sent.GroupSize} 份");
        if (report.Devices.Count == 0 && report.Skipped.Count == 0) return text.ToString().TrimEnd();
        if (report.Devices.FirstOrDefault(d => d.MemoryTiming != null)?.MemoryTiming?.Last is { Transfers: > 0 } batch)
            text.AppendLine($"内存总线  ·  混合等待 {PawnWait.Mode}  ·  " +
                (batch.Precise ? "1 ms 计时请求成功" : "系统默认计时") +
                $"  ·  上次传输 {batch.Transfers} 笔  ·  {batch.ElapsedMs:F1} ms");
        text.AppendLine("灯区参数  ·  最近成功提交给接口的值");
        int shown = 0;
        DiagnosticSnapshot.VisitDevices(report, null, (label, light, skipped, kind) =>
        {
            if (++shown > 256) return;
            text.Append(label);
            if (kind is { } source) text.Append($"  ·  {HardwareSummary.Mode(source)}");
            if (light.UniformColor && light.DirectUsb != null) text.Append("  ·  统一调色");
            else text.Append($"  ·  {light.LedCount} 颗");
            if (light.Id == "ene-77") text.Append("  ·  共享灯区");
            if (light.ArgbPort is >= 1 and <= 4) text.Append($"  ·  ARGB 接口 {light.ArgbPort}");
            if (light.ControllerFirmware is { } version && KnownFirmware(version, kind)) text.Append($"  ·  固件 {version}");
            if (kind == OutputKind.Ene && light.ControllerFirmware is { } firmware &&
                EneLayout.Match(firmware, light.LedCount) is { } layout)
                text.Append($"  ·  颜色缓冲区 0x{layout.First:X4}  ·  RBG");
            if (light.MemoryAddress is >= 0x70 and <= 0x77) text.Append($"  ·  SMBus 0x{light.MemoryAddress:X2}");
            if (light.WindowsLamp is { Vendor: > 0 } lamp)
                text.Append($"  ·  VID:PID {lamp.Vendor:X4}:{lamp.Product:X4}");
            else if (light.SteelSeriesProduct is { } product) text.Append($"  ·  USB 1038:{product:X4}");
            if (light.WindowsLamp?.IntervalMs is int interval)
                text.Append($"  ·  动态照明最短间隔 {interval} ms");
            if (light.Headers.Length > 0)
                foreach (var header in light.Headers.Take(12))
                    text.Append($"  ·  {HardwareSummary.Connector(light, header)} {header.Count}/{header.Maximum}");
            var submitted = light.Command?.Read();
            if (light.DirectUsb is { } usb)
                AppendUsb(text, usb, kind, light.LedCount,
                    skipped == null && submitted is { Kind: CommandKind.Color } last ? last.Color : null);
            if (skipped != null) text.Append("  ·  已跳过");
            else if (submitted is { } command)
            {
                var color = command.Color;
                text.Append(command.Kind switch
                {
                    CommandKind.VerifiedBuffer => $"  ·  {color}（缓冲区回读一致）",
                    CommandKind.Brightness => $"  ·  亮度 {command.Brightness}%",
                    CommandKind.PartialColor => $"  ·  启用分区 {color}，关闭分区 #000000",
                    CommandKind.HeaderTest => "  ·  灯口测试帧",
                    CommandKind.Color => $"  ·  {color}",
                    _ => "  ·  暂无成功提交"
                });
            }
            else text.Append("  ·  暂无提交记录");
            text.AppendLine();
        });
        if (shown > 256) text.AppendLine($"另有 {shown - 256} 项未展开");
        return text.ToString().TrimEnd();
    }

    // Expanded diagnostic only. Values come from the validated adapter
    // profile and one atomic snapshot of the accepted color, never the raw
    // device report, a peripheral name, or the current desired color.
    internal static void AppendUsb(StringBuilder text, UsbLightProfile profile, OutputKind? source,
        int count, Rgb? last)
    {
        var owner = LightingPort.Owner(new UsbModel(profile.Vendor, profile.Product));
        if (owner == UsbOwner.None || source is { } kind && owner != kind.ClaimedBy()) return;
        int port = profile.Port;
        string? detail = owner switch
        {
            UsbOwner.Mystic when port is >= 0 and <= 4 && count is > 0 and <= 240 =>
                $"0x51 · 模式 9 · {new MysticProtocol.Port((byte)port, (byte)count).Label} · RGB",
            UsbOwner.Nzxt or UsbOwner.Kraken when port > 0 && port <= NzxtProtocol.Channels(profile.Product) =>
                $"灯口 {port} · 通道位 0x{1 << (port - 1):X2} · GRB",
            UsbOwner.Corsair when port > 0 && port <= CorsairProtocol.Ports(profile.Product) &&
                count is > 0 and <= CorsairProtocol.Limit =>
                $"灯口 {port} · 每色 {(count + CorsairProtocol.Chunk - 1) / CorsairProtocol.Chunk} 包 · RGB 分量",
            UsbOwner.Polychrome when port is >= 0 and <= 7 =>
                $"0x10 · 灯区 {port} · {(profile.SwapRedGreen ? "RGB" : "GRB")}",
            UsbOwner.UniHub when port is >= 1 and <= 4 && count is > 0 and <= 96 && count % UniHubProtocol.LedsPerFan == 0 =>
                $"灯口 {port} · {count / UniHubProtocol.LedsPerFan} 把风扇 · 0xE0 · RBG",
            UsbOwner.Chroma when ChromaProtocol.Find(profile.Product) is { } model && port == model.Led =>
                $"MI_{model.Interface:X2} · 事务 0x{model.Transaction:X2} · 灯区 {model.Led} · RGB",
            UsbOwner.Logitech when port is >= 0 and <= 7 && profile.HidPlus.Valid && profile.StaticIndex < 16 =>
                $"HID++ 80{profile.HidPlus.Page:X2} · 功能 {profile.HidPlus.Index} · 灯区 {port} · 常亮索引 {profile.StaticIndex}",
            UsbOwner.Keychron when profile.ViaVersion is 12 or 13 =>
                $"VIA {profile.ViaVersion} · 通道 3 · 常亮",
            UsbOwner.Wooting => "报告 5 · 6 × 21 · RGB565",
            _ => null
        };
        if (detail == null) return;
        text.Append($"  ·  USB {profile.Vendor:X4}:{profile.Product:X4}  ·  {detail}");
        if (last is not { } color) return;
        if (owner == UsbOwner.Wooting) text.Append($" 0x{WootingProtocol.Pack(color):X4}");
        else if (owner == UsbOwner.Keychron)
        {
            var hs = KeychronProtocol.HueSat(color);
            if (color == Rgb.Black) text.Append(" · V 0");
            else text.Append($" · HSV {hs.Hue}/{hs.Saturation}/{Math.Max(color.R, Math.Max(color.G, color.B))}");
        }
    }
}
