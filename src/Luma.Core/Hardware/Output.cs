using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Luma.Core.Hardware;

public enum DeviceClass
{
    Other, Motherboard, Strip, Memory, Graphics, Peripheral, Cooler, Keyboard, Mouse,
    Mousemat, Headset, HeadsetStand, Gamepad, Light, Speaker, Virtual, Storage, Case,
    Microphone, Accessory, Keypad, Laptop, Monitor
}

public sealed record SkippedLight(LightDevice Device, string Reason);

public sealed record LightSection(string Id, string Name, int First, int Count);

/// <summary>A validated linear ARGB connector on a supported OpenRGB motherboard.</summary>
public sealed record SdkHeader(int Zone, int Number, string Section, int First, int Count, int Maximum);

public sealed record LightDevice(string Id, string Name, string Detail, int LedCount,
    DeviceClass Category = DeviceClass.Other)
{
    public uint? PciDevice { get; init; }
    public bool UniformColor { get; init; }
    public int UnconfiguredZones { get; init; }
    public LightSection[] Sections { get; init; } = [];
    public SdkHeader[] Headers { get; init; } = [];
    public byte? MemoryAddress { get; init; }
    public static string Key(string prefix, string identity) =>
        prefix + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 12));
}

public interface ILightOutput : IDisposable
{
    IReadOnlyList<LightDevice> Devices { get; }
    IReadOnlyList<SkippedLight> Skipped => [];
    string Description { get; }
    bool IsAvailable { get; }
    ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation);
}

// A transient diagnostic belongs to the live frame. It cannot be imported, saved,
// resumed on the next launch or sent to a different controller during a handover.
public enum HeaderPhase { None, Colors, Dark }

public interface IHeaderOutput : ILightOutput
{
    ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation);
}

public enum ConnectionState { Preview, Searching, Ready, Paused, Unavailable }

public sealed record DeviceReport(ConnectionState State, string Message, IReadOnlyList<LightDevice> Devices)
{
    public static readonly DeviceReport Searching = new(ConnectionState.Searching, "正在查找设备…", []);
    public IReadOnlyList<SourceStatus> Sources { get; init; } = [];
    public IReadOnlyList<SkippedLight> Skipped { get; init; } = [];
}

public sealed record SourceStatus(OutputKind Kind, ConnectionState State, string Message);

public sealed class DeviceBusyException(string message) : Exception(message);

public interface IOutputFactory
{
    Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation);
    string? Conflict(OutputKind kind);
}

/// <summary>
/// Single owner for device IO. A newer color replaces an unsent frame. Refresh requests survive
/// coalescing via a generation counter. A failed connection backs off even for animated scenes.
/// </summary>
public sealed class OutputWorker : IAsyncDisposable
{
    private readonly record struct Request(Preferences Settings, Rgb Color, long Generation, long Intent,
        HeaderPhase Phase);
    private readonly Channel<Request> _frames = Channel.CreateBounded<Request>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly IOutputFactory _factory;
    private readonly Action<DeviceReport> _report;
    private readonly Task _pump;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TimeProvider _time;
    private readonly Func<long, bool>? _isCurrent;
    private long _generation;
    private int _discard;

    public OutputWorker(IOutputFactory factory, Action<DeviceReport> report, TimeProvider? timeProvider = null,
        Func<long, bool>? isCurrent = null)
    {
        _factory = factory;
        _report = report;
        _time = timeProvider ?? TimeProvider.System;
        _isCurrent = isCurrent;
        _pump = Task.Run(PumpAsync);
    }

    public void Send(Preferences settings, Rgb color, bool refresh = false, long intent = 0,
        HeaderPhase phase = HeaderPhase.None)
    {
        var stamp = refresh ? Interlocked.Increment(ref _generation) : Interlocked.Read(ref _generation);
        _frames.Writer.TryWrite(new(settings, color, stamp, intent, phase));
    }

