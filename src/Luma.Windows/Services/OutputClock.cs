using Luma.Core.Hardware;

namespace Luma.Windows.Services;

/// <summary>Sample the current scene when the panel is hidden. A Windows message
/// backlog on the tray dispatcher must not pause an otherwise healthy output.</summary>
internal sealed class OutputClock(OutputRouter output) : IDisposable
{
    private readonly Lock _gate = new();
    private Timer? _timer;
    private TimeSpan _interval;
    private Preferences? _animated, _lastSettings;
    private LightingState _state;
    private long _origin, _lastSend;
    private HeaderPhase _phase, _lastPhase;
    private Rgb _lastColor;
    private bool _closed;

    // The dispatcher owns user intent. Only this snapshot crosses to the timer.
    // Neither the UI nor the timer waits for the hardware to complete a frame.
    internal void Schedule(Preferences settings, LightingState state, long origin, HeaderPhase phase,
        TimeSpan interval)
    {
        lock (_gate)
        {
            if (_closed) return;
            _animated = interval == TimeSpan.Zero ? null : settings;
            _state = state;
            _origin = origin;
            _phase = phase;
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
            var color = _state.ColorAt(Stopwatch.GetElapsedTime(_origin).TotalSeconds);
            Send(_animated, color, false);
            // Never queue catch-up ticks. Skip to the current point in the effect.
            _timer!.Change(_interval, Timeout.InfiniteTimeSpan);
        }
    }

    private void Send(Preferences settings, Rgb color, bool refresh)
    {
        // Quantization can repeat the same color near the end of a breath. Keep
        // the heartbeat for connection retries and conflict detection.
        long now = Environment.TickCount64;
        if (!refresh && ReferenceEquals(settings, _lastSettings) && _lastColor == color &&
            _lastPhase == _phase && now - _lastSend < 950) return;
        output.Send(settings, color, refresh, _phase);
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
