using System.Net.Http;
using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

internal enum LogArea
{
    Session, Settings, Tray, Lighting, Display, OpenRgbFile, PawnIoFile, OpenRgbDownload, PawnIoDownload,
    OpenRgbImport, PawnIoImport, OpenRgbSetup, PawnIoSetup, Engine, Sdk, Headers, OpenRgbService, PawnIoService, Extract,
    Transport, Skipped, Reconnect, HeaderTest, ScreenReconnect, ScreenImport, Control, Mode, ScreenMedia, ScreenWrite,
    SdkInventory, MoreSkipped, Receiver
}

internal enum LogState
{
    Start, Ok, Closed, Paused, Missing, Bundled, Cached, CheckFailed, Cancelled, Timeout,
    Network, Interrupted, Http, Access, Disk, Busy, Error, Unavailable, Searching, Preview, Stopped, Changing,
    Partial, Written, Disabled, Dark, Trcc, Colors, Skipped, Applied, Enumerated
}

// Never accept a message, device descriptor, exception string or file path in the log.
internal readonly record struct LogEvent(LogArea Area, LogState State, int Code = 0, int Devices = -1, int Skipped = -1,
    OutputKind? Source = null, int SdkVersion = 0, OutputFault? Fault = null, SkipCause? Cause = null,
    DeviceClass Category = DeviceClass.Other, Reason? Decision = null)
{
    internal static LogEvent Package(LogArea area, PackageState package) => new(area, package switch
    {
        PackageState.Bundled => LogState.Bundled, PackageState.Downloaded => LogState.Cached,
        PackageState.Missing => LogState.Missing, _ => LogState.CheckFailed
    });

    internal static LogEvent Service(LogArea area, OutputFactory.ServiceState state) => new(area, state switch
    {
        OutputFactory.ServiceState.Running => LogState.Ok, OutputFactory.ServiceState.Stopped => LogState.Stopped,
        OutputFactory.ServiceState.Absent => LogState.Missing, OutputFactory.ServiceState.Changing => LogState.Changing,
        _ => LogState.Unavailable
    });

    internal static LogEvent Failure(LogArea area, Exception error, bool cancelled = false)
    {
        if (error is HttpRequestException { StatusCode: { } status }) return new(area, LogState.Http, (int)status);
        if (area == LogArea.Sdk) return new(area, LogState.Error, Fault: OutputFault.From(error, OutputStage.Connect));
        if (error is DeviceBusyException { Problem: not OutputProblem.Busy })
            return new(area, LogState.Paused, Fault: OutputFault.From(error, OutputStage.Conflict));
        return new(area, error switch
        {
            OperationCanceledException => cancelled ? LogState.Cancelled : LogState.Timeout,
            System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => LogState.Cancelled,
            HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } => LogState.Interrupted,
            HttpRequestException or HttpIOException or System.Net.Sockets.SocketException => LogState.Network,
            FileNotFoundException => LogState.Missing,
            InvalidDataException => LogState.CheckFailed,
            UnauthorizedAccessException => LogState.Access,
            DeviceBusyException => LogState.Busy,
            IOException when area is LogArea.OpenRgbDownload or LogArea.PawnIoDownload or LogArea.PawnIoImport
                or LogArea.OpenRgbImport or LogArea.Settings or LogArea.Extract => LogState.Disk,
            _ => LogState.Error
        }, error is System.ComponentModel.Win32Exception win ? win.NativeErrorCode : error.HResult);
    }

    private static LogState Status(ConnectionState state) => state switch
    {
        ConnectionState.Ready => LogState.Ok, ConnectionState.Preview => LogState.Preview,
        ConnectionState.Paused => LogState.Paused, ConnectionState.Searching => LogState.Searching,
        _ => LogState.Unavailable
    };

    internal static LogEvent Connection(DeviceReport report) => new(LogArea.Lighting,
        report.State == ConnectionState.Ready && (report.Skipped.Count != 0 ||
            report.Sources.Any(s => s.State != ConnectionState.Ready)) ? LogState.Partial : Status(report.State),
        Devices: report.Devices.Count, Skipped: report.Skipped.Count, Fault: report.Fault);

    internal static LogEvent Transport(SourceStatus source) => new(LogArea.Transport,
        source.State == ConnectionState.Ready ? LogState.Written : Status(source.State),
        Devices: source.Devices, Skipped: source.Skipped, Source: source.Kind,
        SdkVersion: source.SdkVersion, Fault: source.Fault);

    internal static IEnumerable<LogEvent> Probe(int version, IReadOnlyList<LightDevice> devices, IReadOnlyList<SkippedLight> skipped)
    {
        yield return new(LogArea.Sdk, LogState.Enumerated, Devices: devices.Count, Skipped: skipped.Count, SdkVersion: version);
        foreach (var group in devices.GroupBy(device => device.Category))
            yield return new(LogArea.SdkInventory, LogState.Enumerated, Devices: group.Count(), Category: group.Key);
        foreach (var entry in Skips(skipped, OutputKind.OpenRgb)) yield return entry;
    }

    private const int MaxGroups = 16; // Keep a single large scan from flushing the journal or flooding the pipe.
    internal static IEnumerable<LogEvent> Skips(IEnumerable<SkippedLight> skipped, OutputKind? source)
    {
        int groups = 0, other = 0;
        foreach (var group in skipped.GroupBy(s => (s.Device.Category, s.Cause, s.Code)))
        {
            if (++groups > MaxGroups) { other += group.Count(); continue; }
            yield return new(LogArea.Skipped, LogState.Skipped, group.Key.Code, Skipped: group.Count(),
                Source: source, Cause: group.Key.Cause, Category: group.Key.Category);
        }
        if (other != 0) yield return new(LogArea.MoreSkipped, LogState.Skipped, Skipped: other);
    }
}

