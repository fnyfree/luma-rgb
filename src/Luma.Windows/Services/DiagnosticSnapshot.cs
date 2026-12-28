using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

// Build this view only on demand. The live report already contains the topology.
// Never pass a device name, settings string, scene, rule, error or id to the writer.
internal static class DiagnosticSnapshot
{
    internal static string SensorStatus(MonitorSample sample)
    {
        static string Present(int? value) => value.HasValue ? "有" : "缺";
        return $"CPU 温度 {Present(sample.CpuTemp)} / 占用 {Present(sample.CpuUsage)}" +
            $"  ·  显卡温度 {Present(sample.GpuTemp)} / 占用 {Present(sample.GpuUsage)}";
    }

    // Only well-known provider flags. Never interpolate sensor strings,
    // measurements, GPU names or paths from shared memory.
    internal static string SensorProviders(MonitorSample sample)
    {
        var names = new List<string>(5);
        if (sample.Afterburner) names.Add("MSI Afterburner");
        if (sample.Nvml) names.Add("NVIDIA NVML");
        if (sample.Adl) names.Add("AMD ADL");
        if (sample.HwInfo) names.Add("HWiNFO");
        if (sample.CoreTemp) names.Add("Core Temp");
        if (sample.CpuDirect == MemoryChipset.Amd) names.Add("PawnIO · AMD Tctl");
        if (sample.CpuDirect == MemoryChipset.Intel) names.Add("PawnIO · Intel 封装温度");
        return string.Join("、", names);
    }

    internal static string Decision(Reason reason) => reason switch
    {
        Reason.PoweredOff => "总开关已关", Reason.ScheduledOff => "定时关灯", Reason.Locked => "锁屏关灯",
        Reason.Idle => "空闲调节", Reason.Schedule => "按计划", Reason.ManualOverride => "临时覆盖计划",
        _ => "手动"
    };

    internal static void AppendFault(StringBuilder text, OutputFault fault)
    {
        var stage = fault.Stage switch
        {
            OutputStage.Routing => "选择接口", OutputStage.Conflict => "检查占用",
            OutputStage.Connect => "连接", OutputStage.Enumerate => "枚举", _ => "写入"
        };
        var problem = fault.Problem switch
        {
            OutputProblem.NoDevices => "没有可用灯区",
            OutputProblem.AllSkipped => "控制器全部跳过",
            OutputProblem.Busy => "设备忙或控制权未释放",
            OutputProblem.SignalRgb => "SignalRGB 正在运行，退出后自动恢复",
            OutputProblem.OpenRgb => "OpenRGB 正在运行，请切换为自动连接",
            OutputProblem.Aura => "等待华硕灯效接口释放",
            OutputProblem.IGame => "iGame Center 正在运行",
            OutputProblem.DetectFailed => "无法核对灯控程序",
            OutputProblem.SdkScanning => "OpenRGB 正在重新枚举",
            OutputProblem.SdkHandover => "正在移交 OpenRGB 控制权",
            OutputProblem.Access => "访问被拒绝",
            OutputProblem.Timeout => "响应超时",
            OutputProblem.BatchTimeout => "批量应答超时，切换为逐个写入",
            OutputProblem.Refused => "连接被拒绝，请在「硬件扩展」检查 SDK 接口",
            OutputProblem.Disconnected => "连接中断",
            OutputProblem.Protocol => "返回数据格式异常",
            OutputProblem.Io => "设备读写失败",
            OutputProblem.SdkMissing => "未检测到 Aura SDK",
            OutputProblem.SdkRegistration => "Aura SDK 注册不完整",
            OutputProblem.Rejected => "全部调色请求被拒绝",
            OutputProblem.DriverMissing => "未安装 PawnIO 驱动",
            OutputProblem.DriverStopped => "PawnIO 驱动未运行",
            OutputProblem.DriverVersion => "PawnIO 用户组件校验失败",
            OutputProblem.MemoryModule => "内置总线模块未通过校验或加载失败",
            OutputProblem.MemoryAccess => "内存直连需要以管理员身份启动",
            OutputProblem.MemoryBus => "内存灯控传输失败",
            OutputProblem.MemoryUnsupported => "未匹配内存总线、固件或灯珠布局",
            OutputProblem.MemoryReadback => "内存灯控缓冲区回读不一致",
            OutputProblem.MemoryConflict => "内存总线忙或有其他灯控",
            OutputProblem.Fusion => "RGB Fusion 或 GCC 正在运行",
            OutputProblem.SteelSeries => "检测到 SteelSeries GG / Engine，接收器直连已暂停",
            OutputProblem.ReceiverAsleep => "未收到接收器颜色确认，请唤醒鼠标后重新连接",
            _ => "操作失败"
        };
        text.Append($"  {stage}  ·  {problem}");
        if (fault.Code != 0) text.Append(fault.Code > 0 ? $"  代码 {fault.Code}" : $"  0x{fault.Code:X8}");
        if (fault.RetrySeconds > 0) text.Append($"  重试间隔 {fault.RetrySeconds}s");
    }

