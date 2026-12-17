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
            text.AppendLine("水冷屏  ·  需要 PM 51、53 或 58，240 × 320 RGB565。");
        if (machine.SteelSeries.Length > 0)
        {
            text.AppendLine("赛睿  ·  核对接收器、HID 接口、外设唤醒状态和 Windows 动态照明。");
            if (machine.SteelSeries.Any(port => SteelSeriesUsb.Direct(port.Product)))
            {
                text.AppendLine("  直连条件  ·  单个兼容接收器、接口 3、厂商灯控通道，退出 GG 后唤醒鼠标。");
                if (settings?.Output == OutputKind.Auto)
                    text.AppendLine(settings.DirectSteelSeries ? "  已允许接收器直连。" : "  实验性接收器直连已关闭。");
            }
        }
        if (status != null) text.AppendLine($"SignalRGB 服务  {HardwareSummary.ServiceLabel(status.SignalService)}");
    }

    internal static string GpuHint(DisplayAdapter card) => card.IsColorful
        ? "核对 iGame 控制器响应和独占状态。" : (card.Device & 0xFFFF) switch
        {
            0x10DE => "检查 NVIDIA 驱动提供的可写灯区，或核对厂商同步接口。",
            0x1002 => "如使用 ARGB 同步线，请检查对应主板灯口。独立灯区需匹配板卡厂商和 SDK。",
            _ => "请确认板卡厂商、子系统型号和灯控接口。"
        };

    private static bool KnownFirmware(string value) =>
        EneLayout.Known(value) ||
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
                $"每帧 {TrccProtocol.FrameBytes / TrccProtocol.Block} 份  ·  每组最多 {sent.GroupSize} 份");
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
            text.Append($"  ·  {light.LedCount} 颗");
            if (light.Id == "ene-77") text.Append("  ·  共享灯区");
            if (light.ArgbPort is >= 1 and <= 4) text.Append($"  ·  ARGB 接口 {light.ArgbPort}");
            if (light.ControllerFirmware is { } version && KnownFirmware(version)) text.Append($"  ·  固件 {version}");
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
            if (skipped != null) text.Append("  ·  已跳过");
            else if (light.Command?.Read() is { } command)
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
}
