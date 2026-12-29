using System.Threading.Tasks.Sources;
using Luma.Windows.Services;

namespace Luma.Windows.Hardware;

// One owner, one short in-flight delay, always awaited before the next command.
// Avoid a timer task per packet and never change the system timer resolution.
internal sealed class UsbPause : IValueTaskSource, IDisposable
{
    private readonly FrameAlarm _alarm;
    private ManualResetValueTaskSourceCore<bool> _ready;
    private CancellationToken _token;

    internal UsbPause()
    {
        _ready.RunContinuationsAsynchronously = true;
        _alarm = new(_ => _ready.SetResult(true));
    }

    internal ValueTask Wait(int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (milliseconds is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        _ready.Reset();
        _token = token;
        if (_alarm.Start(TimeSpan.FromMilliseconds(milliseconds))) return new ValueTask(this, _ready.Version);
        return new ValueTask(Task.Delay(milliseconds, token));
    }

    public ValueTaskSourceStatus GetStatus(short token) => _ready.GetStatus(token);
    public void GetResult(short token)
    {
        _ready.GetResult(token);
        _token.ThrowIfCancellationRequested();
    }
    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) => _ready.OnCompleted(continuation, state, token, flags);
    public void Dispose() => _alarm.Dispose();
}