    internal static void AppendCurrent(StringBuilder text, Session session, long age)
    {
        var settings = session.Settings;
        var state = session.State;
        var report = session.Report;
        // Offline and online ZIPs deliberately share the same executable.
        // Only the panel has the results of the component check.
        text.AppendLine().Append($"当前状态  ·  +{age / 1000}s  ·  ");
        if (session.IsPackaged) text.Append("商店版  ·  ");
        text.AppendLine(HardwareSummary.Mode(settings.Output));
        if (session.Desktop is { } desktop)
        {
            var control = session.DesktopPaused ? "桌面已断开，暂停输出" : "本地桌面独占";
            var launch = desktop.TookOver ? "已接管普通权限进程" : desktop.Tray ? "托盘启动" : "手动启动";
            text.AppendLine($"控制权  ·  {control}  ·  {(desktop.Elevated ? "管理员" : "普通权限")}  ·  {launch}");
        }
        DiagnosticLog.Append(text, LogEvent.Connection(report));
        text.AppendLine();
        session.History.Append(text, session.DataFolder);
        OutputHistory.AppendSettings(text, session.LegacyEngineRequested, settings.Excluded, report);
        text.AppendLine($"输出设置  ·  Aura USB 每口 {settings.HeaderLeds} 颗  ·  色序 {settings.Order}" +
            $"  ·  排除项 {settings.Excluded.Length}  ·  {(settings.OffOnExit ? "退出时关灯" : "退出时不发送关灯指令")}");
        text.AppendLine($"自动化  ·  定时{(settings.ScheduleEnabled ? "开启" : "关闭")}" +
            $"  ·  空闲{(settings.IdleEnabled ? $"{settings.IdleMinutes} 分钟后 {settings.IdleBrightness}%" : "关闭")}" +
            $"  ·  {(settings.LockOff ? "锁屏时关灯" : "锁屏时保持原状")}");
        text.AppendLine().Append($"灯效  {Labels.EffectName(state.Scene.Effect)}  ·  亮度 {state.Level}%  ·  {Decision(state.Reason)}");
        if (state.Animated)
        {
            text.Append($"  ·  速度 {state.Scene.Speed}%");
            var interval = Session.HardwareInterval(state, report.Devices, settings.Excluded);
            if (interval > TimeSpan.Zero)
            {
                int window = session.HeaderTest == HeaderPhase.None
                    ? Session.BreathWindow(state, report.Devices, settings.Excluded) : 0;
                if (window > 0)
                    text.Append($"  ·  主板更新周期 {window} ms  ·  其他逐灯设备自适应采样");
                else if (state.Scene.Effect == Effect.Breathe && interval.TotalMilliseconds < 100)
                {
                    var (fast, slow) = Effects.BreathRange(state.Scene, state.Level, interval);
                    text.Append(fast == slow ? $"  ·  目标采样间隔 {fast.TotalMilliseconds:0} ms" :
                        $"  ·  自适应采样 {fast.TotalMilliseconds:0}–{slow.TotalMilliseconds:0} ms");
                }
                else text.Append($"  ·  目标采样间隔 {interval.TotalMilliseconds:0} ms");
            }
            else text.Append("  ·  无启用灯区，动画输出暂停");
        }
        if (state.IsLit && !state.Animated && state.ColorAt(0) == Rgb.Black) text.Append("  ·  输出为黑色");
        if (session.HeaderTest != HeaderPhase.None) text.Append(session.HeaderTest == HeaderPhase.Colors
            ? "  ·  灯口分色测试" : "  ·  灯口熄灭测试");
        text.AppendLine();
        if (session.SaveProblem != null) text.AppendLine("配置  有未保存的更改");
        if (session.TrayWarning != null) text.AppendLine("托盘  图标不可用");
        if (session.Engine?.Running == true) text.AppendLine("Luma 扩展引擎  运行中");
        if (settings.MysticEnabled)
            text.AppendLine("主板策略  ·  已选择微星 USB 直连，跳过 OpenRGB 主板写入");
        else if (settings.PreserveMsiBoard == true || session.Engine?.PreservingMsi == true)
            text.AppendLine("主板策略  ·  由微星控制，跳过 OpenRGB 主板写入");
        else if (settings.PreserveMsiBoard == false) text.AppendLine("主板策略  ·  已允许 OpenRGB 接管微星主板");
        else if (session.Engine?.Running == true) text.AppendLine("主板策略  ·  本次引擎默认跳过微星共用 USB 接口");
        if (settings.OpenRgbMemoryOnly && settings.Output == OutputKind.Auto) text.AppendLine("已允许 OpenRGB 仅接管内存");
        if ((settings.DirectUsb & UsbLighting.Nzxt) != 0) text.AppendLine("已允许 NZXT HUE 2 / RGB 2023 灯口直连");
        if ((settings.DirectUsb & UsbLighting.Kraken) != 0) text.AppendLine("已允许 NZXT Kraken 灯口直连");
        if (settings.WledAddress != null) text.AppendLine("WLED  ·  已配置局域网单播，UDP 21324");
        if ((settings.DirectUsb & UsbLighting.Chroma) != 0) text.AppendLine("已允许雷蛇 Chroma USB 直连");
        if ((settings.DirectUsb & UsbLighting.Logitech) != 0) text.AppendLine("已允许罗技 LIGHTSYNC USB 直连");
        if ((settings.DirectUsb & UsbLighting.Wooting) != 0) text.AppendLine("已允许 Wooting RGB 多报告直连");
        if ((settings.DirectUsb & UsbLighting.Keychron) != 0) text.AppendLine("已允许 Keychron VIA 常亮调色");
        if ((settings.DirectUsb & UsbLighting.UniHub) != 0)
        {
            var fans = settings.UniFans;
            text.AppendLine($"已允许联力 SL V2 灯控  ·  各口风扇数 {fans.First} / {fans.Second} / {fans.Third} / {fans.Fourth}");
        }
        if ((settings.DirectUsb & UsbLighting.SteelExtra) != 0) text.AppendLine("已允许赛睿扩展鼠标直连");
        if ((settings.DirectUsb & UsbLighting.Polychrome) != 0) text.AppendLine("已允许华擎 Polychrome USB 直连");
        if ((settings.DirectUsb & UsbLighting.Corsair) != 0)
            text.AppendLine($"已允许海盗船灯口直连  ·  每口 {settings.CorsairLeds} 颗");
        if (!session.IsPackaged && settings.Output is OutputKind.Auto or OutputKind.Ene)
        {
            string policy = settings.Output == OutputKind.Ene ? "仅内存" : settings.DirectMemory switch
            {
                null => "自动匹配", true => "手动启用", false => "已关闭"
            };
            var admin = session.Desktop?.Elevated ?? PawnBus.Elevated;
            int zones = report.Sources.Where(source => source.Kind == OutputKind.Ene &&
                source.State == ConnectionState.Ready).Sum(source => source.Devices);
            text.AppendLine($"内存直连  ·  {policy}  ·  {(admin ? "管理员" : "普通权限")}  ·  ENE 已连接 {zones} 区");
        }
        AppendDevices(text, report, settings.Excluded);
        var face = settings.Screen.Face switch
        {
            ScreenFace.Picture => "图片", ScreenFace.Clock => "时钟",
            ScreenFace.Motion => session.Screen.Clip?.IsGif == true ? "GIF" : "动态画面", _ => "监控"
        };
        text.AppendLine();
        DiagnosticLog.Append(text, session.Screen.Diagnostic ?? new(LogArea.Display,
            settings.Screen.Enabled ? LogState.Searching : LogState.Disabled));
        if (settings.Screen.Enabled)
        {
            text.Append($"  ·  {face}  ·  亮度 {settings.Screen.Brightness}%");
            if (session.ScreenFrames is > 0 and var frames)
                text.Append($"  ·  累计发送 {frames} 帧（含 {Math.Min(frames, session.ScreenRepeats)} 帧保活）");
            if (settings.Screen.FollowPower && !state.IsLit) text.Append("  ·  跟随关灯");
            if (settings.Screen.Face == ScreenFace.Motion && session.ClipPaused) text.Append("  ·  已暂停播放");
        }
        else if (session.Screen.Diagnostic is { State: not LogState.Disabled }) text.Append("  ·  开关已关");
        text.AppendLine();
        if (settings.Screen.Enabled && (settings.Screen.Face == ScreenFace.Monitor ||
            settings.Screen.Overlay && settings.Screen.Face is ScreenFace.Picture or ScreenFace.Motion) &&
            session.Screen.Diagnostic is { State: LogState.Written })
        {
            text.AppendLine($"  每 {settings.Screen.UpdateSeconds} 秒采样  ·  {SensorStatus(session.Screen.Sensors)}");
            var providers = SensorProviders(session.Screen.Sensors);
            if (providers.Length > 0) text.AppendLine($"  监控接口  ·  {providers}");
            if (settings.Screen.DirectCpu && session.Screen.Sensors.CpuDirect == MemoryChipset.Unknown)
                text.AppendLine("  CPU 直读未返回温度  ·  请核对管理员权限、PawnIO 与处理器型号。");
        }
        if (settings.Screen.Enabled && session.ScreenTransfers?.Timing() is { } framesTiming)
            text.AppendLine($"  最近 {framesTiming.Count} 次屏幕传输（含保活）  ·  间隔中位数 {framesTiming.MedianMs:F1} ms" +
                $"  ·  间隔 P95 {framesTiming.P95Ms:F1} ms  ·  USB 耗时 P95 {framesTiming.WriteP95Ms:F1} ms");
    }

