using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace Luma.Core.Hardware;

public enum DeviceClass
{
    Other, Motherboard, Strip, Memory, Graphics, Peripheral, Cooler, Keyboard, Mouse,
    Mousemat, Headset, HeadsetStand, Gamepad, Light, Speaker, Virtual, Storage, Case,
    Microphone, Accessory, Keypad, Laptop, Monitor
}

public sealed record LightSection(string Id, string Name, int First, int Count);

/// <summary>A validated linear ARGB connector on a supported OpenRGB motherboard.</summary>
public sealed record SdkHeader(int Zone, int Number, string Section, int First, int Count, int Maximum);

internal readonly record struct LampProfile(ushort Vendor, ushort Product, int? IntervalMs);

// Only the normalized fields used to construct an already-authorized USB
// report. No input data, serial, location, device name or free-form strings.
internal readonly record struct UsbLightProfile(ushort Vendor, ushort Product, int Port = 0)
{
    internal bool SwapRedGreen { get; init; }
    internal byte ViaVersion { get; init; }
    internal LogitechProtocol.Feature HidPlus { get; init; }
    internal byte StaticIndex { get; init; }
}

public sealed record LightDevice(string Id, string Name, string Detail, int LedCount,
    DeviceClass Category = DeviceClass.Other)
{
    public uint? PciDevice { get; init; }
    public bool UniformColor { get; init; }
    public int UnconfiguredZones { get; init; }
    public LightSection[] Sections { get; init; } = [];
    public SdkHeader[] Headers { get; init; } = [];
    public byte? MemoryAddress { get; init; }
    internal byte? ArgbPort { get; init; }
    public ushort? SteelSeriesProduct { get; init; }
    // Populated by drivers, included only in an explicitly expanded diagnostic.
    public string? ControllerFirmware { get; init; }
    // The tray reads this directly when exporting a mixed SDK connection.
    // No per-frame status messages or counters are sent to the panel.
    [System.Text.Json.Serialization.JsonIgnore]
    public OutputActivity? Delivery { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int BreathWindowMs { get; internal init; }
    internal OutputCommand? Command { get; init; }
    internal TransferCadence? Cadence { get; init; }
    internal LampProfile? WindowsLamp { get; init; }
    internal UsbLightProfile? DirectUsb { get; init; }
    internal IEneTiming? MemoryTiming { get; init; }
    public static string Key(string prefix, string identity) =>
        prefix + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 12));
}

public interface ILightOutput : IDisposable
{
    bool NeedsWrite => false;
    // Opt in only if a completed ApplyAsync has released every reference and
    // registration on its write token. Other backends get an isolated deadline.
    bool ReuseWriteDeadline => false;
    IReadOnlyList<LightDevice> Devices { get; }
    IReadOnlyList<SkippedLight> Skipped => [];
    string Description { get; }
    bool IsAvailable { get; }
    ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation);
}

// A transient diagnostic belongs to the live frame. It cannot be imported, saved,
// resumed on the next launch or sent to a different controller during a handover.
public enum HeaderPhase { None, Colors, Dark }

// Keep both targets in each sample. Dropping a queued frame must not lose
// the slower controller's latest color when a faster one advances first.
// Manual colors, diagnostics and shutdown carry no animation sample.
public readonly record struct AnimationSample(Effect Effect, Rgb? BoardColor = null)
{
    public static implicit operator AnimationSample(Effect effect) => new(effect);
}

public interface IHeaderOutput : ILightOutput
{
    ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation);
}

// Backends with several independently paced endpoints may coalesce intermediate
// animation samples. A final/manual write always uses the regular, draining path.
internal interface IAnimatedOutput : ILightOutput
{
    static long ClockMs => System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;
    long PendingAt { get; }
    ValueTask ApplyAnimationAsync(Rgb color, string[] excluded, HeaderPhase phase,
        CancellationToken cancellation, AnimationSample sample);
}

public enum ConnectionState { Preview, Searching, Ready, Paused, Unavailable }

public sealed record DeviceReport(ConnectionState State, string Message, IReadOnlyList<LightDevice> Devices)
{
    public static readonly DeviceReport Searching = new(ConnectionState.Searching, "正在查找设备…", []);
    public IReadOnlyList<SourceStatus> Sources { get; init; } = [];
    public IReadOnlyList<SkippedLight> Skipped { get; init; } = [];
    public OutputFault? Fault { get; init; }
    public int SdkVersion { get; init; }
    internal OutputActivity? Activity { get; init; }
}

