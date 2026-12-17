using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;

namespace Luma.Windows.Services;

internal enum Handoff { Ready, Busy, Legacy, Access, Timeout, Cancelled, Failed, Invalid }
internal enum LaunchIntent { Normal, Prepare, Switch, Admin, Invalid }

// One bounded request to save and retire the current owner. These local events
// carry no file name, command line, settings or device input. Keep the OS
// access checks: a lower-integrity client must use the normal UAC dialog.
internal sealed class UpdateGate : IDisposable
{
    private static readonly NamedWaitHandleOptions Local = new() { CurrentSessionOnly = true, CurrentUserOnly = true };
    private readonly EventWaitHandle _request, _busy;
    private readonly RegisteredWaitHandle _wait;
    private int _pending, _disposed;

    private UpdateGate(EventWaitHandle request, EventWaitHandle busy, Func<Task<bool>> retire)
    {
        _request = request;
        _busy = busy;
        _wait = ThreadPool.RegisterWaitForSingleObject(request, async (_, _) =>
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
            bool accepted = false;
            try { accepted = await retire().ConfigureAwait(false); }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
            finally
            {
                if (!accepted)
                {
                    try { _busy.Set(); }
                    catch (ObjectDisposedException) { }
                }
                Volatile.Write(ref _pending, 0);
            }
        }, null, Timeout.Infinite, false);
    }

    internal static UpdateGate? Listen(string owner, Func<Task<bool>> retire)
    {
        EventWaitHandle? request = null, busy = null;
        try
        {
            request = new(false, EventResetMode.AutoReset, owner + "-retire-v1", Local, out var created);
            if (!created) return null;
            busy = new(false, EventResetMode.AutoReset, owner + "-busy-v1", Local, out created);
            if (!created) return null;
            var gate = new UpdateGate(request, busy, retire);
            request = busy = null;
            return gate;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        { return null; }
        finally { request?.Dispose(); busy?.Dispose(); }
    }

    private static bool Running(string owner)
    {
        if (!EventWaitHandle.TryOpenExisting(owner, out var handle)) return false;
        handle.Dispose();
        return true;
    }

    internal static async Task<Handoff> PrepareAsync(string owner, int timeoutMs = 20000)
    {
        try
        {
            if (!Running(owner)) return Handoff.Ready;
            using var client = new EventWaitHandle(false, EventResetMode.AutoReset, owner + "-requester-v1", Local, out var first);
            if (!first) return Handoff.Busy;
            if (!EventWaitHandle.TryOpenExisting(owner + "-retire-v1", Local, out var request))
                return Running(owner) ? Handoff.Legacy : Handoff.Ready;
            using (request)
            {
                if (!EventWaitHandle.TryOpenExisting(owner + "-busy-v1", Local, out var busy))
                    return Running(owner) ? Handoff.Legacy : Handoff.Ready;
                using (busy)
                {
                    busy.Reset();
                    request.Set();
                    long start = Stopwatch.GetTimestamp();
                    while (true)
                    {
                        await Task.Delay(60).ConfigureAwait(false);
                        if (busy.WaitOne(0)) return Handoff.Busy;
                        // Do not hold an activation handle between checks. Its
                        // disappearance follows the tray's full hardware drain.
                        if (!Running(owner)) return Handoff.Ready;
                        if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= timeoutMs) return Handoff.Timeout;
                    }
                }
            }
        }
        catch (UnauthorizedAccessException) { return Handoff.Access; }
        catch (Exception error) when (error is IOException or WaitHandleCannotBeOpenedException) { return Handoff.Failed; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _wait.Unregister(null);
        _request.Dispose();
        _busy.Dispose();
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
        return elevated && action != LaunchIntent.Admin && args is [_, "--elevated-for", var id] && id == scope
            ? action : LaunchIntent.Invalid;
    }

    // Only the initiating copy relaunches itself. The privileged owner never
    // opens a program, folder or argument supplied by a requester.
    internal static ProcessStartInfo? Command(string? program, LaunchIntent intent, string scope)
    {
        if (program == null || !Path.IsPathFullyQualified(program) ||
            !Path.GetFileName(program).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase) ||
            intent is not (LaunchIntent.Prepare or LaunchIntent.Switch) ||
            scope.Length != 64 || !scope.All(char.IsAsciiHexDigit)) return null;
        return new ProcessStartInfo(program)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(program)!,
            ArgumentList = { intent == LaunchIntent.Prepare ? "--prepare-update" : "--switch", "--elevated-for", scope }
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
        Handoff.Invalid => "请使用相同的 Windows 登录账户和会话。",
        _ => "切换失败，请检查旧版是否仍在运行。"
    };
}