    // Both the default and expanded reports use the same order and local names.
    // A skipped board may precede a connected one in the same category.
    internal static void VisitDevices(DeviceReport report, Action<SourceStatus>? onSource,
        Action<string, LightDevice, SkippedLight?, OutputKind?> onDevice)
    {
        int connected = 0, skipped = 0;
        var groups = new Dictionary<DeviceClass, int>();
        void Add(LightDevice light, SkippedLight? skip, OutputKind? kind)
        {
            int n = groups[light.Category] = groups.GetValueOrDefault(light.Category) + 1;
            onDevice($"{HardwareSummary.Category(light.Category)} #{n}", light, skip, kind);
        }
        void NextSkipped(OutputKind? kind)
        {
            var item = report.Skipped[skipped++];
            Add(item.Device, item, kind);
        }
        foreach (var source in report.Sources)
        {
            onSource?.Invoke(source);
            for (int n = 0; n < source.Skipped && skipped < report.Skipped.Count; n++) NextSkipped(source.Kind);
            for (int n = 0; n < source.Devices && connected < report.Devices.Count; n++)
                Add(report.Devices[connected++], null, source.Kind);
        }
        while (connected < report.Devices.Count) Add(report.Devices[connected++], null, null);
        while (skipped < report.Skipped.Count) NextSkipped(null);
    }

