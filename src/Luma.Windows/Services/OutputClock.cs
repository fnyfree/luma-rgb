using Luma.Core.Hardware;

namespace Luma.Windows.Services;

/// <summary>Sample the current scene independently of the panel. A Windows message
/// backlog on the tray dispatcher must not pause an otherwise healthy output.</summary>
internal sealed class OutputClock(OutputRouter output) : IDisposable
{
    private readonly Lock _gate = new();
    private Timer? _timer;
    private FrameAlarm? _precise;
    private bool _coarseOnly;
    private TimeSpan _interval;
    private int _windowMs, _nextWindowMs, _slicesLeft;
    private long _windowStart;
    private TimeSpan _slice;
    private Preferences? _animated, _lastSettings;
    private LightingState _state;
    private long _origin, _lastSend, _deadline = Never;
    private HeaderPhase _phase, _lastPhase;
    private Rgb _lastColor, _windowColor;
    private Rgb? _lastBoardColor;
    private bool _closed;
    private static readonly long Never = long.MaxValue;

    // The dispatcher owns user intent. Only this snapshot crosses to the timer.
    // Neither the UI nor the timer waits for the hardware to complete a frame.
    // deadline (a Stopwatch timestamp) bounds how long the snapshot may speak for the
    // user: the dispatcher cannot re-evaluate rules while it is blocked, so the clock
    // itself must stop replaying a manual override or header-test diagnostic once its
    // window has passed. The next dispatcher tick reschedules a fresh, valid snapshot.
    internal void Schedule(Preferences settings, LightingState state, long origin, HeaderPhase phase,
        TimeSpan interval, long? deadline = null, int windowMs = 0)
    {
        lock (_gate)
        {
            if (_closed) return;
            bool sameRamp = _origin == origin && _state.Scene == state.Scene &&
                _state.Level == state.Level && _phase == phase && _interval == interval;
            if (!sameRamp) _slicesLeft = 0;
            _animated = interval == TimeSpan.Zero ? null : settings;
            _state = state;
            _origin = origin;
            _phase = phase;
            _deadline = deadline ?? Never;
            _nextWindowMs = windowMs;
            // A new latency estimate is not a new effect. Finish the current
            // window without rearming the timer halfway through a ramp.
            if (sameRamp && _windowMs > 0 && windowMs > 0) return;
            if (interval == _interval && windowMs == _windowMs) return;
            _slicesLeft = 0;
            _windowMs = windowMs;
            _interval = interval;
            if (_animated == null)
            {
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                ReleaseAlarm();
            }
            else Arm(interval);
        }
    }

    internal void Publish(Preferences settings, Rgb color, bool refresh, HeaderPhase phase)
    {
        lock (_gate)
        {
            if (_closed) return;
            _phase = phase;
            // A refresh can publish halfway through a window without changing
            // the scene. Never let the next fast sample replay the old target.
            _windowColor = color;
            Send(settings, color, refresh);
        }
    }

    private void Pulse(object? sender)
    {
        lock (_gate)
        {
            if (_closed || _animated == null || !ReferenceEquals(sender, _precise)) return;
            // Only the background pulse is bounded by the deadline. An explicit publish
            // from a user action must always go through, even in the instant its window
            // has just closed. A stale snapshot stays quiet but keeps the timer armed,
            // so a later schedule with an unchanged interval resumes without a gap.
            var delay = _interval;
            long tick = Stopwatch.GetTimestamp();
            bool stale = tick >= _deadline;
            if (!stale)
            {
                double seconds = Stopwatch.GetElapsedTime(_origin, tick).TotalSeconds;
                var color = _state.ColorAt(seconds);
                delay = NextDelay(seconds, tick, out bool intermediate);
                // On a board the first and last ports are latched at different
                // times. Target the middle of the transfer, bounded by the next
                // rule change. Never predict manual commands or blackouts.
                if (!intermediate)
                {
                    double lead = Math.Min(_windowMs * .0005, .060);
                    _windowColor = lead > 0 && _phase == HeaderPhase.None && color != Rgb.Black &&
                        tick + (long)(lead * Stopwatch.Frequency) < _deadline
                        ? _state.ColorAt(seconds + lead) : color;
                }
                Send(_animated, color, false, new AnimationSample(_state.Scene.Effect, _windowMs > 0 ? _windowColor : null));
            }
            else _slicesLeft = 0;
            // Never queue catch-up ticks. Skip to the current point in the effect.
            Arm(delay);
        }
    }

    private TimeSpan NextDelay(double seconds, long tick, out bool intermediate)
    {
        intermediate = false;
        if (_windowMs == 0) return Effects.BreathDelay(_state.Scene, _state.Level, seconds, _interval);

        // Keep each board window intact even if one intermediate tick wakes
        // a little late. Never make up a long stall with a burst of old frames.
        if (_slicesLeft > 0)
        {
            var remaining = TimeSpan.FromMilliseconds(_windowMs) - Stopwatch.GetElapsedTime(_windowStart, tick);
            while (_slicesLeft > 0)
            {
                _slicesLeft--;
                var delay = remaining - _slice * _slicesLeft;
                if (delay < _slice * .60) continue;
                intermediate = true;
                return delay;
            }
        }
        _windowMs = _nextWindowMs;
        _windowStart = tick;
        int count = Effects.BreathSlices(_state.Scene, _state.Level, seconds, _interval, _windowMs);
        _slicesLeft = count - 1;
        return _slice = TimeSpan.FromMilliseconds(_windowMs / (double)count);
    }

    private void Arm(TimeSpan delay)
    {
        if (!_coarseOnly && _state.Scene.Effect == Effect.Breathe && _interval.TotalMilliseconds < 100)
        {
            if (_precise == null)
            {
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                _precise = new FrameAlarm(Pulse);
            }
            if (_precise.Start(delay)) return;
            _coarseOnly = true;
        }
        ReleaseAlarm();
        (_timer ??= new Timer(Pulse, null, Timeout.Infinite, Timeout.Infinite)).Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void ReleaseAlarm()
    {
        _precise?.Dispose();
        _precise = null;
    }

    private void Send(Preferences settings, Rgb color, bool refresh, AnimationSample? sample = null)
    {
        // A quantized plateau can start before a slower device reaches the
        // last color. Complete its pending write on an existing timer tick.
        // Otherwise keep only the heartbeat for retries and conflict checks.
        long now = Environment.TickCount64;
        if (!refresh && ReferenceEquals(settings, _lastSettings) && _lastColor == color &&
            _lastBoardColor == sample?.BoardColor && _lastPhase == _phase &&
            now - _lastSend < 950 && !(sample.HasValue && output.NeedsRepeat)) return;
        // The active scene may come from a schedule rather than the manual preset.
        output.Send(settings, color, refresh, _phase, sample);
        _lastSettings = settings;
        _lastColor = color;
        _lastBoardColor = sample?.BoardColor;
        _lastPhase = _phase;
        _lastSend = now;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _animated = null;
            _timer?.Dispose();
            ReleaseAlarm();
        }
    }
}