// Dispatcher-owned. The tray keeps events when the panel is closed. No timer or per-frame IO.
internal sealed class DiagnosticLog
{
    internal const int Capacity = 80;
    private readonly long _started = Environment.TickCount64;
    private readonly Queue<(long Milliseconds, LogEvent Event)> _items = new(Capacity);
    private LogEvent? _last;

    internal void Add(LogEvent entry)
    {
        if (_last == entry || !Enum.IsDefined(entry.Area) || !Enum.IsDefined(entry.State)) return;
        if (_items.Count == Capacity) _items.Dequeue();
        _items.Enqueue((Environment.TickCount64 - _started, entry));
        _last = entry;
    }

    internal void Connection(DeviceReport before, DeviceReport report)
    {
        var summary = LogEvent.Connection(report);
        if (summary != LogEvent.Connection(before) || _items.Count == 0 || before.Sources.Count == 0) Add(summary);
        foreach (var previous in before.Sources)
            if (!report.Sources.Any(s => s.Kind == previous.Kind))
                Add(new(LogArea.Transport, LogState.Closed, Source: previous.Kind));
        int offset = 0;
        bool changed = !before.Skipped.SequenceEqual(report.Skipped);
        foreach (var source in report.Sources)
        {
            var previous = before.Sources.FirstOrDefault(s => s.Kind == source.Kind);
            if (source != previous) Add(LogEvent.Transport(source));
            if (source.Skipped > 0 && (changed || source.Skipped != previous?.Skipped))
                foreach (var entry in LogEvent.Skips(report.Skipped.Skip(offset).Take(source.Skipped), source.Kind))
                    Add(entry);
            offset += source.Skipped;
        }
        if (changed && offset < report.Skipped.Count)
            foreach (var entry in LogEvent.Skips(report.Skipped.Skip(offset), null)) Add(entry);
    }

    private static string Label(LogArea area) => area switch
    {
        LogArea.Session => "会话", LogArea.Settings => "保存配置", LogArea.Tray => "托盘",
        LogArea.Lighting => "灯光连接", LogArea.Display => "水冷屏", LogArea.OpenRgbFile => "OpenRGB 文件",
        LogArea.PawnIoFile => "PawnIO 文件", LogArea.OpenRgbDownload => "下载 OpenRGB",
        LogArea.PawnIoDownload => "下载 PawnIO", LogArea.OpenRgbImport => "导入 OpenRGB",
        LogArea.PawnIoImport => "导入 PawnIO", LogArea.OpenRgbSetup => "OpenRGB 安装向导",
        LogArea.PawnIoSetup => "PawnIO 安装向导", LogArea.Engine => "扩展引擎", LogArea.Sdk => "检查 SDK",
        LogArea.Headers => "配置灯口", LogArea.OpenRgbService => "OpenRGB 服务",
        LogArea.PawnIoService => "PawnIO 驱动", LogArea.Extract => "准备引擎文件",
        LogArea.Reconnect => "重新连接灯光", LogArea.HeaderTest => "测试灯口",
        LogArea.ScreenReconnect => "重新连接水冷屏", LogArea.ScreenImport => "导入屏幕媒体",
        LogArea.ScreenMedia => "读取屏幕媒体", LogArea.ScreenWrite => "写入水冷屏",
        LogArea.Mode => "输出方式", LogArea.Control => "灯光状态", LogArea.Receiver => "重发赛睿灯效", _ => "其他"
    };

