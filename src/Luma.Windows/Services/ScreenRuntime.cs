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

    // Keep the pipe at its existing maximum 320×240 BGRA. Square screens are
    // centred, widescreen previews use a 4×4 box filter, neither is stretched.
    internal static ScreenPreview Adapt(ScreenPreview? previous, PanelFormat format, int angle, byte[] source)
    {
        var (width, height) = TrccPanel.Canvas(format, angle);
        if (format == PanelFormat.Classic) return Publish(previous, width, source);
        if (source.Length != TrccPanel.PixelBytes(format)) throw new InvalidDataException("预览缓冲区大小错误。");
        var (w, h) = TrccProtocol.Canvas(angle);
        byte[] buffer = previous?.PixelWidth == w ? previous._pixels : new byte[TrccProtocol.PixelBytes];
        int scale = format == PanelFormat.Wide ? 4 : 1;
        int left = (w - width / scale) / 2, top = (h - height / scale) / 2;
        lock (buffer)
        {
            Array.Clear(buffer);
            for (int y = 0; y < height; y += scale)
            {
                int offset = ((top + y / scale) * w + left) * 4;
                if (scale == 1)
                {
                    source.AsSpan(y * width * 4, width * 4).CopyTo(buffer.AsSpan(offset));
                    continue;
                }
                for (int x = 0; x < width; x += scale, offset += 4)
                {
                    int b = 0, g = 0, r = 0;
                    for (int row = 0; row < 4; row++)
                    {
                        int p = ((y + row) * width + x) * 4;
                        for (int col = 0; col < 4; col++, p += 4)
                        {
                            b += source[p];
                            g += source[p + 1];
                            r += source[p + 2];
                        }
                    }
                    buffer[offset] = (byte)((b + 8) >> 4);
                    buffer[offset + 1] = (byte)((g + 8) >> 4);
                    buffer[offset + 2] = (byte)((r + 8) >> 4);
                    buffer[offset + 3] = 255;
                }
            }
        }
        return new ScreenPreview(w, buffer);
    }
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