// Sources retain the same order as the two flattened device lists in a report.
public sealed record SourceStatus(OutputKind Kind, ConnectionState State, string Message,
    int Devices = 0, int Skipped = 0, int SdkVersion = 0, OutputFault? Fault = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public OutputActivity? Activity { get; internal init; }
}

public interface IOutputFactory
{
    Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation);
    string? Conflict(OutputKind kind);
    // An inventory-managed backend can hold this failed generation until
    // discovery or an explicit refresh replaces it. Do not also retry on a timer.
    bool WaitForInventory(OutputKind kind, OutputStage stage, Exception error) => false;
    void CheckConflict(OutputKind kind)
    {
        if (Conflict(kind) is { } message) throw new DeviceBusyException(message);
    }
}

/// <summary>
/// Single owner for device IO. A newer color replaces an unsent frame. Refresh requests survive
/// coalescing via a generation counter. A failed connection backs off even for animated scenes.
/// </summary>
public sealed class OutputWorker : IAsyncDisposable
{
    private readonly record struct Request(Preferences Settings, Rgb Color, long Generation, long Intent,
        HeaderPhase Phase, AnimationSample? Animation);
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
    private readonly OutputActivity _activity = new();
    private volatile bool _board;
    // Created after a direct board's first successful write. The router is
    // the only writer of its fields, under its input lock. Reconnects discard
    // the entire object, even if a producer is still using the old one.
    private sealed class BoardTarget
    {
        internal Rgb Color;
        internal long Intent;
        internal DateTimeOffset RepeatAt;
    }
    private volatile BoardTarget? _liveBoard;
    private long _pendingAt;
    internal bool ModeDue => Volatile.Read(ref _pendingAt) is > 0 and var at && IAnimatedOutput.ClockMs >= at;
    private long _generation;
    private int _discard;
    private volatile OutputKind _transport;
    // Usually empty. A timed-out synchronous HID call still owns its collection
    // until its pump has returned and disposed the handle. Scope the hold to
    // this session's factory and let unrelated transports keep working.
    private static readonly ConditionalWeakTable<IOutputFactory, HashSet<OutputWorker>> Draining = new();