    private static string Label(LogState state) => state switch
    {
        LogState.Start => "开始", LogState.Ok => "正常", LogState.Closed => "已关闭",
        LogState.Paused => "暂停", LogState.Missing => "未找到", LogState.Bundled => "离线包已校验",
        LogState.Cached => "缓存已校验", LogState.CheckFailed => "校验失败", LogState.Cancelled => "已取消",
        LogState.Timeout => "超时", LogState.Network => "网络错误", LogState.Interrupted => "传输中断",
        LogState.Http => "HTTP", LogState.Access => "访问被拒绝", LogState.Disk => "文件读写失败",
        LogState.Busy => "占用中", LogState.Unavailable => "不可用", LogState.Searching => "检测中",
        LogState.Preview => "仅预览", LogState.Stopped => "未运行", LogState.Changing => "切换中",
        LogState.Partial => "部分连接", LogState.Written => "已写入", LogState.Disabled => "未开启",
        LogState.Dark => "已熄灭", LogState.Trcc => "已让出给 TRCC", LogState.Colors => "分色",
        LogState.Enumerated => "已枚举", _ => "失败"
    };

    internal static void Append(StringBuilder text, LogEvent item)
    {
        if (item.Area == LogArea.Mode) text.Append("输出方式  ");
        if (item.Area == LogArea.SdkInventory)
        {
            text.Append($"检查 SDK  {HardwareSummary.Category(item.Category)} × {item.Devices}");
            return;
        }
        if (item.Area == LogArea.MoreSkipped)
        {
            text.Append($"另有 {item.Skipped} 个跳过项未展开");
            return;
        }
        if (item.Source is { } source) text.Append(HardwareSummary.Mode(source));
        else if (item.Area != LogArea.Skipped) text.Append(Label(item.Area));
        if (item.SdkVersion is >= 1 and <= 6) text.Append($" v{item.SdkVersion}");
        if (item.Cause is { } cause)
        {
            text.Append($"  跳过 {HardwareSummary.Category(item.Category)} × {item.Skipped}  ");
            text.Append(SkippedLight.Explain(cause, item.Code));
            if (cause == SkipCause.LampUnavailable && item.Code != 0) text.Append($"  0x{item.Code:X8}");
            return;
        }
        if (item.Decision is { } reason) { text.Append("  ").Append(DiagnosticSnapshot.Decision(reason)); return; }
        if (item.State != LogState.Applied) text.Append("  ").Append(Label(item.State));
        if (item.Code != 0) text.Append(item.State == LogState.Http ? $" {item.Code}" : $" 0x{item.Code:X8}");
        if (item.Devices >= 0) text.Append($"  灯区 {item.Devices}");
        if (item.Skipped >= 0) text.Append($"  跳过 {item.Skipped}");
        if (item.Fault is { } fault) DiagnosticSnapshot.AppendFault(text, fault);
    }

    internal string Format(Session? session = null)
    {
        var text = new StringBuilder()
            .AppendLine($"Luma RGB {typeof(App).Assembly.GetName().Version?.ToString(3)}  ·  Windows {Environment.OSVersion.Version.Build} x64")
            .AppendLine("脱敏日志  ·  时间从本次启动算起");
        if (session != null)
        {
            DiagnosticSnapshot.AppendCurrent(text, session, Environment.TickCount64 - _started);
            text.AppendLine().AppendLine($"事件记录  ·  最近 {_items.Count} 条");
        }
        foreach (var (ms, item) in _items)
        {
            text.Append($"+{ms / 1000}.{ms % 1000:000}s  ");
            Append(text, item);
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }
}

internal sealed partial class Session
{
    private readonly DiagnosticLog _log = new();

    internal void Record(LogEvent entry)
    {
        if (_client == null) _log.Add(entry);
        else _client.Send(new(PanelOp.Record) { Event = entry });
    }

    internal Task<string> ReadLogAsync() => _client?.ReadLogAsync() ?? Task.FromResult(LocalLog());
    internal Task<string> ReadOutputValuesAsync() => _client?.ReadLogAsync(outputValues: true)
        ?? Task.FromResult(OutputValues());
    internal string OutputValues() => AdapterReport.LightValues(Report, Screen.LastTransfer);
    internal HidShape? DisplayHid => Screen.Connected ? _client?.DisplayHid ?? Screen.LastTransfer?.Hid : null;
    internal string LocalLog() => _log.Format(this);
}