internal readonly record struct ScreenRequest(ScreenSettings Options, string Folder, bool AllowOutput,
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

    // Only a hidden, unadorned PM51 clip may skip an unchanged cell.
    // A long GIF hold or slow playback still has its own USB deadline.
    internal readonly int NextCell(long now, int remaining, bool followTimeline = false)
    {
        // 'now' is the playback sample, which can precede the actual send
        // by the time spent decoding or waiting to run. Count that work once.
        int due = (int)Math.Clamp(_due - now, 1, int.MaxValue);
        // A 125 ms frame that wakes 1 ms late should not push every later
        // frame back by that millisecond. Recover at most 5 ms per transfer.
        // An edit that wakes the thread does not reset the last USB send.
        int earliest = followTimeline ? Math.Max(1, due - KeepAlive + PlaybackPoll - 5) : PlaybackPoll;
        return Math.Min(due, Math.Max(earliest, remaining));
    }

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
    private readonly Action? _blackEncoded;
    private readonly Func<DateTime>? _localNow;
    private readonly Task _pump;
    private readonly Playback _playback = new();
    private readonly ScreenRenderer.Background _background = new();
    private readonly ScreenPackets _packets = new();
    private PanelFormat _format;
    private ScreenRefresh _refresh;
    // Compare on the dispatcher's stack. Publish a single immutable reference
    // across threads only when the display command actually changed.
    private sealed class Published(ScreenRequest request) { internal readonly ScreenRequest Value = request; }
    private volatile Published? _pending;
    private volatile bool _closing, _blackOnExit;
    private ScreenReport _reported = ScreenReport.Initial;
    private readonly IScreenBus _bus;
    private IScreenPanel? _panel;
    private ScreenClip? _clip;
    private LoopPackets? _loop;
    private byte[]? _pixels, _frame;
    private int _frameLength;
    private ScreenPreview? _preview;
    private ScreenSettings? _last, _failedMedia;
    private MonitorSample _sample, _drawnSample;
    private int _index = -1, _brightness = -1;
    private long _minute = -1, _nextSensor, _nextFind, _nextTry, _nextConflict, _generation = -1, _seek = -1;
    private bool _found, _other, _wanted, _directCpu;
    private string? _error;
    private LogEvent _failure;
    private LogArea _stage;
    private string _panelLabel = "";
    internal int Frames { get; private set; }
    internal int RepeatedFrames { get; private set; }
    internal int Renders { get; private set; }
    internal int CanvasBytes => Volatile.Read(ref _pixels)?.Length ?? 0;
    internal long TransferMilliseconds { get; private set; }
    internal OutputActivity? Transfers => Volatile.Read(ref _transfers);
    private OutputActivity? _transfers;

    internal ScreenRuntime(Action<ScreenReport> notify, IScreenBus? bus = null, Action? blackEncoded = null,
        Func<DateTime>? localNow = null)
    {
        _notify = notify;
        _blackEncoded = blackEncoded;
        _localNow = localNow;
        _bus = bus ?? new ScreenBus();
        // A frame performs hundreds of ordered USB transfers. Keep the
        // complete stream on one worker, independent of the pool used by RGB and IPC.
        _pump = Task.Factory.StartNew(Run, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    // Commands are serialized on the WPF dispatcher. Neither codec nor USB work runs there.
    public void Update(in ScreenRequest request)
    {
        if (_closing || _pending is { } last && last.Value == request) return;
        _pending = new(request);
        _wake.Set();
    }

    // Use the same monotonic time base as the high-resolution wait, including
    // for short remainders just before a held frame's next USB deadline.
    private static long ToMilliseconds(long timestamp) =>
        Stopwatch.GetElapsedTime(0, timestamp).Ticks / TimeSpan.TicksPerMillisecond;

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
                var pending = _pending;
                if (_closing || pending == null) continue;
                ref readonly var request = ref pending.Value;
                long started = Stopwatch.GetTimestamp();
                long now = ToMilliseconds(started);
                try
                {
                    _stage = LogArea.Display;
                    int interval = Process(pending, now, out bool playing);
                    var remaining = TimeSpan.FromMilliseconds(interval) - Stopwatch.GetElapsedTime(started);
                    delay = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
                    if (playing && _panel != null && remaining > TimeSpan.Zero)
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
                    _bus.ReleaseSensors();
                    _sample = default;
                    _nextSensor = 0;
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
            if (_blackOnExit && _panel != null && _pending?.Value.AllowOutput == true)
            {
                try { SendBlack(); }
                catch (Exception) { }
            }
            ReleasePanel();
            CloseClip();
            _background.Dispose();
            _packets.Dispose();
            _bus.ReleaseSensors();
        }
    }

    private bool Current(Published request) => !_closing && ReferenceEquals(request, _pending);

    private int Process(Published pending, long now, out bool playing)
    {
        playing = false;
        ref readonly var request = ref pending.Value;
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
        if (!Current(pending)) return 1;
        if (_panel != null && (!wants || _other))
        {
            // A newer request (including an exit blackout) still owns the
            // panel if it superseded the disable while we were encoding.
            if (!opt.Enabled && request.AllowOutput && !_other && !SendBlack(pending)) return 1;
            ReleasePanel();
        }
        if (wants && _found && !_other && _panel == null && now >= _nextTry)
        {
            _panel = _bus.Connect(_stop.Token);
            SelectFormat(_panel.Format);
            Volatile.Write(ref _transfers, new OutputActivity());
            var size = TrccPanel.Canvas(_format, 0);
            _panelLabel = $"已连接  ·  {size.Width} × {size.Height}  ·  PM {_panel.Model}";
            _error = null;
            // A blocking handshake may have outlived the desktop. Let the
            // latest request decide whether to keep or release this panel.
            if (!Current(pending)) return 1;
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
            _bus.ReleaseSensors();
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
                    if (!SendBlack(pending)) return 1;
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
            _packets.ReleaseEncoder();
            _last = null;
            if (_panel == null) _frame = null;
            Report(label);
            return delay;
        }

        bool needSamples = opt.Face == ScreenFace.Monitor || opt.Overlay && opt.Face is ScreenFace.Picture or ScreenFace.Motion;
        bool directCpu = opt.DirectCpu && _panel != null && !black && wants;
        if (!needSamples)
        {
            _bus.ReleaseSensors();
            _sample = default;
            _nextSensor = 0;
        }
        else if (now >= _nextSensor || _last?.UpdateSeconds != opt.UpdateSeconds || _directCpu != directCpu)
        {
            _sample = _bus.ReadSensors(directCpu);
            _directCpu = directCpu;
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

        if (!view && !black && !request.Paused && _panel != null && _clip != null &&
            LoopPackets.Eligible(opt, _clip.Info.Count, _format))
        {
            // The tray only needs the USB representation. Populate slots on
            // demand, never decode ahead or change the media clock.
            if (_loop?.Options != opt)
            {
                _frame = null;
                _loop = new LoopPackets(opt, _clip.Info.Count);
            }
            if (_loop.Get(index) is not { } packet)
            {
                _pixels ??= new byte[TrccPanel.PixelBytes(_format)];
                ScreenRenderer.RenderPixels(opt, default, default, request.Folder, _clip, index, _background, _pixels, _format);
                packet = _packets.Encode(_format, _loop.TakeBuffer(), _pixels, opt.Angle, opt.Brightness);
                _loop.Store(index, packet, _format);
                if (_loop.Complete)
                {
                    // A fully cached loop only needs its encoded packets.
                    _pixels = null;
                    _packets.ReleaseEncoder();
                }
                Renders++;
            }
            // Cached USB frames never replace the editable preview's pixels.
            // Returning to a preview, pause or overlay must rebuild that image.
            _last = null;
            _preview = null;
            _failedMedia = null;
            _brightness = -1;
            if (!Current(pending)) return 1;
            playing = true;
            byte model = _panel.Model;
            int hold = _refresh.HoldMilliseconds(now, model, true, _loop.LastSent != index);
            if (hold == 0)
            {
                if (!TryTransfer(_panel, packet, _loop.LastSent == index, pending)) return 1;
                _loop.LastSent = index;
            }
            Report(label, clip: _clip.Info);
            return model == 51 ? NextCell(now, _clip, index, opt.SpeedPercent) :
                ScreenRefresh.PlaybackPoll;
        }
        _loop = null;
        // An unchanged photo in the tray only needs a packet. Rebuild its
        // canvas on preview, edits or reconnection, never on a keep-alive.
        bool packetOnly = !view && !black && _panel != null && opt.Face == ScreenFace.Picture && !opt.Overlay;
        bool showTime = opt.Face is ScreenFace.Monitor or ScreenFace.Clock || opt.Overlay;
        var clock = showTime ? _localNow?.Invoke() ?? DateTime.Now : default;
        long minute = showTime ? clock.Ticks / TimeSpan.TicksPerMinute : -1;
        bool render = _pixels == null && (!packetOnly || _frame == null || _brightness != opt.Brightness) ||
            _last == null || _last.Face != opt.Face || _last.Angle != opt.Angle ||
            _last.FitImage != opt.FitImage || _last.Overlay != opt.Overlay ||
            _last.ImageHash != opt.ImageHash || _last.ClipHash != opt.ClipHash ||
            _index != index || minute != _minute || ScreenRenderer.ReadingsChanged(opt, _drawnSample, _sample);
        if (render)
        {
            _pixels ??= new byte[TrccPanel.PixelBytes(_format)];
            ScreenRenderer.RenderPixels(opt, _sample, clock, request.Folder, _clip, index, _background, _pixels, _format);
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
            _preview = ScreenPreview.Adapt(_preview, _format, opt.Angle, _pixels!);
        }

        // Never show a stale image after the user switches off or changes the source during import.
        if (!Current(pending)) return 1;
        playing = opt.Face == ScreenFace.Motion && !ended && !request.Paused;
        int interval = playing ? ScreenRefresh.PlaybackPoll : 500;
        if (_panel != null)
        {
            int brightness = black ? 0 : opt.Brightness;
            bool changed = _brightness != brightness || _frame == null;
            if (changed)
            {
                _frameLength = _packets.EncodeInto(_format, ref _frame, _pixels, opt.Angle, brightness,
                    exact: brightness == 0 || packetOnly);
                _brightness = brightness;
                // JPEG encoding can outlive an incoming power or media edit.
                if (!Current(pending))
                {
                    _brightness = -1;
                    return 1;
                }
            }
            byte model = _panel.Model;
            int hold = _refresh.HoldFrame(now, model, _panel.LastTransfer, playing, black, changed);
            if (hold == 0)
            {
                if (!TryTransfer(_panel, _frame.AsSpan(0, _frameLength), !changed, pending)) return 1;
                if (!playing) interval = ScreenRefresh.StaticInterval(_panel.LastTransfer);
            }
            else interval = hold;
            if (playing && model == 51 && !view && !opt.Overlay && !black && _clip != null)
                interval = NextCell(now, _clip, index, opt.SpeedPercent);
            if (packetOnly && _pixels != null)
            {
                _pixels = null;
                _packets.ReleaseEncoder();
            }
        }
        if (!playing && needSamples)
            interval = (int)Math.Clamp(_nextSensor - now, 1, interval);
        if (!playing && showTime)
            interval = Math.Min(interval, 60000 - clock.Second * 1000 - clock.Millisecond);
        Report(label, _sample, _preview, _clip?.Info, view ? position : 0, ended);
        return interval;
    }

    private int NextCell(long now, ScreenClip clip, int index, int speed)
    {
        // Restrict phase correction to the proven grouped PM51 path and to
        // source frames that can be delivered at the target 8 fps or slower.
        bool follow = ScreenRefresh.StaticInterval(_panel?.LastTransfer) > ScreenRefresh.KeepAlive &&
            clip.FrameDuration(index) * 100 >= ScreenRefresh.PlaybackPoll * speed;
        return _refresh.NextCell(now, _playback.Until(clip.FrameEnd(index)), follow);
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
                _pending?.Value.AllowOutput == false ? LogState.Preview : !_wanted ? LogState.Disabled :
                _other ? LogState.Trcc : !connected ? LogState.Searching :
                _brightness == 0 ? LogState.Dark : LogState.Written);
        _reported = new(_found, connected, message, sample, preview, clip, position, ended)
            { Diagnostic = diagnostic, LastTransfer = transfer };
        _notify(_reported);
    }

    // Only the explicit shutdown blackout is independent of the render request.
    private bool SendBlack(Published? pending = null)
    {
        bool repeated = _brightness == 0 && _frame != null;
        if (!repeated)
        {
            _frame = _packets.Encode(_format, _frame, null, 0, 0);
            _frameLength = _frame.Length;
            _brightness = 0;
            if (pending != null) _blackEncoded?.Invoke();
        }
        return _panel == null || TryTransfer(_panel, _frame.AsSpan(0, _frameLength), repeated, pending);
    }

    private bool TryTransfer(IScreenPanel panel, ReadOnlySpan<byte> packet, bool repeated, Published? pending)
    {
        // TRCC can start during a blocking handshake, sensor read or encode.
        // Refresh after that work, only on first transfer, disable and exit.
        // Normal playback and keep-alives retain their existing watchdog.
        if ((panel.LastTransfer == null || pending == null || !pending.Value.Options.Enabled) && _bus.RefreshBusy())
        {
            _other = true;
            ReleasePanel();
            return false;
        }
        if (pending != null && !Current(pending))
        {
            _brightness = -1;
            return false;
        }
        _stage = LogArea.ScreenWrite;
        var start = Stopwatch.GetTimestamp();
        panel.Display(packet, _stop.Token);
        _transfers?.Written(start, true);
        _refresh.Sent(ToMilliseconds(start));
        TransferMilliseconds += (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Frames++;
        if (repeated) RepeatedFrames++;
        return true;
    }

    private void CloseClip()
    {
        _loop = null;
        _clip?.Dispose();
        _clip = null;
    }

    private void SelectFormat(PanelFormat format)
    {
        if (_format == format) return;
        _format = format;
        _packets.ReleaseEncoder();
        _frame = _pixels = null;
        _loop = null;
        _preview = null;
        _last = null;
        _brightness = -1;
        _background.Clear();
    }

    private void ReleasePanel()
    {
        _loop = null;
        Volatile.Write(ref _transfers, null);
        _panel?.Dispose();
        _panel = null;
        SelectFormat(PanelFormat.Classic);
        _refresh = default;
        _brightness = -1;
    }

    internal sealed class LoopPackets(ScreenSettings options, int count)
    {
        private const int Budget = 4 * 1024 * 1024;
        internal const int Limit = Budget / TrccProtocol.FrameBytes;
        internal static bool Eligible(ScreenSettings settings, int frames, PanelFormat format = PanelFormat.Classic) =>
            settings is { Face: ScreenFace.Motion, Loop: true, Overlay: false } && frames is > 1 and <= Limit &&
            (format != PanelFormat.Wide || frames <= Budget / TrccPanel.Aligned(TrccPanel.JpegLimit - 1));

        internal readonly ScreenSettings Options = options;
        internal int LastSent = -1;
        internal bool Complete => _stored == _cells.Length;

        // A small animated area often shares most of its RGB565 pixels
        // with the first decoded frame. Store only changed blocks against
        // that immutable reference. Seeking never needs to replay a chain.
        private const int Block = 128;
        private readonly record struct Cell(byte[]? Bytes, ushort[]? Blocks);
        private readonly Cell[] _cells = new Cell[count];
        private byte[]? _reference, _scratch;
        private int _stored, _loaded = -1;

        internal byte[]? Get(int index)
        {
            var cell = _cells[index];
            if (cell.Blocks == null) return cell.Bytes;
            if (_loaded == index) return _scratch;
            _scratch ??= new byte[_reference!.Length];
            _reference!.CopyTo(_scratch, 0);
            for (int i = 0; i < cell.Blocks.Length; i++)
                cell.Bytes!.AsSpan(i * Block, Block).CopyTo(_scratch.AsSpan(cell.Blocks[i] * Block));
            _loaded = index;
            return _scratch;
        }

        // There is one LCD owner. A transfer always finishes before either
        // the decoder or the next Get can reuse its scratch packet.
        internal byte[]? TakeBuffer()
        {
            _loaded = -1;
            var buffer = _scratch;
            _scratch = null;
            return buffer;
        }

        internal void Store(int index, byte[] packet, PanelFormat format)
        {
            _stored++;
            _cells[index] = new(packet, null);
            // JPEG packets are already compressed. Reserve space for the
            // full scratch packet even in a mix of dense and sparse frames.
            if (format == PanelFormat.Wide || _cells.Length < 4 || packet.Length > TrccProtocol.FrameBytes ||
                (_cells.Length + 1) * packet.Length > Budget) return;
            if (_reference == null) { _reference = packet; return; }
            if (packet.Length != _reference.Length || packet.Length % Block != 0) return;
            Span<ushort> blocks = stackalloc ushort[TrccProtocol.FrameBytes / Block];
            int changed = 0;
            for (int offset = 0; offset < packet.Length; offset += Block)
            {
                if (packet.AsSpan(offset, Block).SequenceEqual(_reference.AsSpan(offset, Block))) continue;
                if ((changed + 1) * (Block + sizeof(ushort)) > packet.Length / 2) return;
                blocks[changed++] = (ushort)(offset / Block);
            }
            byte[] bytes = new byte[changed * Block];
            for (int i = 0; i < changed; i++)
                packet.AsSpan(blocks[i] * Block, Block).CopyTo(bytes.AsSpan(i * Block));
            _cells[index] = new(bytes, blocks[..changed].ToArray());
            _scratch = packet;
            _loaded = index;
        }

        internal int RetainedBytes => (_scratch?.Length ?? 0) +
            _cells.Sum(c => (c.Bytes?.Length ?? 0) + (c.Blocks?.Length ?? 0) * sizeof(ushort));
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