    internal static void CheckReleased(IOutputFactory factory, OutputKind target = OutputKind.Auto)
    {
        if (!Draining.TryGetValue(factory, out var workers)) return;
        lock (workers)
            foreach (var worker in workers)
                if (target == worker._transport || target is OutputKind.Auto or OutputKind.Windows or
                    OutputKind.OpenRgb or OutputKind.AuraSdk)
                    throw new DeviceBusyException("上一次 USB 传输尚未结束，请稍后重试。");
    }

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
        HeaderPhase phase = HeaderPhase.None, AnimationSample? animation = null)
    {
        var stamp = refresh ? Interlocked.Increment(ref _generation) : Interlocked.Read(ref _generation);
        // A single physical owner needs only its own target. Keep the joint
        // sample for the SDK, which can own both transports in one connection.
        if (animation is { BoardColor: Rgb board } sample && settings.Output != OutputKind.OpenRgb)
        {
            if (_board && sample.Effect == Effect.Breathe &&
                phase == HeaderPhase.None && color != Rgb.Black) color = board;
            animation = sample with { BoardColor = null };
        }
        _frames.Writer.TryWrite(new(settings, color, stamp, intent, phase, animation));
    }

    // Only the router's unchanged-plan path can coalesce a board target.
    // The first sample is still in the single-reader queue or already being
    // written. Fast devices can advance without waking that queue twice.
    internal void SendStable(Preferences settings, Rgb color, long intent, AnimationSample? animation,
        DateTimeOffset now)
    {
        if (_liveBoard is { } last && animation is { Effect: Effect.Breathe, BoardColor: Rgb board }
            && board != Rgb.Black && color != Rgb.Black)
        {
            // A manual write, new route, header test, heartbeat or new plan
            // breaks the sequence. Preserve retries and periodic owner checks.
            bool repeat = intent == last.Intent + 1 && last.Color == board && now < last.RepeatAt;
            last.Intent = intent;
            if (repeat) return;
            last.Color = board;
            last.RepeatAt = now.AddMilliseconds(950);
        }
        Send(settings, color, intent: intent, animation: animation);
    }

    // Compare only settings consumed by this backend's Connect. An unrelated
    // USB toggle should not interrupt an active RAM, GPU or motherboard stream.
    internal static bool SameConnection(Preferences old, Preferences next)
    {
        if (ReferenceEquals(old, next)) return true;
        if (old.Output != next.Output) return false;
        return next.Output switch
        {
            OutputKind.Aura or OutputKind.AuraAddressable =>
                old.HeaderLeds == next.HeaderLeds && old.Order == next.Order,
            OutputKind.OpenRgb => old.SdkPort == next.SdkPort && old.ReserveMsiForSdk == next.ReserveMsiForSdk,
            OutputKind.Corsair => old.CorsairLeds == next.CorsairLeds,
            OutputKind.UniHub => old.UniFans == next.UniFans,
            OutputKind.Wled => old.WledAddress == next.WledAddress,
            OutputKind.SteelSeries => old.SameSteelSelection(next),
            // Standalone workers may be used without an OutputRouter in tests or by embedders.
            OutputKind.Auto => old.SdkPort == next.SdkPort && old.ReserveMsiForSdk == next.ReserveMsiForSdk &&
                old.HeaderLeds == next.HeaderLeds && old.Order == next.Order && old.UsbScan == next.UsbScan &&
                old.DirectMemory == next.DirectMemory && old.OpenRgbMemoryOnly == next.OpenRgbMemoryOnly &&
                old.CorsairLeds == next.CorsairLeds && old.UniFans == next.UniFans && old.WledAddress == next.WledAddress,
            _ => true
        };
    }

    private async Task PumpAsync()
    {
        ILightOutput? output = null;
        CancellationTokenSource? deadline = null;
        Request? prior = null;
        int? serialPort = null;
        var retryAt = DateTimeOffset.MinValue;
        bool awaitReconnect = false;
        var checkAt = DateTimeOffset.MinValue;
        var token = _stopping.Token;
        Rgb? last = null, lastBoard = null;
        var lastPhase = HeaderPhase.None;
        string[]? exclusions = null;
        // The newest frame parked by the retry cooldown, owned by this single reader.
        // Shutdown gives it one bounded final attempt: on exit it is usually the
        // blackout, and silently dropping it would leave the hardware lit.
        Request? stashed = null;
        static bool ConnectedTo(Request old, Request next) => old.Generation == next.Generation &&
            SameConnection(old.Settings, next.Settings);
        void Reset()
        {
            // Refresh and error recovery also run here while this worker is still live.
            // Detach first so a failed Dispose cannot terminate the pump, mask a write
            // error or make the next frame reuse a half-closed transport.
            var previous = output;
            output = null;
            _liveBoard = null;
            _board = false;
            deadline?.Dispose();
            deadline = null;
            Volatile.Write(ref _pendingAt, 0);
            last = lastBoard = null;
            lastPhase = HeaderPhase.None;
            exclusions = null;
            try { previous?.Dispose(); }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                System.Diagnostics.Debug.WriteLine($"Light output release failed: {e.GetType().Name} {e.HResult:X8}");
            }
        }

        // Delivery shared by queued frames and the shutdown revive: the conflict check,
        // the superseded-intent gate, deduplication and the ready report all apply
        // equally to both. Only the retry cooldown is bypassed, and only by the revive.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask Deliver(Request request)
        {
            var settings = request.Settings;
            var now = _time.GetUtcNow();
            var stage = OutputStage.Conflict;
            try
            {
                if (now >= checkAt || output == null || lastPhase != request.Phase)
                {
                    _factory.CheckConflict(settings.Output);
                    checkAt = now.AddSeconds(4);
                    stage = OutputStage.Connect;
                    if (output is { IsAvailable: false })
                    {
                        Reset();
                        _report(new(ConnectionState.Searching, "接口已断开，正在重新连接。", [])
                            { Fault = new(OutputStage.Connect, OutputProblem.Disconnected) });
                    }
                }
                if (output == null)
                {
                    stage = OutputStage.Conflict;
                    CheckReleased(_factory, settings.Output);
                    stage = OutputStage.Connect;
                    _transport = settings.Output;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    // Some ASUS HALs take more than 50 s to enumerate even in a normal desktop
                    // session. Only this worker waits. Switching devices and shutdown still cancel it.
                    timeout.CancelAfter(TimeSpan.FromSeconds(settings.Output switch
                    {
                        OutputKind.AuraSdk => 85,
                        OutputKind.Ene => 12, // signature + controller reads for up to four DIMMs
                        _ => 6
                    }));
                    _activity.Connecting();
                    long connecting = System.Diagnostics.Stopwatch.GetTimestamp();
                    output = await _factory.ConnectAsync(settings, timeout.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    _activity.Connected(connecting);
                    _board = output.Devices.Count > 0 && output.Devices[0].Cadence?.Board == true;
                    if (output is OpenRgbOutput sdk && serialPort == settings.SdkPort) sdk.UseSerialWrites();
                    stage = OutputStage.Enumerate;
                    // A user-reserved board is a valid, idle connection. Keep the
                    // SDK listening for topology changes instead of treating that
                    // choice as a failure and repeatedly enumerating the board.
                    if (output.Devices.Count == 0 && output.Skipped.Count != 0 &&
                        output.Skipped.All(s => s.Cause == SkipCause.ReservedMsi))
                    {
                        _report(new(ConnectionState.Paused, "主板灯光由微星控制。", [])
                            { Skipped = output.Skipped, SdkVersion = (output as OpenRgbOutput)?.Version ?? 0 });
                        return;
                    }
                    if (output.Devices.Count == 0)
                        throw new OutputIOException(output.Skipped.Count == 0 ? OutputProblem.NoDevices : OutputProblem.AllSkipped,
                            output.Skipped.Count == 0 ? "没有找到可用的灯光设备。" :
                            "已发现控制器，暂时没有能实时调色的灯区。请查看下方说明。");
                    // A slow connection can finish after the user has switched devices, selected
                    // preview mode or turned the lights off. Only the newest intent may be sent.
                    if (_frames.Reader.TryPeek(out var newest) && (!ConnectedTo(request, newest)
                        || request.Color != newest.Color || request.Animation?.BoardColor != newest.Animation?.BoardColor
                        || settings.Excluded != newest.Settings.Excluded
                        || request.Phase != newest.Phase))
                        return;
                }
                if (output.Devices.Count == 0) return;
                if (last == request.Color && lastBoard == request.Animation?.BoardColor &&
                    lastPhase == request.Phase && ReferenceEquals(exclusions, settings.Excluded) &&
                    !output.NeedsWrite) return;
                if (Volatile.Read(ref _discard) != 0) return;
                var firstWrite = last == null;
                // The router may still be validating a newer request while a vendor
                // handshake finishes. Don't flash an old color before its first frame.
                if (firstWrite && _isCurrent?.Invoke(request.Intent) == false) return;
                // Reuse one timer per eligible connection. A failed request
                // disposes the deadline along with its connection in Reset().
                using var isolated = output.ReuseWriteDeadline ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
                var write = isolated ?? (deadline ??= CancellationTokenSource.CreateLinkedTokenSource(token));
                // ENE verifies the whole volatile buffer on first write and
                // blackout (also when muting individual DIMMs). Allow a slow
                // bus to finish those reads. Animation keeps the short timeout,
                // and the separate shutdown/route token can always cancel both.
                bool verifyMemory = settings.Output == OutputKind.Ene && (firstWrite ||
                    request.Color == Rgb.Black || !ReferenceEquals(exclusions, settings.Excluded));
                write.CancelAfter(TimeSpan.FromSeconds(verifyMemory ? 14 : 2));
                stage = OutputStage.Write;
                var previousCount = output.Devices.Count;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                if (request.Animation is { } sample && output is IAnimatedOutput streaming)
                    await streaming.ApplyAnimationAsync(request.Color, settings.Excluded, request.Phase, write.Token, sample).ConfigureAwait(false);
                else if (output is IHeaderOutput headers)
                    await headers.ApplyAsync(request.Color, settings.Excluded, request.Phase, write.Token).ConfigureAwait(false);
                else
                    await output.ApplyAsync(request.Color, settings.Excluded, write.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (isolated == null)
                {
                    write.CancelAfter(Timeout.Infinite);
                    write.Token.ThrowIfCancellationRequested();
                }
                if (output is IAnimatedOutput paced) Volatile.Write(ref _pendingAt, paced.PendingAt);
                if (!firstWrite && request.Animation.HasValue && request.Phase == HeaderPhase.None &&
                    request.Color != Rgb.Black && output.Devices.Count > 0 &&
                    output.Devices[0].Cadence is { } cadence)
                    cadence.Measure(System.Diagnostics.Stopwatch.GetElapsedTime(started));
                if (firstWrite) _activity.FirstWrite(started);
                if (firstWrite && _board && output is not IAnimatedOutput && settings.Output != OutputKind.OpenRgb)
                    _liveBoard = new();
                _activity.Written(started, request.Animation.HasValue);
                last = request.Color;
                lastBoard = request.Animation?.BoardColor;
                lastPhase = request.Phase;
                exclusions = settings.Excluded;
                if (firstWrite || previousCount != output.Devices.Count) _report(new(ConnectionState.Ready, output.Description, output.Devices)
                    { Skipped = output.Skipped, SdkVersion = (output as OpenRgbOutput)?.Version ?? 0, Activity = _activity });
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                _activity.Failed();
                var skipped = output?.Skipped ?? (error as OutputIOException)?.Skipped ?? [];
                int sdkVersion = (output as OpenRgbOutput)?.Version ?? 0;
                Reset();
                if (token.IsCancellationRequested) return;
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
                // An identified but unsupported firmware/layout cannot become
                // compatible by continuously rescanning the SMBus in the tray.
                // A reconnect, resume or changed route creates a fresh generation.
                awaitReconnect = _factory.WaitForInventory(settings.Output, stage, error) ||
                    settings.Output == OutputKind.Ene && stage == OutputStage.Connect &&
                    error is OutputIOException { Problem: OutputProblem.MemoryUnsupported, Skipped.Count: > 0 };
                int retry = awaitReconnect ? 0 : fallback ? 1 : error is DeviceBusyException ? 2 :
                    settings.Output is OutputKind.AuraSdk or OutputKind.Nvidia or OutputKind.Ene ? 90 : 8;
                retryAt = _time.GetUtcNow().AddSeconds(retry);
                _report(new(error is DeviceBusyException ? ConnectionState.Paused : ConnectionState.Unavailable,
                    reason, []) { Skipped = skipped, SdkVersion = sdkVersion, Fault = OutputFault.From(error, stage, retry),
                        Activity = _activity });
            }
        }

        try
        {
            // Shutdown always completes the channel. That wakes an idle
            // reader and lets it reuse its waiter between frames. In-flight
            // connection and output calls still observe the stop token.
            await foreach (var request in _frames.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _discard) != 0) break;
                var settings = request.Settings;
                if (prior is not Request old || !ConnectedTo(old, request))
                {
                    Reset();
                    prior = request;
                    awaitReconnect = false;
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
                // Read the clock only after the frame is classified: checks key off this
                // counter to know a frame has passed the last-frame decision point.
                var now = _time.GetUtcNow();
                if (settings.Output == OutputKind.Preview || awaitReconnect) { stashed = null; continue; }
                if (now < retryAt && !lastFrame)
                {
                    stashed = request;
                    continue;
                }
                stashed = null;
                await Deliver(request).ConfigureAwait(false);
            }
            // The queue drained on its own (a shutdown completed the writer). One frame may
            // still be parked by the retry cooldown — normally the final blackout. Give
            // exactly that one a bounded attempt through the normal delivery path with the
            // cooldown alone exempted: the conflict check still refuses to write while
            // another app owns the device, and a superseded or stale intent stays dropped.
            if (stashed is { } pending && Volatile.Read(ref _discard) == 0 && !token.IsCancellationRequested)
                await Deliver(pending).ConfigureAwait(false);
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

    public ValueTask DisconnectAsync() => StopAsync(discard: true);
    public ValueTask DisposeAsync() => StopAsync(discard: false);

    private async ValueTask StopAsync(bool discard)
    {
        if (discard) Interlocked.Exchange(ref _discard, 1);
        var stop = discard ? Task.WhenAll(_pump, _stopping.CancelAsync()) : _pump;
        _frames.Writer.TryComplete();
        if (!discard) _stopping.CancelAfter(TimeSpan.FromMilliseconds(1600));
        bool draining = false;
        try
        {
            // Give the final blackout its normal deadline. A route change
            // cancels immediately. Never abandon a non-feature transport.
            await stop.WaitAsync(TimeSpan.FromMilliseconds(discard ? 400 : 2000)).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!stop.IsCompleted)
        {
            if (_transport is not (OutputKind.Chroma or OutputKind.Mystic or OutputKind.Fusion or OutputKind.Wooting))
            {
                await stop.ConfigureAwait(false);
                return;
            }
            Interlocked.Exchange(ref _discard, 1);
            var workers = Draining.GetOrCreateValue(_factory);
            lock (workers) workers.Add(this);
            draining = true;
            _ = FinishAsync(stop, workers);
        }
        finally { if (!draining) _stopping.Dispose(); }
    }

    private async Task FinishAsync(Task stop, HashSet<OutputWorker> workers)
    {
        try { await stop.ConfigureAwait(false); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
        finally
        {
            _stopping.Dispose();
            lock (workers) workers.Remove(this);
        }
    }
}
