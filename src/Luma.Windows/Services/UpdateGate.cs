using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;

namespace Luma.Windows.Services;

internal enum Handoff
{
    Ready, Busy, Legacy, Access, Timeout, Cancelled, Failed, Invalid,
    OtherDesktop, HardwareBusy, LegacyDesktop, LoginTimeout
}
internal enum LaunchIntent { Normal, Prepare, Switch, Admin, Invalid }

// One bounded request to save and retire the current owner. These local events
// carry no file name, command line, settings or device input. Keep the OS
// access checks: a lower-integrity client must use the normal UAC dialog.
internal sealed class UpdateGate : IDisposable
{
    private static readonly NamedWaitHandleOptions Local = new() { CurrentSessionOnly = true, CurrentUserOnly = true };
    private readonly EventWaitHandle _request, _busy, _changed;
    private readonly RegisteredWaitHandle _wait;
    private readonly Lock _signal = new();
    private bool _pending, _disposed;

    private UpdateGate(EventWaitHandle request, EventWaitHandle busy, EventWaitHandle changed, Func<Task<bool>> retire)
    {
        _request = request;
        _busy = busy;
        _changed = changed;
        _wait = ThreadPool.RegisterWaitForSingleObject(request, async (_, _) =>
        {
            lock (_signal)
            {
                if (_disposed || _pending) return;
                _pending = true;
            }
            bool accepted = false;
            try { accepted = await retire().ConfigureAwait(false); }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
            finally
            {
                // A wake can let the caller immediately tear us down. Finish
                // both Set calls before Dispose closes either named event.
                // Never hold the lock over retire (it can dispose this gate).
                lock (_signal)
                {
                    _pending = false;
                    if (!_disposed)
                    {
                        if (!accepted) _busy.Set();
                        _changed.Set();
                    }
                }
            }
        }, null, Timeout.Infinite, false);
    }

    internal static string UpgradeChannel(string owner, string file) =>
        owner + "-upgrade-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToUpperInvariant())));

