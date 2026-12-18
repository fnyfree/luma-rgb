using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

// Only the frontmost preview needs a bitmap. Keep a latest-frame buffer per orientation,
// copied under a short lock so the producer never waits for the UI thread or pipe.
internal sealed class ScreenPreview
{
    private readonly byte[] _pixels;
    public int PixelWidth { get; }
    public int PixelHeight => PixelWidth == 320 ? 240 : 320;

    private ScreenPreview(int width, byte[] pixels) => (PixelWidth, _pixels) = (width, pixels);

    public static ScreenPreview Publish(ScreenPreview? previous, int width, byte[] source)
    {
        if (width is not (320 or 240) || source.Length != TrccProtocol.PixelBytes)
            throw new InvalidDataException("屏幕预览尺寸错误。");
        var buffer = previous?.PixelWidth == width ? previous._pixels : new byte[source.Length];
        lock (buffer) source.CopyTo(buffer, 0);
        return new ScreenPreview(width, buffer);
    }

    public void CopyTo(byte[] target) { lock (_pixels) _pixels.CopyTo(target, 0); }
}

internal sealed record ScreenReport(bool Found, bool Connected, string Message, MonitorSample Sensors,
    [property: System.Text.Json.Serialization.JsonIgnore] ScreenPreview? Preview = null,
    ClipInfo? Clip = null, int Position = 0, bool Ended = false)
{
    internal static ScreenReport Initial => new(false, false, "正在检查水冷屏…", default);
    // Only the tray records transitions. Never serialize a separate event with each preview.
    internal LogEvent? Diagnostic { get; init; }
    internal ScreenTransfer? LastTransfer { get; init; }
}

internal sealed record ScreenRequest(ScreenSettings Options, string Folder, bool AllowOutput,
    bool LightsOn, bool Observe, bool Paused, int Seek, long SeekVersion, long Generation);

// Only coalesce identical frames on a known transport. The media clock,
// sensor reads and changed packets have their own deadlines.
internal struct ScreenRefresh
{
    internal const int KeepAlive = 250, PlaybackPoll = 125;
    private long _due;

    internal void Sent(long start) => _due = start + KeepAlive;

    internal static int StaticInterval(ScreenTransfer? transfer) =>
        transfer is { Model: 51, Variant: 0, GroupSize: > 1 } ? 500 : KeepAlive;

    // A visible still on a 250 ms path is sent on every wake: each wake is its
    // keep-alive. A hidden blackout is woken by every differing request as well, each
    // power toggle included, so it keeps the deadline of its real interval, 250 or 500 ms.
    internal readonly int HoldStill(long now, ScreenTransfer? transfer, bool changed) =>
        StaticInterval(transfer) == KeepAlive ? 0 : HoldBlackout(now, transfer, changed);

    internal readonly int HoldBlackout(long now, ScreenTransfer? transfer, bool changed)
    {
        int interval = StaticInterval(transfer);
        if (changed || _due == 0) return 0;
        return (int)Math.Clamp(_due - KeepAlive + interval - now, 0, interval);
    }

    internal readonly int HoldMilliseconds(long now, byte model, bool playing, bool changed) =>
        model == 51 && playing && !changed && now < _due ? (int)Math.Min(PlaybackPoll, _due - now) : 0;

    internal readonly int HoldFrame(long now, byte model, ScreenTransfer? transfer, bool playing, bool dark, bool changed)
    {
        if (!playing) return HoldStill(now, transfer, changed);
        // The editor can play a video while the linked panel is black. Keep the
        // preview clock running, but refresh the physical black frame as a still.
        if (dark && StaticInterval(transfer) > KeepAlive)
            return Math.Min(PlaybackPoll, HoldStill(now, transfer, changed));
        return HoldMilliseconds(now, model, true, changed);
    }
}

