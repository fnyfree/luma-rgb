using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Luma.Windows.Hardware;
using Microsoft.Win32;

namespace Luma.Windows.Services;

internal enum LoginMode { Off, Normal, Automatic, DisabledTask }
internal enum LoginTask { Missing, Active, Disabled, Other }

internal interface ILoginStore
{
    string Program { get; }
    string? Run { get; set; }
    LoginTask Task { get; }
    void Create();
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
        if (previous != null && !IsLumaCommand(previous))
            throw new IOException("同名启动项与 Luma 不匹配，未修改。");

        if (mode == LoginMode.Automatic)
        {
            if (task == LoginTask.Disabled)
                throw new IOException("该任务已停用，请先关闭登录启动，再重新启用。");
            bool created = task == LoginTask.Missing;
            if (created) store.Create();
            try
            {
                if (store.Task != LoginTask.Active) throw new IOException("无法确认管理员登录任务。");
                if (previous != null) store.Run = null;
            }
            catch
            {
                if (created && store.Task == LoginTask.Active) store.Remove();
                throw;
            }
        }
        else
        {
            if (previous != next) store.Run = next;
            try
            {
                if (task != LoginTask.Missing) store.Remove();
            }
            catch
            {
                if (store.Run == next && previous != next) store.Run = previous;
                throw;
            }
        }
        if (Read(store) != mode || store.Run != next ||
            (mode != LoginMode.Automatic && store.Task != LoginTask.Missing))
            throw new IOException("启动设置未生效，请重新检查。");
    }

    private static bool IsLumaCommand(string value)
    {
        if (value.Length < 3 || value[0] != '"') return false;
        int quote = value.IndexOf('"', 1);
        if (quote < 2) return false;
        string file = value[1..quote];
        return Path.IsPathFullyQualified(file) && Path.GetFileName(file).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase)
            && value.Equals(Command(file), StringComparison.OrdinalIgnoreCase);
    }
}

// No background polling. The settings page opens the local scheduler on a worker,
// for the duration of one read or edit. No task is run during configuration.
internal sealed class WindowsLogin : ILoginStore, IDisposable
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Value = "LumaRGB";
    private readonly string _sid;
    private string Name => "Luma RGB - " + _sid;
    private readonly object _service;
    private readonly object _root;
    public string Program { get; }

    internal WindowsLogin()
    {
        if (DesktopPackage.Installed) throw new IOException("请在 Windows 设置中管理商店版。");
        Program = Environment.ProcessPath ?? throw new IOException("找不到当前程序。");
        using var identity = WindowsIdentity.GetCurrent();
        _sid = identity.User!.Value;
        _service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        try
        {
            dynamic scheduler = _service;
            scheduler.Connect();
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
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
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
                if (!Matches(registered.Xml, _sid, Program)) return LoginTask.Other;
                return registered.Enabled ? LoginTask.Active : LoginTask.Disabled;
            }
            finally { Marshal.ReleaseComObject(item); }
        }
    }

    public void Create()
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
            // Create only. Administrators and SYSTEM manage the task. The
            // filtered token of the interactive user only needs read access.
            const int create = 2, noPrincipalAce = 16, interactiveToken = 3;
            object result = ((dynamic)_root).RegisterTask(Name, Definition(_sid, Program),
                create | noPrincipalAce, _sid, null, interactiveToken, Security(_sid));
            Marshal.ReleaseComObject(result);
        }
    }

    internal static string Security(string sid) => $"O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;{sid})";

    public void Remove()
    {
        if (!PawnBus.Elevated || Task is not (LoginTask.Active or LoginTask.Disabled))
            throw new IOException("无法确认登录任务归属，未删除。");
        ((dynamic)_root).DeleteTask(Name, 0);
    }

    internal static bool ProtectedLocation(string file, string root) =>
        Path.IsPathFullyQualified(root) && root.Length > 3 && root[1] == ':' &&
        file.StartsWith(Path.TrimEndingDirectorySeparator(root) + @"\", StringComparison.OrdinalIgnoreCase) &&
        Path.GetFullPath(file) == file && !file.Contains('%') && !file.Contains("$(") &&
        !string.Equals(Path.GetDirectoryName(file), root, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(file).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase);

    private const string Owner = "LumaRGB.Login.v1";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    internal static string Definition(string sid, string file)
    {
        var n = Ns;
        var xml = new XElement(n + "Task", new XAttribute("version", "1.2"),
            new XElement(n + "RegistrationInfo", new XElement(n + "Author", "Luma RGB"),
                new XElement(n + "Description", "登录 Windows 时以管理员身份启动 Luma RGB 到托盘。"),
                new XElement(n + "Source", Owner)),
            new XElement(n + "Triggers", new XElement(n + "LogonTrigger", new XElement(n + "UserId", sid))),
            new XElement(n + "Principals", new XElement(n + "Principal", new XAttribute("id", "User"),
                new XElement(n + "UserId", sid), new XElement(n + "LogonType", "InteractiveToken"),
                new XElement(n + "RunLevel", "HighestAvailable"))),
            new XElement(n + "Settings", new XElement(n + "MultipleInstancesPolicy", "IgnoreNew"),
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

    internal static bool Matches(string xml, string sid, string file)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 65536 });
        var root = XElement.Load(reader);
        var n = Ns;
        var action = root.Element(n + "Actions")?.Elements().ToArray();
        var triggers = root.Element(n + "Triggers")?.Elements().ToArray();
        var principal = root.Element(n + "Principals")?.Elements().ToArray();
        return root.Name == n + "Task" && root.Element(n + "RegistrationInfo")?.Element(n + "Source")?.Value == Owner &&
            principal is [var user] && user.Name == n + "Principal" && user.Element(n + "UserId")?.Value == sid &&
            user.Element(n + "LogonType")?.Value == "InteractiveToken" && user.Element(n + "RunLevel")?.Value == "HighestAvailable" &&
            triggers is [var trigger] && trigger.Name == n + "LogonTrigger" && OwnTrigger(trigger.Element(n + "UserId")?.Value, sid) &&
            trigger.Element(n + "Enabled")?.Value is null or "true" && trigger.Element(n + "Repetition") == null &&
            trigger.Element(n + "EndBoundary") == null &&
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