    private async Task PumpAsync()
    {
        ILightOutput? output = null;
        Request? prior = null;
        int? serialPort = null;
        var retryAt = DateTimeOffset.MinValue;
        var checkAt = DateTimeOffset.MinValue;
        var token = _stopping.Token;
        Rgb? last = null;
        var lastPhase = HeaderPhase.None;
        string[]? exclusions = null;
        // The newest frame parked by the retry cooldown, owned by this single reader.
        // Shutdown gives it one bounded final attempt: on exit it is usually the
        // blackout, and silently dropping it would leave the hardware lit.
        Request? stashed = null;
        bool ConnectedTo(Request old, Request next) => old.Generation == next.Generation
            && old.Settings.Output == next.Settings.Output && old.Settings.SdkPort == next.Settings.SdkPort
            && old.Settings.HeaderLeds == next.Settings.HeaderLeds && old.Settings.Order == next.Settings.Order;
        void Reset()
        {
            output?.Dispose();
            output = null;
            last = null;
            lastPhase = HeaderPhase.None;
            exclusions = null;
        }

        try
        {
            await foreach (var request in _frames.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _discard) != 0) break;
                var settings = request.Settings;
                var now = _time.GetUtcNow();
                if (prior is not Request old || !ConnectedTo(old, request))
                {
                    Reset();
                    prior = request;
                    retryAt = checkAt = DateTimeOffset.MinValue;
                    if (settings.Output == OutputKind.Preview)
                        _report(new(ConnectionState.Preview, "仅预览，未向设备发送颜色。", []));
                    else _report(settings.Output == OutputKind.AuraSdk
                        ? new(ConnectionState.Searching, "正在等待华硕灯效服务枚举设备，可能需要约 1 分钟。", [])
                        : DeviceReport.Searching);
                }
                // The very last queued frame is normally the shutdown blackout. Deliver it
                // once despite the retry cooldown — bounded by the pump's own stop deadline —
                // because silently skipping it would leave the hardware lit after exit.
                bool lastFrame = _frames.Reader.Completion.IsCompleted && !_frames.Reader.TryPeek(out _);
                if (settings.Output == OutputKind.Preview) { stashed = null; continue; }
                if (now < retryAt && !lastFrame)
                {
                    stashed = request;
                    continue;
                }
                stashed = null;
                try
                {
                    if (now >= checkAt || output == null || lastPhase != request.Phase)
                    {
                        if (_factory.Conflict(settings.Output) is string reason)
                            throw new DeviceBusyException(reason);
                        checkAt = now.AddSeconds(4);
                        if (output is { IsAvailable: false }) Reset();
                    }
                    if (output == null)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        // Some ASUS HALs take more than 50 s to enumerate even in a normal desktop
                        // session. Only this worker waits. Switching devices and shutdown still cancel it.
                        timeout.CancelAfter(TimeSpan.FromSeconds(settings.Output == OutputKind.AuraSdk ? 85 : 6));
                        output = await _factory.ConnectAsync(settings, timeout.Token).ConfigureAwait(false);
                        if (output is OpenRgbOutput sdk && serialPort == settings.SdkPort) sdk.UseSerialWrites();
                        if (output.Devices.Count == 0)
                            throw new IOException(output.Skipped.Count == 0 ? "没有找到可用的灯光设备。" :
                                "已发现控制器，暂时没有能实时调色的灯区。请查看下方说明。");
                        // A slow connection can finish after the user has switched devices, selected
                        // preview mode or turned the lights off. Only the newest intent may be sent.
                        if (_frames.Reader.TryPeek(out var newest) && (!ConnectedTo(request, newest)
                            || request.Color != newest.Color || settings.Excluded != newest.Settings.Excluded
                            || request.Phase != newest.Phase))
                            continue;
                    }
                    if (last == request.Color && lastPhase == request.Phase && ReferenceEquals(exclusions, settings.Excluded)) continue;
                    if (Volatile.Read(ref _discard) != 0) break;
                    var firstWrite = last == null;
                    // The router may still be validating a newer request while a vendor
                    // handshake finishes. Don't flash an old color before its first frame.
                    if (firstWrite && _isCurrent?.Invoke(request.Intent) == false) continue;
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
                    write.CancelAfter(TimeSpan.FromSeconds(2));
                    var previousCount = output.Devices.Count;
                    if (output is IHeaderOutput headers)
                        await headers.ApplyAsync(request.Color, settings.Excluded, request.Phase, write.Token).ConfigureAwait(false);
                    else
                        await output.ApplyAsync(request.Color, settings.Excluded, write.Token).ConfigureAwait(false);
                    last = request.Color;
                    lastPhase = request.Phase;
                    exclusions = settings.Excluded;
                    if (firstWrite || previousCount != output.Devices.Count) _report(new(ConnectionState.Ready, output.Description, output.Devices)
                        { Skipped = output.Skipped });
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    var skipped = output?.Skipped ?? [];
                    Reset();
                    var reason = error switch
                    {
                        OperationCanceledException when settings.Output == OutputKind.AuraSdk => "华硕灯效服务响应超时，请重新连接。",
                        OperationCanceledException => "设备响应超时，请检查连接。",
                        UnauthorizedAccessException => "设备访问受限，请先退出其他灯控软件。",
                        _ => error.Message
                    };
                    // Discard an interrupted SDK batch, including all pending ACKs.
                    // Retry the latest intent once on a fresh serial connection.
                    // Subsequent failures retain the usual backoff.
                    bool fallback = error is OpenRgbOutput.BatchTimeout && settings.Output == OutputKind.OpenRgb &&
                        serialPort != settings.SdkPort;
                    if (fallback) serialPort = settings.SdkPort;
                    retryAt = _time.GetUtcNow().AddSeconds(fallback ? 1 : error is DeviceBusyException ? 2 :
                        settings.Output is OutputKind.AuraSdk or OutputKind.Nvidia ? 90 : 8);
                    _report(new(error is DeviceBusyException ? ConnectionState.Paused : ConnectionState.Unavailable,
                        reason, []) { Skipped = skipped });
                }
            }
            // The queue drained on its own (a shutdown completed the writer). One frame may
            // still be parked by the retry cooldown — normally the final blackout. Give
            // exactly that one a bounded attempt, ignoring the cooldown: skipping it would
            // leave the hardware lit after the process has gone. A discarded worker, an
            // already cancelled pump or a matching on-device state skips the attempt.
            if (stashed is { } pending && Volatile.Read(ref _discard) == 0 && !token.IsCancellationRequested &&
                (last != pending.Color || lastPhase != pending.Phase ||
                    !ReferenceEquals(exclusions, pending.Settings.Excluded)))
            {
                try
                {
                    var settings = pending.Settings;
                    if (output is { IsAvailable: false }) Reset();
                    if (output == null)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(settings.Output == OutputKind.AuraSdk ? 85 : 6));
                        output = await _factory.ConnectAsync(settings, timeout.Token).ConfigureAwait(false);
                        if (output is OpenRgbOutput sdk && serialPort == settings.SdkPort) sdk.UseSerialWrites();
                        if (output.Devices.Count == 0)
                            throw new IOException("没有找到可用的灯光设备。");
                    }
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
                    write.CancelAfter(TimeSpan.FromSeconds(2));
                    if (output is IHeaderOutput headers)
                        await headers.ApplyAsync(pending.Color, settings.Excluded, pending.Phase, write.Token).ConfigureAwait(false);
                    else
                        await output.ApplyAsync(pending.Color, settings.Excluded, write.Token).ConfigureAwait(false);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Best effort on shutdown: the device simply keeps its last frame.
                    Reset();
                }
            }
        }
        // Native drivers and network providers can map aborted IO to an IOException instead of
        // OperationCanceledException. InvalidDataException and InvalidOperationException come
        // from a half-read packet or a layout notification landing exactly on cancellation.
        // Only suppress these errors during the bounded shutdown.
        catch (Exception e) when (token.IsCancellationRequested &&
            e is OperationCanceledException or IOException or InvalidDataException or InvalidOperationException
                or ObjectDisposedException or System.Net.Sockets.SocketException
                or DeviceBusyException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
        finally { Reset(); }
    }

    public ValueTask DisconnectAsync()
    {
        Interlocked.Exchange(ref _discard, 1);
        _stopping.Cancel();
        return DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _frames.Writer.TryComplete();
        _stopping.CancelAfter(TimeSpan.FromMilliseconds(1600));
        try { await _pump.ConfigureAwait(false); }
        finally { _stopping.Dispose(); }
    }
}
