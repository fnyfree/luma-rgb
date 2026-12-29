using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;

namespace Luma.Core.Hardware;

// Keep device-provided strings for the local device page only. A shareable
// diagnostic can reconstruct a known explanation without echoing any of them.
public enum SkipCause
{
    Unknown, Hidden, InactiveHeaders, ZeroLength, AutoSave, NoMode, InvalidDescriptor,
    Rejected, LampUnavailable, NoLights, InvalidLayout, ReservedMsi, MemoryFirmware, MemoryLayout, MemoryProtocol,
    FeatureRejected, DuplicateModel
}

public sealed record SkippedLight(LightDevice Device, string Reason, SkipCause Cause = SkipCause.Unknown, int Code = 0)
{
    public static SkippedLight Known(LightDevice device, SkipCause cause, int code = 0) =>
        new(device, Explain(cause, code), cause, code);

    public static string Explain(SkipCause cause, int code = 0) => cause switch
    {
        SkipCause.Hidden => "已在 OpenRGB 隐藏。需要控制时请在 OpenRGB 取消隐藏。",
        SkipCause.InactiveHeaders => "灯口均未启用。请在「设置灯口」填写已接线接口的灯珠数。",
        SkipCause.ZeroLength => "灯珠数为 0，请先在 OpenRGB 配置长度。",
        SkipCause.ReservedMsi => "已保留微星主板灯光，Luma 不向主板发送颜色或关灯命令。",
        SkipCause.AutoSave => "此模式会自动保存，已避免连续写入。",
        SkipCause.NoMode => "未提供可用的逐灯或整机调色模式。",
        SkipCause.InvalidDescriptor => "设备描述格式不兼容。",
        SkipCause.Rejected => $"OpenRGB 拒绝了调色请求（代码 {code}）。",
        SkipCause.LampUnavailable => "未获 Windows 动态照明控制权，请检查应用优先级。",
        SkipCause.NoLights => "未返回可写入的灯珠。请在 Aura Sync 核对同步设备。",
        SkipCause.InvalidLayout => "灯珠数量超出支持范围。",
        SkipCause.MemoryFirmware => "已识别 ENE 特征，固件尚未适配。",
        SkipCause.MemoryLayout => "已识别 ENE 固件，灯珠数量与已知布局不符。",
        SkipCause.MemoryProtocol => "控制器使用其他内存灯控协议。",
        SkipCause.FeatureRejected => "灯控回执无效或接口正忙，请退出原厂灯控后重新连接。",
        SkipCause.DuplicateModel => "有多个相同的灯控接口，无法区分设备，已跳过该型号。",
        _ => "控制器未提供可用的跳过原因。"
    };
}

public enum OutputStage { Routing, Conflict, Connect, Enumerate, Write }

// One atomic value per live light. This is the last command accepted by
// the transport. No color history, per-frame allocations or panel updates.
internal enum CommandKind : byte { None, Color, VerifiedBuffer, Brightness, PartialColor, HeaderTest }
internal readonly record struct CommandValue(CommandKind Kind, Rgb Color, byte Brightness = 0);

internal sealed class OutputCommand
{
    private int _value;

    internal void Completed(Rgb color, CommandKind kind = CommandKind.Color) =>
        Volatile.Write(ref _value, (int)kind << 24 | color.R << 16 | color.G << 8 | color.B);

    internal void Brightness(byte percent) => Volatile.Write(ref _value, (int)CommandKind.Brightness << 24 | percent);

    internal CommandValue Read()
    {
        int value = Volatile.Read(ref _value);
        var kind = (CommandKind)(value >> 24);
        return kind == CommandKind.Brightness ? new(kind, default, (byte)(value & 255)) :
            new(kind, new((byte)((value >> 16) & 255), (byte)((value >> 8) & 255), (byte)(value & 255)));
    }
}

// One writer per transport. The tray reads these values only on export, without
// dispatching a message, allocating an event or touching a file for each frame.
public sealed class OutputActivity
{
    private long _writes, _failures, _lastWrite;
    private long _lastFrame, _sampleCount;
    private long _connectTicks = -1, _firstWriteTicks = -1;
    // Packed microsecond gap and write latency. One writer, one occasional
    // reader. Snapshot sorting is done only when the user opens the log.
    private readonly long[] _samples = new long[64];
    public long Writes => Volatile.Read(ref _writes);
    public long Failures => Volatile.Read(ref _failures);
    public long SinceWriteMs => Math.Max(0, Environment.TickCount64 - Volatile.Read(ref _lastWrite));
    // One sample per connection, including static colors and a first blackout.
    // Keep these separate from the rolling animation window.
    public TimeSpan? ConnectTime => Duration(Volatile.Read(ref _connectTicks));
    public TimeSpan? FirstWriteTime => Duration(Volatile.Read(ref _firstWriteTicks));
    private static TimeSpan? Duration(long ticks) => ticks < 0 ? null : TimeSpan.FromTicks(ticks);
    internal void Connecting()
    {
        Volatile.Write(ref _connectTicks, -1);
        Volatile.Write(ref _firstWriteTicks, -1);
    }
    internal void Connected(long started) => Volatile.Write(ref _connectTicks, Stopwatch.GetElapsedTime(started).Ticks);
    internal void FirstWrite(long started) => Volatile.Write(ref _firstWriteTicks, Stopwatch.GetElapsedTime(started).Ticks);

