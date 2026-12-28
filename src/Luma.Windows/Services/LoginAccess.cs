namespace Luma.Windows.Services;

// Scheduler RPCs cannot be recalled after dispatch. Check a monotonic deadline
// both between store operations and after the Windows-specific preflight reads.
internal sealed class LoginDeadline(TimeSpan timeout)
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private int _state; // 0 reading, 1 a mutation was attempted, 2 expired

    internal void Check(bool writing = false)
    {
        if (Stopwatch.GetElapsedTime(_start) >= timeout ||
            (writing ? Interlocked.CompareExchange(ref _state, 1, 0) : Volatile.Read(ref _state)) == 2)
            throw new TimeoutException();
    }

    internal bool Expire() => Interlocked.Exchange(ref _state, 2) == 1;
}

// One per session, shared by all settings page instances. A timed-out worker
// may finish disposing its COM objects, but cannot initiate another mutation,
// keep the tray alive or race a new settings operation in this process.
internal sealed class LoginAccess
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(4);
    private readonly object _gate = new();
    private Task? _write;
    private bool _closed;
    private int _busy; // 0 idle, 1 applying settings, 2 reading or draining
    internal bool Updating => Volatile.Read(ref _busy) == 1;

    private sealed class CheckedStore(ILoginStore store, LoginDeadline deadline) : ILoginStore
    {
        public string Program => store.Program;
        public LoginTask Task { get { deadline.Check(); return store.Task; } }
        public string? Run
        {
            get { deadline.Check(); return store.Run; }
            set { deadline.Check(writing: true); store.Run = value; }
        }
        public void Create() { deadline.Check(writing: true); store.Create(); }
        public void Upgrade() { deadline.Check(writing: true); store.Upgrade(); }
        public void Remove() { deadline.Check(writing: true); store.Remove(); }
    }

    internal Task<(LoginMode Mode, string? Error)> ReadAsync(LoginMode? change, bool elevated,
        Func<LoginDeadline, ILoginStore> open, TimeSpan timeout)
    {
        lock (_gate)
        {
            if (_closed) throw new IOException("正在退出，无法更改登录设置。");
            if (Volatile.Read(ref _busy) != 0)
                throw new IOException("Windows 仍在处理上次登录设置，请稍后重新打开设置。");
            Volatile.Write(ref _busy, change.HasValue ? 1 : 2);
            var operation = RunAsync(change, elevated, open, timeout);
            _write = change.HasValue ? operation : null;
            return operation;
        }
    }

    // Seal against new writes before taking the snapshot. Join only the
    // original, bounded change (including rollback), never the underlying RPC.
    internal Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            return _write is { IsCompleted: false } pending ? pending : Task.CompletedTask;
        }
    }

    private async Task<(LoginMode Mode, string? Error)> RunAsync(LoginMode? change, bool elevated,
        Func<LoginDeadline, ILoginStore> open, TimeSpan timeout)
    {
        var deadline = new LoginDeadline(timeout);
        var worker = Task.Run(() =>
        {
            deadline.Check();
            var inner = open(deadline);
            using var lifetime = inner as IDisposable;
            var store = new CheckedStore(inner, deadline);
            string? error = null;
            try
            {
                if (change is { } mode) Startup.Change(store, mode, elevated);
            }
            catch (Exception e) when (e is not (TimeoutException or OutOfMemoryException or StackOverflowException))
            {
                error = e is IOException ? e.Message : "修改登录启动失败，请检查权限后重试。";
            }
            var current = Startup.Read(store);
            // RegisterTask can finish after the caller has timed out. Report
            // any surviving Run entry on the next read, never clear it here.
            if (error == null && current is (LoginMode.Automatic or LoginMode.LoginOnly) && store.Run is { } run)
                error = string.Equals(run, Startup.Command(store.Program), StringComparison.OrdinalIgnoreCase)
                    ? "当前目录有两条登录启动项。请关闭登录启动，再重新选择启动方式。"
                    : "普通启动项指向其他程序或目录，请先检查 Windows 启动项。";
            return (current, error);
        });
        try
        {
            var result = await worker.WaitAsync(timeout).ConfigureAwait(false);
            deadline.Check();
            return result;
        }
        catch (TimeoutException)
        {
            throw new IOException(deadline.Expire()
                ? "修改登录启动超时，结果尚未确认。请稍后重新打开设置核对。"
                : "读取登录启动超时，请稍后重新打开设置。");
        }
        finally
        {
            if (worker.IsCompleted)
            {
                _ = worker.Exception;
                Volatile.Write(ref _busy, 0);
            }
            else
            {
                Volatile.Write(ref _busy, 2);
                _ = worker.ContinueWith(done =>
                {
                    _ = done.Exception; // Observe a late COM failure without publishing its result.
                    Volatile.Write(ref _busy, 0);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
}