    internal static void AppendDevices(StringBuilder text, DeviceReport report, string[] excluded)
    {
        int shown = 0;
        void AddTiming(OutputActivity activity, string indent)
        {
            if (activity.Timing() is { } timing)
                text.AppendLine($"{indent}最近 {timing.Count} 次动态输出  ·  间隔中位数 {timing.MedianMs:F1} ms" +
                    $"  ·  间隔 P95 {timing.P95Ms:F1} ms  ·  写入耗时 P95 {timing.WriteP95Ms:F1} ms");
        }
        void AddDevice(string label, LightDevice light, SkippedLight? skip, OutputKind? kind)
        {
            if (++shown > 256) return;
            text.Append($"  {label}  ·  ");
            if (light.ArgbPort is >= 1 and <= 4) text.Append($"ARGB 接口 {light.ArgbPort}  ·  ");
            if (skip != null)
            {
                text.Append("跳过  ·  ").Append(SkippedLight.Explain(skip.Cause, skip.Code));
                if (skip.Cause == SkipCause.LampUnavailable && skip.Code != 0) text.Append($"  0x{skip.Code:X8}");
            }
            else
            {
                text.Append(ZoneSelection.Muted(light.Id, excluded) ? "已单独关闭" : "已启用");
                if (light.LedCount > 0 && !(light.UniformColor && light.DirectUsb != null))
                    text.Append($"  ·  {light.LedCount} 颗灯珠");
                if (light.UniformColor) text.Append(kind == OutputKind.OpenRgb
                    ? $"  ·  统一调色（模式间隔 {OpenRgbOutput.ModeIntervalMs} ms）" : "  ·  统一调色");
                if (light.Sections.Length > 0)
                {
                    text.Append($"  ·  {light.Sections.Length} 个分区");
                    var off = light.Sections.Select((s, i) => excluded.Contains(s.Id) ? i + 1 : 0).Where(i => i > 0).ToArray();
                    if (off.Length > 0) text.Append($"  ·  分区 {string.Join("、", off)} 已关闭");
                }
            }
            if (light.SteelSeriesProduct != null || light.Detail.Equals("SteelSeries", StringComparison.OrdinalIgnoreCase))
                text.Append("  ·  赛睿");
            if (skip == null && light.Delivery is { } sent) text.Append($"  ·  写入 {sent.Writes} 次");
            text.AppendLine();
            if (skip == null && light.Delivery is { } delivery) AddTiming(delivery, "    ");
            if (skip == null && light.Cadence is { PeriodMs: > 0 } cadence)
                text.AppendLine($"    实测传输建议间隔 {cadence.PeriodMs} ms");
            if (light.Headers.Length > 0)
            {
                text.Append("    灯口长度  ").AppendLine(string.Join("  ·  ", light.Headers.Select(h =>
                    $"{HardwareSummary.Connector(light, h)} = {h.Count} 颗" +
                    (h.Count > 0 && excluded.Contains(h.Section) ? "（已关闭）" : ""))));
            }
            int other = light.UnconfiguredZones - light.Headers.Count(h => h.Count == 0);
            if (other > 0 && skip == null) text.AppendLine($"    另有 {other} 个灯区长度为 0，请核对 OpenRGB 灯珠数。");
        }
        void AddSource(SourceStatus source)
        {
            text.AppendLine();
            DiagnosticLog.Append(text, LogEvent.Transport(source));
            text.AppendLine();
            if (source is { Kind: OutputKind.Ene, State: ConnectionState.Ready, Devices: > 0, Activity.Writes: > 0 })
                text.AppendLine($"  ENE  ·  已核对 {source.Devices} 个内存灯区的首帧缓冲区" +
                    (report.Devices.Any(d => d.Id == "ene-77") ? "  ·  共享地址" : ""));
            if (source.Activity is { } activity)
            {
                if (activity.Writes is > 0 and var writes)
                    text.Append($"  输出完成 {writes} 次  ·  上次完成于 {activity.SinceWriteMs / 1000.0:0.0} 秒前");
                if (activity.Failures is > 0 and var failures) text.Append($"  连接或输出失败 {failures} 次");
                text.AppendLine();
                if (activity.ConnectTime is { } connectedIn)
                {
                    text.Append($"  最近连接耗时 {connectedIn.TotalMilliseconds:F1} ms");
                    if (activity.FirstWriteTime is { } first)
                        text.Append($"  ·  首帧写入 {first.TotalMilliseconds:F1} ms");
                    text.AppendLine();
                }
                AddTiming(activity, "  ");
            }
        }
        VisitDevices(report, AddSource, AddDevice);
        if (shown > 256) text.AppendLine($"  另有 {shown - 256} 项未展开");
    }

