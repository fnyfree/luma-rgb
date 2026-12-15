using System.Net.Http;
using System.Text;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

internal enum LogArea
{
    Session, Settings, Tray, Lighting, Display, OpenRgbFile, PawnIoFile, OpenRgbDownload, PawnIoDownload,
    OpenRgbImport, PawnIoImport, OpenRgbSetup, PawnIoSetup, Engine, Sdk, Headers, OpenRgbService, PawnIoService, Extract
}

internal enum LogState
{
    Start, Ok, Closed, Paused, Missing, Bundled, Cached, CheckFailed, Cancelled, Timeout,
    Network, Interrupted, Http, Access, Disk, Busy, Error, Unavailable, Searching, Preview, Stopped, Changing
}

// Never accept a message, device descriptor, exception string or file path in the log.
internal readonly record struct LogEvent(LogArea Area, LogState State, int Code = 0, int Devices = -1, int Skipped = -1)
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
        return new(area, error switch
        {
            OperationCanceledException => cancelled ? LogState.Cancelled : LogState.Timeout,
            System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => LogState.Cancelled,
            HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } => LogState.Interrupted,
            HttpRequestException or HttpIOException or System.Net.Sockets.SocketException => LogState.Network,
            InvalidDataException => LogState.CheckFailed,
            UnauthorizedAccessException => LogState.Access,
            DeviceBusyException => LogState.Busy,
            IOException when area is LogArea.OpenRgbDownload or LogArea.PawnIoDownload or LogArea.PawnIoImport
                or LogArea.OpenRgbImport or LogArea.Settings or LogArea.Extract => LogState.Disk,
            _ => LogState.Error
        }, error is System.ComponentModel.Win32Exception win ? win.NativeErrorCode : error.HResult);
    }

    internal static LogEvent Connection(DeviceReport report) => new(LogArea.Lighting, report.State switch
    {
        ConnectionState.Ready => LogState.Ok, ConnectionState.Preview => LogState.Preview,
        ConnectionState.Paused => LogState.Paused, ConnectionState.Searching => LogState.Searching,
        _ => LogState.Unavailable
    }, Devices: report.Devices.Count, Skipped: report.Skipped.Count);
}

// Dispatcher-owned. The tray keeps events when the panel is closed. No timer or per-frame IO.
internal sealed class DiagnosticLog
{
    internal const int Capacity = 80;
    private readonly long _started = Environment.TickCount64;
    private readonly Queue<(long Seconds, LogEvent Event)> _items = new(Capacity);
    private LogEvent? _last;

    internal void Add(LogEvent entry)
    {
        if (_last == entry || !Enum.IsDefined(entry.Area) || !Enum.IsDefined(entry.State)) return;
        if (_items.Count == Capacity) _items.Dequeue();
        _items.Enqueue(((Environment.TickCount64 - _started) / 1000, entry));
        _last = entry;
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
        LogArea.PawnIoService => "PawnIO 驱动", LogArea.Extract => "准备引擎文件", _ => "其他"
    };

    private static string Label(LogState state) => state switch
    {
        LogState.Start => "开始", LogState.Ok => "正常", LogState.Closed => "已关闭",
        LogState.Paused => "暂停", LogState.Missing => "未找到", LogState.Bundled => "离线包已校验",
        LogState.Cached => "缓存已校验", LogState.CheckFailed => "校验失败", LogState.Cancelled => "已取消",
        LogState.Timeout => "超时", LogState.Network => "网络错误", LogState.Interrupted => "传输中断",
        LogState.Http => "HTTP", LogState.Access => "访问被拒绝", LogState.Disk => "文件读写失败",
        LogState.Busy => "占用中", LogState.Unavailable => "不可用", LogState.Searching => "检测中",
        LogState.Preview => "仅预览", LogState.Stopped => "未运行", LogState.Changing => "切换中", _ => "失败"
    };

    internal string Format()
    {
        var text = new StringBuilder()
            .AppendLine($"Luma RGB {typeof(App).Assembly.GetName().Version?.ToString(3)}  ·  Windows {Environment.OSVersion.Version.Build} x64")
            .AppendLine("脱敏日志  ·  本次启动后的秒数");
        foreach (var (seconds, item) in _items)
        {
            text.Append($"+{seconds}s  {Label(item.Area)}  {Label(item.State)}");
            if (item.Code != 0) text.Append(item.State == LogState.Http ? $" {item.Code}" : $" 0x{item.Code:X8}");
            if (item.Devices >= 0) text.Append($"  灯区 {item.Devices}");
            if (item.Skipped >= 0) text.Append($"  跳过 {item.Skipped}");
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

    internal Task<string> ReadLogAsync() => _client?.ReadLogAsync() ?? Task.FromResult(_log.Format());
    internal string LocalLog() => _log.Format();
}
