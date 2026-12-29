using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Luma.Windows.Hardware;
using Microsoft.Win32;

namespace Luma.Windows.Services;

internal enum LoginMode { Off, Normal, Automatic, DisabledTask, LoginOnly }
internal enum LoginTask { Missing, Active, Disabled, Other, LoginOnly }

internal interface ILoginStore
{
    string Program { get; }
    string? Run { get; set; }
    LoginTask Task { get; }
    void Create();
    void Upgrade();
    void Remove();
}

// Login is local to this installation and account. Never persist the choice
// in a scene or an importable settings file.
internal static class Startup
{
    internal static string Command(string path) => $"\"{path}\" --tray";

    internal static LoginMode Read(ILoginStore store)
    {
        var scheduled = store.Task;
        if (scheduled == LoginTask.Other) throw new IOException("同名登录任务属于其他程序或目录，请先检查任务计划程序。");
        if (scheduled == LoginTask.Active) return LoginMode.Automatic;
        if (scheduled == LoginTask.LoginOnly) return LoginMode.LoginOnly;
        string? run = store.Run;
        if (string.Equals(run, Command(store.Program), StringComparison.OrdinalIgnoreCase)) return LoginMode.Normal;
        return scheduled == LoginTask.Disabled ? LoginMode.DisabledTask : LoginMode.Off;
    }

    internal static void Change(ILoginStore store, LoginMode mode, bool elevated)
    {
        string file = store.Program;
        if (!Path.IsPathFullyQualified(file) || !Path.GetFileName(file).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请从 Luma.exe 设置登录启动。");
        string? next = mode switch
        {
            LoginMode.Normal => Command(file),
            LoginMode.Automatic or LoginMode.Off => null,
            _ => throw new InvalidOperationException()
        };
        if (next?.Length > 260) throw new IOException("程序路径太长，请将 Luma 放在更短的路径下。");
        var task = store.Task;
        if (task == LoginTask.Other) throw new IOException("同名登录任务与当前程序不匹配，未修改。");
        if (!elevated && (mode == LoginMode.Automatic || task != LoginTask.Missing))
            throw new IOException("请先点「以管理员身份重启」，再更改自动授权的登录任务。");
        var previous = store.Run;
        if (previous != null && !string.Equals(previous, Command(file), StringComparison.OrdinalIgnoreCase))
            throw new IOException("同名启动项属于其他程序或目录，未修改。");

        if (mode == LoginMode.Automatic)
        {
            if (task == LoginTask.Disabled)
                throw new IOException("该任务已停用，请先关闭登录启动，再重新启用。");
            bool created = task == LoginTask.Missing;
            if (created) store.Create();
            if (task == LoginTask.LoginOnly)
            {
                if (previous != null) throw new IOException("检测到重复启动项，请先检查登录设置。");
                store.Upgrade();
            }
            try
            {
                if (store.Task != LoginTask.Active) throw new IOException("无法确认管理员登录任务。");
                if (previous != null) ReplaceRun(store, previous, null);
            }
            catch
            {
                if (created && store.Task == LoginTask.Active) store.Remove();
                throw;
            }
        }
        else
        {
            if (previous != next) ReplaceRun(store, previous, next);
            try
            {
                if (task != LoginTask.Missing) store.Remove();
            }
            catch
            {
                if (store.Run == next && previous != next) ReplaceRun(store, next, previous);
                throw;
            }
        }
        if (Read(store) != mode || store.Run != next ||
            (mode != LoginMode.Automatic && store.Task != LoginTask.Missing))
            throw new IOException("启动设置未生效，请重新检查。");
    }

    private static void ReplaceRun(ILoginStore store, string? expected, string? value)
    {
        // Creating/verifying a scheduled task may have taken several seconds.
        if (store.Run != expected) throw new IOException("登录启动项已变化，请重新检查。");
        store.Run = value;
    }
}

// No background polling. Only manual starts in a protected location and the
// settings page read the scheduler. Never run a task to obtain privileges.
internal sealed class WindowsLogin : ILoginStore, IDisposable
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Value = "LumaRGB";
    private readonly string _sid;
    private string Name => "Luma RGB - " + _sid;
    private readonly object _service;
    private readonly object _root;
    private readonly LoginDeadline? _deadline;
    public string Program { get; }