    internal static string WithEnvironment(string log, Inventory? machine, HardwareSummary.Background? background,
        DeviceReport? report = null, Preferences? settings = null, bool packaged = false)
    {
        var text = new StringBuilder(log).AppendLine().AppendLine().AppendLine("系统检测");
        if (background is { Engine: not null, Driver: not null })
            text.AppendLine($"最近组件检查  ·  {HardwareSummary.Edition(background)}")
                .AppendLine("  OpenRGB" + HardwareSummary.EngineLabel(background.Engine))
                .AppendLine("  PawnIO" + HardwareSummary.PackageLabel(background.Driver));
        if (machine != null) AdapterReport.Requirements(text, machine, background, report, settings, packaged);
        if (machine != null)
        {
            if (machine.Memory.Length != 0 || machine.Adapters.Length != 0 || machine.Board.Length != 0)
                text.AppendLine($"内存 {machine.Memory.Length} 条  ·  显卡 {machine.Adapters.Length} 张");
            if (machine.Aura) text.AppendLine("主板  ·  已发现 Aura USB");
            if (machine.CommonMystic) text.AppendLine("主板  ·  已发现微星 Mystic Light USB 接口");
            foreach (var port in machine.SteelSeries)
            {
                text.Append(port.Receiver == null ? "赛睿 USB 外设" : "赛睿无线接收器  ·  匹配 OpenRGB 1.1 清单");
                if (port.Receiver != null) text.Append(port.Interface3 ? "  ·  已发现 HID 接口 3" : "  ·  未发现 HID 接口 3");
                text.AppendLine(port.LampArray switch
                {
                    true => "  ·  Windows 已列出灯区", false => "  ·  Windows 未列出灯区", _ => ""
                });
                var direct = background?.Controllers?.OpenRgb == true || background?.OpenRgbService == OutputFactory.ServiceState.Running
                    ? null : settings;
                text.AppendLine("  " + HardwareSummary.SteelStatus(port, report, direct));
            }
        }
        if (background == null) return text.Append("灯控程序与服务状态暂不可读").ToString();
        text.Append("OpenRGB 服务  ").Append(HardwareSummary.ServiceLabel(background.OpenRgbService))
            .Append("  ·  PawnIO  ").AppendLine(HardwareSummary.ServiceLabel(background.PawnService));
        background.Evidence?.Append(text);
        if (background.Controllers is { } apps)
        {
            var running = new List<string>();
            if (apps.Signal) running.Add("SignalRGB");
            if (apps.OpenRgb) running.Add("OpenRGB");
            if (apps.IGame) running.Add("iGame Center");
            if (apps.MysticLight) running.Add("MSI Mystic Light");
            if (apps.Fusion) running.Add("技嘉 RGB Fusion / GCC");
            running.AddRange(HardwareSummary.UsbPrograms(apps.OtherUsb));
            if (apps.SteelSeries) running.Add("SteelSeries GG / Engine");
            if (apps.Lighting) running.Add(apps.IdleGroup ? "ASUS LightingService（同步组已关）" : "ASUS LightingService");
            if (background.Trcc) running.Add("TRCC");
            text.AppendLine("已检测到的灯控程序  " + (running.Count == 0 ? "无" : string.Join("、", running)));
            if (apps.Aura == AuraPreset.Dark)
                text.AppendLine(HardwareSummary.AuraDark).AppendLine(HardwareSummary.AuraRecovery);
        }
        else text.AppendLine("灯控程序状态暂不可读");
        return text.ToString().TrimEnd();
    }
}