    internal static UpdateGate? Listen(string owner, Func<Task<bool>> retire)
    {
        EventWaitHandle? request = null, busy = null, changed = null;
        try
        {
            request = new(false, EventResetMode.AutoReset, owner + "-retire-v1", Local, out var created);
            if (!created) return null;
            busy = new(false, EventResetMode.AutoReset, owner + "-busy-v1", Local, out created);
            if (!created) return null;
            changed = new(false, EventResetMode.AutoReset, owner + "-changed-v2", Local, out created);
            if (!created) return null;
            var gate = new UpdateGate(request, busy, changed, retire);
            request = busy = changed = null;
            return gate;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        { return null; }
        finally { request?.Dispose(); busy?.Dispose(); changed?.Dispose(); }
    }

    // A wake-up is only a hint. Never infer that the owner retired from an
    // acknowledgement: an accepted save can still have native I/O in flight.
    // One short-lived waiter per switch. A registered wait on the named
    // change event can still pin that name after the task has completed.
    // Keep the entire wait and its handles inside the requesting lifetime.
    private static Handoff WaitForExit(string owner, EventWaitHandle busy, EventWaitHandle? changed,
        int timeoutMs, long start)
    {
        WaitHandle[]? notices = changed == null ? null : [busy, changed];
        int retry = 250;
        while (true)
        {
            if (busy.WaitOne(0)) return Handoff.Busy;
            // Never pin the activation object between checks.
            if (!Running(owner)) return Handoff.Ready;
            int left = timeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (left <= 0) return Handoff.Timeout;
            if (notices == null)
            {
                if (busy.WaitOne(Math.Min(60, left))) return Handoff.Busy;
                continue;
            }
            int fired = WaitHandle.WaitAny(notices, Math.Min(retry, left));
            if (fired == 0) return Handoff.Busy;
            // Teardown may notify just before process exit. A stale or
            // early hint cannot substitute for checking the activation name.
            retry = fired == 1 ? 8 : Math.Min(250, retry * 2);
        }
    }

    private static bool Running(string owner)
    {
        if (!EventWaitHandle.TryOpenExisting(owner, out var handle)) return false;
        handle.Dispose();
        return true;
    }

    internal static async Task<Handoff> PrepareAsync(string owner, int timeoutMs = 20000, string? channel = null)
    {
        try
        {
            if (!Running(owner)) return Handoff.Ready;
            using var client = new EventWaitHandle(false, EventResetMode.AutoReset, owner + "-requester-v1", Local, out var first);
            if (!first) return Handoff.Busy;
            channel ??= owner;
            if (!EventWaitHandle.TryOpenExisting(channel + "-retire-v1", Local, out var request))
                return Running(owner) ? Handoff.Legacy : Handoff.Ready;
            using (request)
            {
                if (!EventWaitHandle.TryOpenExisting(channel + "-busy-v1", Local, out var busy))
                    return Running(owner) ? Handoff.Legacy : Handoff.Ready;
                using (busy)
                {
                    // A v1 listener has no change event. It keeps its original
                    // bounded polling path, including after a process crash.
                    EventWaitHandle.TryOpenExisting(channel + "-changed-v2", Local, out var changed);
                    using (changed)
                    {
                        busy.Reset();
                        changed?.Reset();
                        long start = Stopwatch.GetTimestamp();
                        request.Set();
                        return await Task.Run(() => WaitForExit(owner, busy, changed, timeoutMs, start))
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        catch (UnauthorizedAccessException) { return Handoff.Access; }
        catch (Exception error) when (error is IOException or WaitHandleCannotBeOpenedException) { return Handoff.Failed; }
    }

    public void Dispose()
    {
        lock (_signal)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopListening(_wait, _request);
        _changed.Set();
        _changed.Dispose();
        _busy.Dispose();
    }

    // The portable thread pool can acknowledge unregister just before
    // dropping its SafeHandle reference. Wait only for our own handle, never
    // for another process or the retire callback (it can be the caller).
    internal static void StopListening(RegisteredWaitHandle? listener, EventWaitHandle handle)
    {
        var local = handle.SafeWaitHandle;
        listener?.Unregister(null);
        handle.Dispose();
        if (!local.IsClosed) SpinWait.SpinUntil(() => local.IsClosed, 50);
    }

    internal static string Scope(string owner, int session) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{session}/{owner}")));

    internal static string CurrentScope()
    {
        using var process = Process.GetCurrentProcess();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return Scope(identity.User!.Value, process.SessionId);
    }

    internal static LaunchIntent Parse(string[] args, string scope, bool elevated)
    {
        LaunchIntent action = args.FirstOrDefault() switch
        {
            "--prepare-update" => LaunchIntent.Prepare,
            "--switch" => LaunchIntent.Switch,
            "--admin" => LaunchIntent.Admin,
            _ => LaunchIntent.Normal
        };
        if (action == LaunchIntent.Normal)
            return args.All(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("--preview", StringComparison.OrdinalIgnoreCase)) ? action : LaunchIntent.Invalid;
        if (args.Length == 1) return action;
        return elevated && args is [_, "--elevated-for", var id] && id == scope
            ? action : LaunchIntent.Invalid;
    }

    // Only the initiating copy relaunches itself. The privileged owner never
    // opens a program, folder or argument supplied by a requester.
    internal static ProcessStartInfo? Command(string? program, LaunchIntent intent, string scope)
    {
        if (program == null || !Path.IsPathFullyQualified(program) ||
            !Path.GetFileName(program).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase) ||
            intent is not (LaunchIntent.Prepare or LaunchIntent.Switch or LaunchIntent.Admin) ||
            scope.Length != 64 || !scope.All(char.IsAsciiHexDigit)) return null;
        return new ProcessStartInfo(program)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(program)!,
            ArgumentList = { intent switch
            {
                LaunchIntent.Prepare => "--prepare-update", LaunchIntent.Admin => "--admin", _ => "--switch"
            }, "--elevated-for", scope }
        };
    }

    internal static Task<Handoff> ElevateAsync(LaunchIntent intent, string scope) =>
        DesktopPackage.Installed ? Task.FromResult(Handoff.Access) :
        StartAsync(Environment.ProcessPath, intent, scope, Process.Start);

    internal static async Task<Handoff> StartAsync(string? file, LaunchIntent intent, string scope,
        Func<ProcessStartInfo, Process?> start)
    {
        if (Command(file, intent, scope) is not { } command) return Handoff.Access;
        try
        {
            using var child = start(command);
            if (child == null) return Handoff.Failed;
            if (intent != LaunchIntent.Prepare) return Handoff.Ready;
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return Enum.IsDefined((Handoff)child.ExitCode) ? (Handoff)child.ExitCode : Handoff.Failed;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return Handoff.Cancelled; }
        catch (TimeoutException) { return Handoff.Timeout; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return Handoff.Failed; }
    }

    internal static string Explain(Handoff result) => result switch
    {
        Handoff.Busy => "正在处理其他任务或设置尚未保存。请保留当前窗口，稍后重试。",
        Handoff.Legacy => "运行中的旧版不支持自动切换。请先从托盘退出旧版。",
        Handoff.Access => "无法请求管理员权限，请检查程序位置和当前账户。",
        Handoff.Cancelled => "已取消管理员启动。",
        Handoff.Timeout => "等待原程序释放设备超时，请检查托盘状态。",
        Handoff.LoginTimeout => "读取 Windows 登录任务超时，请稍后重试。",
        Handoff.Invalid => "请使用相同的 Windows 登录账户和会话。",
        Handoff.OtherDesktop => "请在这台电脑连接显示器的本地桌面打开 Luma RGB。其他会话可用 --preview 预览。",
        Handoff.HardwareBusy => "另一桌面仍在使用设备。请等它保存并退出，或在原桌面处理未完成的操作后重试。",
        Handoff.LegacyDesktop => "另一桌面仍有 Luma 进程，无法确认它是否已释放设备。请先从原桌面的托盘退出旧版，再重试。",
        _ => "切换失败，请检查旧版是否仍在运行。"
    };
}
