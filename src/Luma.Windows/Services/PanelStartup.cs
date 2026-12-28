namespace Luma.Windows.Services;

// The task owns the initial pin until the tray releases it. A synchronous
// filesystem call can outlive both its deadline and the dispatcher.
internal sealed class PanelStartup : IDisposable
{
    private readonly CancellationTokenSource _budget;
    private readonly Task<(bool Allowed, FileStream? Pin)> _check;
    private bool _disposed;

    internal PanelStartup(Func<CancellationToken, (bool Allowed, FileStream? Pin)> check, int milliseconds)
    {
        _budget = new CancellationTokenSource(milliseconds);
        var token = _budget.Token;
        _check = Task.Run(() => check(token), token);
    }

    internal async Task<bool> WaitAsync()
    {
        var token = _budget.Token;
        try
        {
            var result = await _check.WaitAsync(token);
            // The dispatcher may have been busy past the deadline.
            return result.Allowed && !token.IsCancellationRequested;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _budget.Cancel();
        _budget.Dispose();
        // Never block exit on the check. Even if it was inside FileStream.Open
        // when cancelled, its handle is closed as soon as the call returns.
        _ = _check.ContinueWith(task => task.Result.Pin?.Dispose(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