/// <summary>One owner for the LCD, independent of the RGB queues. A fresh intent replaces stale work.
/// The panel stops showing still images without periodic reports, so reuse the last encoded packet.</summary>
internal sealed class ScreenRuntime : IAsyncDisposable
{
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<ScreenReport> _notify;
    private readonly Task _pump;
    private readonly Playback _playback = new();
    private readonly ScreenSensors _sensors = new();
    private readonly ScreenRenderer.Background _background = new();
    private ScreenRefresh _refresh;
    private volatile ScreenRequest? _pending;
    private volatile bool _closing, _blackOnExit;
    private ScreenReport _reported = ScreenReport.Initial;
    private readonly IScreenBus _bus;
    private IScreenPanel? _panel;
    private ScreenClip? _clip;
    private LoopPackets? _loop;
    private byte[]? _pixels, _frame;
    private ScreenPreview? _preview;
    private ScreenSettings? _last, _failedMedia;
    private MonitorSample _sample, _drawnSample;
    private int _index = -1, _brightness = -1;
    private long _minute = -1, _nextSensor, _nextFind, _nextTry, _nextConflict, _generation = -1, _seek = -1;
    private bool _found, _other, _wanted;
    private string? _error;
    private LogEvent _failure;
    private LogArea _stage;
    private string _panelLabel = "";
    internal int Frames { get; private set; }
    internal int RepeatedFrames { get; private set; }
    internal int Renders { get; private set; }
    internal long TransferMilliseconds { get; private set; }
    internal OutputActivity? Transfers => Volatile.Read(ref _transfers);
    private OutputActivity? _transfers;