    /// <summary>Record a completed transfer. Start times use Stopwatch ticks.</summary>
    public void Written(long started, bool animation) =>
        Written(started, animation, animation ? Stopwatch.GetTimestamp() : 0);

    internal void Written(long started, bool animation, long received)
    {
        long now = animation ? received : 0;
        if (animation && _lastFrame != 0)
        {
            static long Micros(long from, long to) =>
                Math.Clamp(Stopwatch.GetElapsedTime(from, to).Ticks / 10, 0, int.MaxValue);
            long sample = Micros(_lastFrame, now) << 32 | Micros(started, now);
            Volatile.Write(ref _samples[_sampleCount % _samples.Length], sample);
            Volatile.Write(ref _sampleCount, _sampleCount + 1);
        }
        else Volatile.Write(ref _sampleCount, 0);
        _lastFrame = now;
        Volatile.Write(ref _lastWrite, Environment.TickCount64);
        Volatile.Write(ref _writes, _writes + 1);
    }

    public (int Count, double MedianMs, double P95Ms, double WriteP95Ms)? Timing()
    {
        int count = (int)Math.Min(Volatile.Read(ref _sampleCount), _samples.Length);
        if (count < 5) return null;
        Span<int> gaps = stackalloc int[count], writes = stackalloc int[count];
        for (int i = 0; i < count; i++)
        {
            long sample = Volatile.Read(ref _samples[i]);
            gaps[i] = (int)(sample >> 32);
            writes[i] = (int)sample;
        }
        gaps.Sort();
        writes.Sort();
        int p95 = (count * 95 - 1) / 100;
        return (count, gaps[count / 2] / 1000d, gaps[p95] / 1000d, writes[p95] / 1000d);
    }

    internal void Failed()
    {
        _lastFrame = 0;
        Volatile.Write(ref _sampleCount, 0);
        Volatile.Write(ref _failures, _failures + 1);
    }
}

public enum OutputProblem
{
    Unknown, NoDevices, AllSkipped, Busy, SignalRgb, OpenRgb, Aura, IGame, DetectFailed,
    SdkScanning, SdkHandover, Access, Timeout, BatchTimeout, Refused, Disconnected,
    Protocol, Io, SdkMissing, SdkRegistration, Rejected,
    DriverMissing, DriverStopped, DriverVersion, MemoryAccess, MemoryConflict,
    MemoryBus, MemoryModule, MemoryUnsupported, MemoryReadback, Fusion, SteelSeries, ReceiverAsleep
}

public sealed class OutputIOException(OutputProblem problem, string message) : IOException(message)
{
    public OutputProblem Problem { get; } = problem;
    internal IReadOnlyList<SkippedLight> Skipped { get; init; } = [];
}

public sealed class DeviceBusyException(string message, OutputProblem problem = OutputProblem.Busy) : Exception(message)
{
    public OutputProblem Problem { get; } = problem;
}

// No exception, endpoint, port, instance id, display name or raw device data.
public readonly record struct OutputFault(OutputStage Stage, OutputProblem Problem, int Code = 0, int RetrySeconds = 0)
{
    public static OutputFault From(Exception error, OutputStage stage, int retry = 0)
    {
        // SDK and COM adapters wrap the native error in an IOException for the UI.
        while (error is IOException { InnerException: { } inner }) error = inner;
        var problem = error switch
        {
            DeviceBusyException busy => busy.Problem,
            OutputIOException io => io.Problem,
            OpenRgbOutput.BatchTimeout => OutputProblem.BatchTimeout,
            TimeoutException or OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut }
                => OutputProblem.Timeout,
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } => OutputProblem.Refused,
            UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } or { HResult: unchecked((int)0x80070005) }
                => OutputProblem.Access,
            EndOfStreamException or SocketException => OutputProblem.Disconnected,
            InvalidDataException => OutputProblem.Protocol,
            IOException => OutputProblem.Io,
            _ => OutputProblem.Unknown
        };
        int code = error switch
        {
            Win32Exception win => win.NativeErrorCode,
            OutputIOException or DeviceBusyException or OperationCanceledException => 0,
            _ => error.HResult
        };
        return new(stage, problem, code, retry);
    }
}