    internal WindowsLogin(LoginDeadline? deadline = null)
    {
        _deadline = deadline;
        if (DesktopPackage.Installed) throw new IOException("请在 Windows 设置中管理商店版。");
        Program = Environment.ProcessPath ?? throw new IOException("找不到当前程序。");
        using var identity = WindowsIdentity.GetCurrent();
        _sid = identity.User!.Value;
        _service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        try
        {
            dynamic scheduler = _service;
            _deadline?.Check();
            scheduler.Connect();
            _deadline?.Check();
            _root = scheduler.GetFolder(@"\");
        }
        catch { Marshal.ReleaseComObject(_service); throw; }
    }

    public string? Run
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            var value = key?.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value != null && (value is not string || key!.GetValueKind(Value) != RegistryValueKind.String))
                throw new IOException("同名启动项格式不匹配，未修改。");
            return (string?)value;
        }
        set
        {
            _deadline?.Check();
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            _deadline?.Check();
            if (value == null) key.DeleteValue(Value, throwOnMissingValue: false);
            else key.SetValue(Value, value, RegistryValueKind.String);
        }
    }

    public LoginTask Task
    {
        get
        {
            object item;
            try { item = ((dynamic)_root).GetTask(Name); }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070002)) { return LoginTask.Missing; }
            try
            {
                dynamic registered = item;
                string xml = registered.Xml;
                if (!Matches(xml, _sid, Program, out bool loginOnly)) return LoginTask.Other;
                if (!registered.Enabled) return LoginTask.Disabled;
                return loginOnly ? LoginTask.LoginOnly : LoginTask.Active;
            }
            finally { Marshal.ReleaseComObject(item); }
        }
    }

    public void Create() => Register(false);
    public void Upgrade() => Register(true);

    private void Register(bool upgrade)
    {
        if (!PawnBus.Elevated || !ProtectedLocation(Program, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            throw new IOException("管理员自动启动需要受保护的 Program Files 安装目录。");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        if (!PanelHost.CanLaunch(Program, true, out var pin, limit.Token) || limit.IsCancellationRequested)
        {
            pin?.Dispose();
            throw new IOException("程序目录未通过权限检查。请检查文件所有者和目录写入权限。");
        }
        using (pin)
        {
            // Never upsert. Only an explicit upgrade of a matching, enabled
            // v1 task can use UPDATE. No delete/recreate gap or on-demand run.
            const int create = 2, update = 4, noPrincipalAce = 16, interactiveToken = 3;
            if (upgrade && (Task != LoginTask.LoginOnly || Run != null))
                throw new IOException("旧登录任务已变化，未更新。");
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User?.Value != _sid || !identity.Name.Contains('\\'))
                throw new IOException("无法核对当前 Windows 账户，未修改登录任务。");
            var definition = Definition(_sid, Program, identity.Name);
            var security = Security(_sid);
            _deadline?.Check();
            object result = ((dynamic)_root).RegisterTask(Name, definition,
                (upgrade ? update : create) | noPrincipalAce, _sid, null, interactiveToken, security);
            Marshal.ReleaseComObject(result);
        }
    }

    internal static string Security(string sid) => $"O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;{sid})";

    public void Remove()
    {
        if (!PawnBus.Elevated || Task is not (LoginTask.Active or LoginTask.LoginOnly or LoginTask.Disabled))
            throw new IOException("无法确认登录任务归属，未删除。");
        _deadline?.Check();
        ((dynamic)_root).DeleteTask(Name, 0);
    }

    internal static bool ProtectedLocation(string file, string root) =>
        Path.IsPathFullyQualified(root) && root.Length > 3 && root[1] == ':' &&
        file.StartsWith(Path.TrimEndingDirectorySeparator(root) + @"\", StringComparison.OrdinalIgnoreCase) &&
        Path.GetFullPath(file) == file && !file.Contains('%') && !file.Contains("$(") &&
        !string.Equals(Path.GetDirectoryName(file), root, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(file).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase);

    internal static Task<bool> PreferAdminAsync()
    {
        string program = Environment.ProcessPath ?? "";
        if (!ProtectedLocation(program, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            return System.Threading.Tasks.Task.FromResult(false);
        return System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using var login = new WindowsLogin();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                return PreferAdmin(login, () => PanelHost.RemainsLaunchable(program, true, limit.Token)
                    && !limit.IsCancellationRequested);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return false; }
        });
    }

    internal static bool PreferAdmin(ILoginStore login, Func<bool> verified) =>
        login.Task is (LoginTask.Active or LoginTask.LoginOnly) && verified();

    private const string Legacy = "LumaRGB.Login.v1", Owner = "LumaRGB.Login.v2";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    internal static string Definition(string sid, string file, string consoleAccount)
    {
        var n = Ns;
        var xml = new XElement(n + "Task", new XAttribute("version", "1.2"),
            new XElement(n + "RegistrationInfo", new XElement(n + "Author", "Luma RGB"),
                new XElement(n + "Description", "登录或切回本地桌面时，以管理员身份启动 Luma RGB 到托盘。"),
                new XElement(n + "Source", Owner)),
            new XElement(n + "Triggers",
                new XElement(n + "LogonTrigger", new XElement(n + "UserId", sid)),
                // Windows can strip the domain if this trigger receives a SID.
                // Pass the current qualified name and keep the principal SID.
                new XElement(n + "SessionStateChangeTrigger", new XElement(n + "UserId", consoleAccount),
                    new XElement(n + "StateChange", "ConsoleConnect"))),
            new XElement(n + "Principals", new XElement(n + "Principal", new XAttribute("id", "User"),
                new XElement(n + "UserId", sid), new XElement(n + "LogonType", "InteractiveToken"),
                new XElement(n + "RunLevel", "HighestAvailable"))),
            // IgnoreNew drops the incoming console trigger while the departing
            // session still drains. Only DesktopOwnership can grant a writer.
            new XElement(n + "Settings", new XElement(n + "MultipleInstancesPolicy", "Parallel"),
                new XElement(n + "DisallowStartIfOnBatteries", false), new XElement(n + "StopIfGoingOnBatteries", false),
                new XElement(n + "AllowStartOnDemand", false), new XElement(n + "ExecutionTimeLimit", "PT0S")),
            new XElement(n + "Actions", new XAttribute("Context", "User"), new XElement(n + "Exec",
                new XElement(n + "Command", file), new XElement(n + "Arguments", "--tray"),
                new XElement(n + "WorkingDirectory", Path.GetDirectoryName(file)))));
        return xml.ToString(SaveOptions.DisableFormatting);
    }

    // Schedule.Service can keep the principal SID but canonicalize just the
    // logon trigger to DOMAIN\user on registration. Never look up names from XML.
    private static bool OwnTrigger(string? value, string sid)
    {
        if (value == sid) return true;
        if (string.IsNullOrEmpty(value) || !value.Contains('\\')) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value == sid && string.Equals(value, identity.Name, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Matches(string xml, string sid, string file) => Matches(xml, sid, file, out _);

    private static bool Matches(string xml, string sid, string file, out bool loginOnly)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 65536 });
        var root = XElement.Load(reader);
        var n = Ns;
        var action = root.Element(n + "Actions")?.Elements().ToArray();
        var triggers = root.Element(n + "Triggers")?.Elements().ToArray();
        var principal = root.Element(n + "Principals")?.Elements().ToArray();
        var source = root.Element(n + "RegistrationInfo")?.Element(n + "Source")?.Value;
        loginOnly = source == Legacy;
        var settings = root.Element(n + "Settings");
        var policy = settings?.Element(n + "MultipleInstancesPolicy")?.Value;
        if (settings?.Element(n + "AllowStartOnDemand")?.Value != "false" ||
            settings.Element(n + "ExecutionTimeLimit")?.Value != "PT0S") return false;
        if (loginOnly ? triggers?.Length != 1 || policy is not (null or "IgnoreNew") :
                source != Owner || triggers?.Length != 2 || policy != "Parallel") return false;
        bool Bound(XElement t) => OwnTrigger(t.Element(n + "UserId")?.Value, sid) &&
            t.Element(n + "Enabled")?.Value is null or "true" && t.Element(n + "Repetition") == null &&
            t.Element(n + "StartBoundary") == null && t.Element(n + "EndBoundary") == null &&
            t.Element(n + "Delay")?.Value is null or "PT0M" or "PT0S";
        if (triggers == null || !triggers.Any(t => t.Name == n + "LogonTrigger" && Bound(t)) ||
            !loginOnly && !triggers.Any(t => t.Name == n + "SessionStateChangeTrigger" && Bound(t) &&
                t.Element(n + "StateChange")?.Value == "ConsoleConnect")) return false;
        return root.Name == n + "Task" &&
            principal is [var user] && user.Name == n + "Principal" && user.Element(n + "UserId")?.Value == sid &&
            user.Element(n + "LogonType")?.Value == "InteractiveToken" && user.Element(n + "RunLevel")?.Value == "HighestAvailable" &&
            action is [var exec] && exec.Name == n + "Exec" && exec.Element(n + "Arguments")?.Value == "--tray" &&
            string.Equals(exec.Element(n + "Command")?.Value, file, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(exec.Element(n + "WorkingDirectory")?.Value, Path.GetDirectoryName(file), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Marshal.ReleaseComObject(_root);
        Marshal.ReleaseComObject(_service);
    }
}