    internal ScreenRuntime(Action<ScreenReport> notify, IScreenBus? bus = null)
    {
        _notify = notify;
        _bus = bus ?? new ScreenBus();
        // A frame performs hundreds of ordered USB transfers. Keep the
        // complete stream on one worker, independent of the pool used by RGB and IPC.
        _pump = Task.Factory.StartNew(Run, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    // Commands are serialized on the WPF dispatcher. Neither codec nor USB work runs there.
    public void Update(ScreenRequest request)
    {
        if (_closing || request == _pending) return;
        _pending = request;
        _wake.Set();
    }

    private void Run()
    {
        Thread.CurrentThread.Name ??= "Luma LCD";
        int delay = Timeout.Infinite;
        FrameAlarm? motion = null;
        WaitHandle[]? signals = null;
        bool armed = false;
        try
        {
            while (!_closing)
            {
                if (armed)
                {
                    // A setting change or shutdown always wins over playback.
                    if (WaitHandle.WaitAny(signals!) == 0) motion!.Stop();
                    armed = false;
                }
                else _wake.WaitOne(delay);
                var request = _pending;
                if (_closing || request == null) continue;
                long now = Environment.TickCount64;
                try
                {
                    _stage = LogArea.Display;
                    long started = Stopwatch.GetTimestamp();
                    int interval = Process(request, now);
                    var remaining = TimeSpan.FromMilliseconds(interval) - Stopwatch.GetElapsedTime(started);
                    delay = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
                    if (interval == ScreenRefresh.PlaybackPoll && _panel != null && remaining > TimeSpan.Zero)
                    {
                        motion ??= new FrameAlarm();
                        signals ??= [_wake, motion];
                        armed = motion.Start(remaining);
                    }
                }
                catch (Exception e) when (!_closing && e is not (StackOverflowException or AccessViolationException))
                {
                    _failure = LogEvent.Failure(_stage, e);
                    ReleasePanel();
                    CloseClip();
                    _background.Clear();
                    // A failed in-place draw may already have cleared part of the
                    // buffer. Repaint even if the user returns to the previous face.
                    _last = null;
                    _preview = null;
                    _error = e switch
                    {
                        DeviceBusyException or InvalidDataException => e.Message,
                        FileNotFoundException => "未找到上次的媒体，请重新导入。",
                        UnauthorizedAccessException => "读取屏幕或媒体的权限不足。",
                        _ => "水冷屏暂不可用，稍后将重新检测。"
                    };
                    delay = e is InvalidDataException ? 30000 : 3500;
                    if (request.Options.Face is ScreenFace.Picture or ScreenFace.Motion && e is
                        (InvalidDataException or FileNotFoundException or DirectoryNotFoundException))
                        _failedMedia = request.Options;
                    _nextTry = now + delay;
                    _nextFind = 0;
                    Report(_error);
                }
            }
        }
        catch (Exception) when (_closing) { }
        finally
        {
            motion?.Dispose();
            if (_blackOnExit && _panel != null)
            {
                try { if (!_bus.Busy()) SendBlack(); }
                catch (Exception) { }
            }
            ReleasePanel();
            CloseClip();
            _background.Dispose();
            _sensors.Dispose();
        }
    }

    private int Process(ScreenRequest request, long now)
    {
        var opt = request.Options;
        if (_failedMedia is { } failed &&
            (failed.Face != opt.Face || failed.ClipHash != opt.ClipHash || failed.ImageHash != opt.ImageHash))
        {
            _failedMedia = null;
            _nextTry = _nextFind = 0;
            _error = null;
        }
        if (_generation != request.Generation)
        {
            _generation = request.Generation;
            _nextTry = _nextFind = _nextConflict = _nextSensor = 0;
            _error = null;
            ReleasePanel();
        }

        bool wants = opt.Enabled && request.AllowOutput;
        if (wants && !_wanted) _nextFind = _nextTry = _nextConflict = 0;
        _wanted = wants;
        if (_panel == null && now >= _nextFind)
        {
            _found = _bus.Present();
            _nextFind = now + (wants ? 4000 : request.Observe ? 5000 : 45000);
        }
        if ((_panel != null || wants && _found) && now >= _nextConflict)
        {
            _other = _bus.Busy();
            _nextConflict = now + 1000;
        }
        if (_panel != null && (!wants || _other))
        {
            if (!opt.Enabled && request.AllowOutput && !_other) SendBlack();
            ReleasePanel();
        }
        if (wants && _found && !_other && _panel == null && now >= _nextTry)
        {
            _panel = _bus.Connect(_stop.Token);
            Volatile.Write(ref _transfers, new OutputActivity());
            _panelLabel = $"已连接  ·  320 × 240  ·  PM {_panel.Model}";
            _error = null;
        }

        bool black = opt.Brightness == 0 || (opt.FollowPower && !request.LightsOn);
        bool view = request.Observe;
        string label = !_found ? "未检测到兼容的利民水冷屏。" :
            !request.AllowOutput ? "仅预览" :
            !wants ? "已检测到利民水冷屏，开启后开始显示。" :
            _other ? "TRCC 正在运行，退出后自动恢复。" :
            _panel == null ? _error ?? "准备连接屏幕…" :
            black ? "已连接，屏幕已熄灭。" : _panelLabel;

        if (!view && (_panel == null || black))
        {
            _loop = null;
            _background.Clear();
            _sensors.Dispose();
            _sample = default;
            _nextSensor = 0;
            _preview = null;
            int delay = wants ? 1500 : 45000;
            if (_panel != null)
            {
                // Settings notifications also wake this loop. Never postpone
                // the first blackout or an already scheduled keep-alive.
                delay = _refresh.HoldBlackout(now, _panel.LastTransfer, _brightness != 0);
                if (delay == 0)
                {
                    SendBlack();
                    delay = ScreenRefresh.StaticInterval(_panel.LastTransfer);
                }
            }
            if (_clip != null)
            {
                if (!wants || opt.Face != ScreenFace.Motion || opt.ClipHash != _clip.Info.Hash) CloseClip();
                else _playback.Update(now, true, opt.Loop, opt.SpeedPercent);
            }
            // A hidden, dark or disconnected screen needs no preview canvas.
            // Invalidate its render key so showing the page rebuilds the pixels.
            _pixels = null;
            _last = null;
            if (_panel == null) _frame = null;
            Report(label);
            return delay;
        }

        bool needSamples = opt.Face == ScreenFace.Monitor || opt.Overlay && opt.Face is ScreenFace.Picture or ScreenFace.Motion;
        if (!needSamples)
        {
            _sensors.Dispose();
            _sample = default;
            _nextSensor = 0;
        }
        else if (now >= _nextSensor || _last?.UpdateSeconds != opt.UpdateSeconds)
        {
            _sample = _sensors.Read();
            _nextSensor = now + opt.UpdateSeconds * 1000L;
        }

        int index = -1, position = 0;
        bool ended = false;
        _stage = LogArea.ScreenMedia;
        if (opt.Face == ScreenFace.Motion && opt.ClipHash != null)
        {
            if (_clip?.Info.Hash != opt.ClipHash)
            {
                CloseClip();
                _clip = new ScreenClip(request.Folder, opt.ClipHash);
                _playback.Start(now, _clip.Info.Duration);
                _index = -1;
            }
            position = _playback.Update(now, request.Paused, opt.Loop, opt.SpeedPercent,
                _seek != request.SeekVersion ? request.Seek : null);
            _seek = request.SeekVersion;
            index = _clip.Index(position);
            ended = !opt.Loop && position == _clip.Info.Duration;
        }
        else CloseClip();

        _pixels ??= new byte[TrccProtocol.PixelBytes];
        if (!view && !black && !request.Paused && _panel != null && _clip != null &&
            LoopPackets.Eligible(opt, _clip.Info.Count))
        {
            // The tray only needs the USB representation. Populate slots on
            // demand, never decode ahead or change the media clock.
            if (_loop?.Options != opt) _loop = new LoopPackets(opt, _clip.Info.Count);
            if (_loop.Packets[index] is not { } packet)
            {
                ScreenRenderer.RenderPixels(opt, default, default, request.Folder, _clip, index, _background, _pixels);
                packet = new byte[TrccProtocol.FrameBytes];
                TrccProtocol.Encode(_pixels, packet, opt.Angle, opt.Brightness);
                _loop.Packets[index] = packet;
                Renders++;
            }
            // Cached USB frames never replace the editable preview's pixels.
            // Returning to a preview, pause or overlay must rebuild that image.
            _last = null;
            _preview = null;
            _failedMedia = null;
            _brightness = -1;
            if (request != _pending || _closing) return 1;
            int hold = _refresh.HoldMilliseconds(now, _panel.Model, true, _loop.LastSent != index);
            if (hold == 0)
            {
                Transfer(_panel, packet, now, _loop.LastSent == index);
                _loop.LastSent = index;
            }
            Report(label, clip: _clip.Info);
            return hold == 0 ? ScreenRefresh.PlaybackPoll : hold;
        }
        _loop = null;
        bool showTime = opt.Face is ScreenFace.Monitor or ScreenFace.Clock || opt.Overlay;
        var clock = showTime ? DateTime.Now : default;
        long minute = showTime ? clock.Ticks / TimeSpan.TicksPerMinute : -1;
        bool render = _last == null || _last.Face != opt.Face || _last.Angle != opt.Angle ||
            _last.FitImage != opt.FitImage || _last.Overlay != opt.Overlay ||
            _last.ImageHash != opt.ImageHash || _last.ClipHash != opt.ClipHash ||
            _index != index || minute != _minute || ScreenRenderer.ReadingsChanged(opt, _drawnSample, _sample);
        if (render)
        {
            ScreenRenderer.RenderPixels(opt, _sample, clock, request.Folder, _clip, index, _background, _pixels);
            _index = index;
            _minute = minute;
            _drawnSample = _sample;
            // A live preview may change while the physical display is black. Its black packet stays valid.
            if (_brightness != 0) _brightness = -1;
            Renders++;
        }
        _last = opt;
        _failedMedia = null;
        if (!view) _preview = null;
        else if (render || _preview == null)
        {
            var (w, _) = TrccProtocol.Canvas(opt.Angle);
            _preview = ScreenPreview.Publish(_preview, w, _pixels);
        }

        // Never show a stale image after the user switches off or changes the source during import.
        if (request != _pending || _closing) return 1;
        bool playing = opt.Face == ScreenFace.Motion && !ended && !request.Paused;
        int interval = playing ? ScreenRefresh.PlaybackPoll : 500;
        if (_panel != null)
        {
            _frame ??= new byte[TrccProtocol.FrameBytes];
            int brightness = black ? 0 : opt.Brightness;
            bool changed = _brightness != brightness;
            if (changed)
            {
                TrccProtocol.Encode(_pixels, _frame, opt.Angle, brightness);
                _brightness = brightness;
            }
            int hold = _refresh.HoldFrame(now, _panel.Model, _panel.LastTransfer, playing, black, changed);
            if (hold == 0)
            {
                Transfer(_panel, _frame, now, !changed);
                if (!playing) interval = ScreenRefresh.StaticInterval(_panel.LastTransfer);
            }
            else interval = hold;
        }
        if (!playing && needSamples)
            interval = (int)Math.Clamp(_nextSensor - now, 1, interval);
        if (!playing && showTime)
            interval = Math.Min(interval, 60000 - clock.Second * 1000 - clock.Millisecond);
        Report(label, _sample, _preview, _clip?.Info, view ? position : 0, ended);
        return interval;
    }

    private void Report(string message, MonitorSample sample = default, ScreenPreview? preview = null,
        ClipInfo? clip = null, int position = 0, bool ended = false)
    {
        // While in the tray, a keep-alive or a new playback frame normally has
        // no changes to publish. Avoid allocating an identical UI snapshot.
        bool connected = _panel != null;
        var transfer = _panel?.LastTransfer;
        if (_reported.Found == _found && _reported.Connected == connected && _reported.Message == message &&
            _reported.LastTransfer == transfer &&
            _reported.Sensors == sample && _reported.Preview == preview && _reported.Clip == clip &&
            _reported.Position == position && _reported.Ended == ended) return;
        var diagnostic = _error != null && message == _error ? _failure :
            new LogEvent(LogArea.Display, !_found ? LogState.Missing :
                _pending?.AllowOutput == false ? LogState.Preview : !_wanted ? LogState.Disabled :
                _other ? LogState.Trcc : !connected ? LogState.Searching :
                _brightness == 0 ? LogState.Dark : LogState.Written);
        _reported = new(_found, connected, message, sample, preview, clip, position, ended)
            { Diagnostic = diagnostic, LastTransfer = transfer };
        _notify(_reported);
    }

    private void SendBlack()
    {
        _frame ??= new byte[TrccProtocol.FrameBytes];
        bool repeated = _brightness == 0;
        if (!repeated)
        {
            TrccProtocol.EncodeBlack(_frame);
            _brightness = 0;
        }
        if (_panel != null) Transfer(_panel, _frame, Environment.TickCount64, repeated);
    }

    private void Transfer(IScreenPanel panel, byte[] packet, long tick, bool repeated)
    {
        _stage = LogArea.ScreenWrite;
        var start = Stopwatch.GetTimestamp();
        panel.Display(packet, _stop.Token);
        _transfers?.Written(start, true);
        _refresh.Sent(tick);
        TransferMilliseconds += (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Frames++;
        if (repeated) RepeatedFrames++;
    }

    private void CloseClip()
    {
        _loop = null;
        _clip?.Dispose();
        _clip = null;
    }

    private void ReleasePanel()
    {
        _loop = null;
        Volatile.Write(ref _transfers, null);
        _panel?.Dispose();
        _panel = null;
        _refresh = default;
        _brightness = -1;
    }

    internal sealed class LoopPackets(ScreenSettings options, int count)
    {
        internal const int Limit = 4 * 1024 * 1024 / TrccProtocol.FrameBytes;
        internal static bool Eligible(ScreenSettings settings, int frames) =>
            settings is { Face: ScreenFace.Motion, Loop: true, Overlay: false } && frames is > 1 and <= Limit;

        internal readonly ScreenSettings Options = options;
        internal readonly byte[]?[] Packets = new byte[count][];
        internal int LastSent = -1;
    }

    public async ValueTask CloseAsync(bool blackout)
    {
        if (_closing) return;
        _blackOnExit = blackout;
        _closing = true;
        _stop.CancelAfter(1800);
        _wake.Set();
        try
        {
            // The worker's own transfers are bounded, but a controller wedged inside a
            // driver must not hang the whole exit on it. After a final grace period the
            // cleanup is left to process teardown instead of waiting forever.
            await _pump.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        finally
        {
            if (_pump.IsCompleted)
            {
                _stop.Dispose();
                _wake.Dispose();
            }
            else
            {
                // The worker is still wedged inside its transfer. Release its
                // synchronization primitives whenever it finally unwinds, instead
                // of leaking them outright.
                _ = _pump.ContinueWith(_ =>
                {
                    _stop.Dispose();
                    _wake.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    public ValueTask DisposeAsync() => CloseAsync(false);
}
