using Luma.Core.Hardware;

namespace Luma.Windows.Services;

/// <summary>Sample the current scene independently of the panel. A Windows message
/// backlog on the tray dispatcher must not pause an otherwise healthy output.</summary>
internal sealed class OutputClock(OutputRouter output) : IDisposable
{
    private readonly Lock _gate = new();
    private Timer? _timer;
    private TimeSpan _interval;
    private Preferences? _animated, _lastSettings;
    private LightingState _state;
    private long _origin, _lastSend, _deadline = Never;
    private HeaderPhase _phase, _lastPhase;
    private Rgb _lastColor;
    private bool _closed;
    private static readonly long Never = long.MaxValue;

    // The dispatcher owns user intent. Only this snapshot crosses to the timer.
    // Neither the UI nor the timer waits for the hardware to complete a frame.
    // deadline (a Stopwatch timestamp) bounds how long the snapshot may speak for the
    // user: the dispatcher cannot re-evaluate rules while it is blocked, so the clock
    // itself must stop replaying a manual override or header-test diagnostic once its
    // window has passed. The next dispatcher tick reschedules a fresh, valid snapshot.
    internal void Schedule(Preferences settings, LightingState state, long origin, HeaderPhase phase,
        TimeSpan interval, long? deadline = null)
    {
        lock (_gate)
        {
            if (_closed) return;
            _animated = interval == TimeSpan.Zero ? null : settings;
            _state = state;
            _origin = origin;
            _phase = phase;
            _deadline = deadline ?? Never;
            if (interval == _interval) return;
            _interval = interval;
            if (_animated == null) _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            else (_timer ??= new Timer(Pulse)).Change(interval, Timeout.InfiniteTimeSpan);
        }
    }

    internal void Publish(Preferences settings, Rgb color, bool refresh, HeaderPhase phase)
    {
        lock (_gate)
        {
            if (_closed) return;
            _phase = phase;
            Send(settings, color, refresh);
        }
    }

    private void Pulse(object? _)
    {
        lock (_gate)
        {
            if (_closed || _animated == null) return;
            // Only the background pulse is bounded by the deadline. An explicit publish
            // from a user action must always go through, even in the instant its window
            // has just closed. A stale snapshot stays quiet but keeps the timer armed,
            // so a later schedule with an unchanged interval resumes without a gap.
            bool stale = Stopwatch.GetTimestamp() >= _deadline;
            if (!stale)
            {
                var color = _state.ColorAt(Stopwatch.GetElapsedTime(_origin).TotalSeconds);
                Send(_animated, color, false, true);
            }
            // Never queue catch-up ticks. Skip to the current point in the effect.
            _timer!.Change(_interval, Timeout.InfiniteTimeSpan);
        }
    }

    private void Send(Preferences settings, Rgb color, bool refresh, bool animation = false)
    {
        // A quantized plateau can start before a slower device reaches the
        // last color. Complete its pending mode on an existing timer tick.
        // Otherwise keep only the heartbeat for retries and conflict checks.
        long now = Environment.TickCount64;
        if (!refresh && ReferenceEquals(settings, _lastSettings) && _lastColor == color &&
            _lastPhase == _phase && now - _lastSend < 950 && !(animation && output.NeedsRepeat)) return;
        output.Send(settings, color, refresh, _phase, animation);
        _lastSettings = settings;
        _lastColor = color;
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
        }
    }
}
