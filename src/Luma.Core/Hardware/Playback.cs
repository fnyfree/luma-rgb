namespace Luma.Core.Hardware;

/// <summary>Time is independent of USB completion. Slow displays skip frames, never accumulate a backlog.</summary>
public sealed class Playback
{
    private long _at;
    private double _position;
    private int _duration, _rate = 100;
    private bool _loop = true, _paused;

    public void Start(long now, int duration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(duration);
        _at = now;
        _duration = duration;
        _position = 0;
        _paused = false;
        _rate = 100;
        _loop = true;
    }

    public int Update(long now, bool paused, bool loop, int speed, int? seek = null)
    {
        if (_duration <= 0) throw new InvalidOperationException("播放器尚未打开媒体。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(speed);
        if (!_paused) _position += Math.Max(0, now - _at) * (_rate / 100d);
        _position = _loop ? _position % _duration : Math.Min(_position, _duration);
        if (seek is int offset) _position = Math.Clamp(offset, 0, _duration - 1);
        _at = now;
        _paused = paused;
        _loop = loop;
        _rate = speed;
        if (loop && _position == _duration) _position = 0;
        return (int)_position;
    }

    public static int Find(int[] times, int position)
    {
        int index = Array.BinarySearch(times, position);
        return index >= 0 ? index : Math.Max(0, ~index - 1);
    }

    // Use the fractional playhead after Update. A rounded-down timestamp
    // would wake a slow clip too late, especially after a speed change.
    internal int Until(int end) => (int)Math.Ceiling((end - _position) * 100 / _rate);
}
