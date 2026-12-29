using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml.Linq;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class LoginChecks
{
    private const string File = @"C:\Program Files\Luma & 灯光\Luma.exe";
    internal sealed class Fake : ILoginStore, IDisposable
    {
        public string Program { get; init; } = File;
        public string? Run
        {
            get;
            set
            {
                if (BlockRun) throw new IOException("read only");
                field = value;
            }
        }
        public LoginTask Task { get { OnRead?.Invoke(); return field; } set; }
        internal Action? OnRead, AfterCreate, BeforeRemove;
        internal Action? Closed;
        public void Dispose() => Closed?.Invoke();
        public bool BlockRun, BlockCreate, BlockRemove, BlockUpgrade;
        public void Upgrade()
        {
            if (BlockUpgrade) throw new IOException("denied");
            if (Task != LoginTask.LoginOnly) throw new Exception("Unexpected task update");
            Task = LoginTask.Active;
        }
        public void Create()
        {
            if (BlockCreate) throw new IOException("denied");
            if (Task != LoginTask.Missing) throw new Exception("Existing task was overwritten");
            Task = LoginTask.Active;
            AfterCreate?.Invoke();
        }
        public void Remove()
        {
            BeforeRemove?.Invoke();
            if (BlockRemove) throw new IOException("locked");
            if (Task is not (LoginTask.Active or LoginTask.Disabled)) throw new Exception("Unowned task");
            Task = LoginTask.Missing;
        }
    }

    private static bool Refused(Fake store, LoginMode mode, bool elevated = true)
    {
        var before = (store.Run, store.Task);
        try { Startup.Change(store, mode, elevated); return false; }
        catch (IOException) { return before == (store.Run, store.Task); }
    }

    internal static void ForeignStartup(Action<bool, string> check)
    {
        string foreign = Startup.Command(@"D:\portable\Luma.exe");
        var store = new Fake { Task = LoginTask.Disabled, Run = foreign };
        check(Startup.Read(store) == LoginMode.DisabledTask && Refused(store, LoginMode.Off),
            "removing a disabled task refuses to clear another installation's Run entry");
        foreach (var task in new[] { LoginTask.Missing, LoginTask.Active, LoginTask.Disabled, LoginTask.LoginOnly })
            foreach (var mode in new[] { LoginMode.Automatic, LoginMode.Off, LoginMode.Normal })
                check(Refused(new Fake { Task = task, Run = foreign }, mode),
                    $"foreign Run survives {task} to {mode} without changing either startup mechanism");
        var own = new Fake { Run = Startup.Command(File.ToUpperInvariant()) };
        Startup.Change(own, LoginMode.Off, false);
        check(own.Run == null, "case-only differences in the installation path remain compatible");
        var switched = new Fake { Run = Startup.Command(File) };
        switched.AfterCreate = () => switched.Run = foreign;
        try { Startup.Change(switched, LoginMode.Automatic, true); throw new Exception("Unexpected migration"); }
        catch (IOException) { }
        check(switched.Run == foreign && switched.Task == LoginTask.Missing,
            "a Run entry replaced while registering is preserved and the newly created task is rolled back");
    }

    internal static void PendingSession(Session model, Action<bool, string> check)
    {
        using var release = new ManualResetEventSlim();
        var pending = model.Login.ReadAsync(LoginMode.Normal, false, _ =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            return new Fake();
        }, TimeSpan.FromSeconds(6));
        try
        {
            check(model.UpdatingLogin && model.KeepPanel && !model.CanRetire && !model.SaveForHandoff(),
                "pending login changes keep the panel alive and prevent a competing handoff");
        }
        finally { release.Set(); }
        check(pending.GetAwaiter().GetResult() == (LoginMode.Normal, null) && !model.UpdatingLogin &&
            !model.KeepPanel && model.CanRetire, "finished login changes release the panel");
    }

    internal static async Task ExitDuringChange(Action<bool, string> check, bool panel, bool rollback)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var id = Guid.NewGuid();
        using var server = panel ? PanelWire.Listen(id) : null;
        var accepting = server == null ? null : PanelWire.Accept(server, Environment.ProcessId, guard.Token);
        using var client = panel ? await PanelWire.Connect(id, Environment.ProcessId, guard.Token) : null;
        using var host = accepting == null ? null : await accepting;
        var prefs = new Luma.Core.Preferences();
        var hello = new PanelPacket(PanelOp.Welcome)
        {
            Settings = prefs, Folder = Path.GetTempPath(),
            State = Luma.Core.Automation.Evaluate(prefs, DateTime.Now, TimeSpan.Zero, false)
        };
        var session = client == null ? new Session(hello.Settings) : new Session(new PanelClient(client, hello), hello);
        var access = session.Login;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Fake { Task = LoginTask.Active, BlockRemove = rollback };
        store.BeforeRemove = () =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(7))) throw new TimeoutException();
        };
        var pending = access.ReadAsync(LoginMode.Normal, true, _ => store, TimeSpan.FromSeconds(4));
        await entered.Task.WaitAsync(guard.Token);
        host?.Dispose(); // A tray quit cuts the pipe before the view disposes its session.
        var exit = session.DisposeAsync().AsTask();
        bool waited = !exit.IsCompleted && store.Task == LoginTask.Active && store.Run == Startup.Command(File);
        release.Set();
        await exit.WaitAsync(guard.Token);
        var result = await pending.WaitAsync(guard.Token);
        check(waited && !access.Updating && (rollback
            ? result.Error != null && store.Task == LoginTask.Active && store.Run == null
            : result.Error == null && store.Task == LoginTask.Missing && store.Run == Startup.Command(File)),
            $"exit joins login {(rollback ? "rollback" : "commit")} before releasing {(panel ? "remote panel" : "inline session")}");
        bool refused = false;
        try { await access.ReadAsync(LoginMode.Off, true, _ => store, TimeSpan.FromSeconds(1)); }
        catch (IOException) { refused = true; }
        check(refused, "a closed login session cannot start another mutation");
    }

    internal static async Task ExitAtDeadline(Action<bool, string> check)
    {
        foreach (bool write in new[] { true, false })
        {
            var session = new Session(new Luma.Core.Preferences());
            var access = session.Login;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var store = new Fake { Closed = () => closed.TrySetResult() };
            void Stall()
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(6))) throw new TimeoutException();
            }
            if (write) store.AfterCreate = Stall;
            else store.OnRead = Stall;
            var pending = access.ReadAsync(write ? LoginMode.Automatic : null, true, _ => store, TimeSpan.FromMilliseconds(600));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var exit = session.DisposeAsync().AsTask();
                bool joined = !exit.IsCompleted;
                await exit.WaitAsync(TimeSpan.FromSeconds(2));
                bool uncertain = false;
                try { await pending; }
                catch (IOException e) { uncertain = e.Message.Contains("尚未确认"); }
                check(joined == write && uncertain == write && !closed.Task.IsCompleted,
                    write ? "exit observes the original mutation deadline without waiting for stuck COM"
                          : "a read-only scheduler wait does not hold up exit");
            }
            finally { release.Set(); }
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private enum Stall { Open, Query, Submitted, ReadOnly }

    internal static async Task StalledAccess(Action<bool, string> check)
    {
        foreach (var stage in Enum.GetValues<Stall>()) await StallAt(stage, check);
        var access = new LoginAccess();
        var normal = Startup.Command(File);
        var store = new Fake { Run = normal, BlockRun = true };
        var failed = await access.ReadAsync(LoginMode.Automatic, true, _ => store, TimeSpan.FromSeconds(4));
        check(failed.Mode == LoginMode.Normal && failed.Error != null && store.Task == LoginTask.Missing &&
            store.Run == normal && !access.Updating, "settings can still roll back an immediate failure inside the deadline");
        store.BlockRun = false;
        store.Run = Startup.Command(@"C:\Other\Luma.exe");
        store.Task = LoginTask.Active;
        var mixed = await access.ReadAsync(null, true, _ => store, TimeSpan.FromSeconds(4));
        check(mixed.Mode == LoginMode.Automatic && mixed.Error?.Contains("其他程序或目录") == true &&
            store.Run == Startup.Command(@"C:\Other\Luma.exe") && store.Task == LoginTask.Active,
            "reading a mixed-installation state identifies the conflict without silently correcting it");
    }

    private static async Task StallAt(Stall stage, Action<bool, string> check)
    {
        var access = new LoginAccess();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        string normal = Startup.Command(File);
        var store = new Fake { Run = normal, Closed = () => closed.TrySetResult() };
        void Block()
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
        }
        if (stage is Stall.Query or Stall.ReadOnly) store.OnRead = Block;
        if (stage == Stall.Submitted) store.AfterCreate = Block;
        var operation = access.ReadAsync(stage == Stall.ReadOnly ? null : LoginMode.Automatic, true, _ =>
        {
            if (stage == Stall.Open) Block();
            return store;
        }, TimeSpan.FromMilliseconds(500));
        bool timedOut = false;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try { await operation.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (IOException e) when (e.Message.Contains("超时"))
            {
                timedOut = e.Message.Contains("尚未确认") == (stage == Stall.Submitted);
            }
            catch (TimeoutException) { /* outer watchdog: page would still be blocked */ }
            check(timedOut && !access.Updating, $"{stage} timeout frees the panel and reports whether the write is uncertain");
            bool rejected = false;
            try
            {
                await access.ReadAsync(LoginMode.Off, true, _ => throw new Exception("Concurrent write"),
                    TimeSpan.FromSeconds(1));
            }
            catch (IOException) { rejected = true; }
            check(rejected && !access.Updating, $"{stage} timeout prevents overlapping operations while the original call drains");
        }
        finally { release.Set(); }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        store.OnRead = null;
        var expected = stage == Stall.Submitted ? LoginTask.Active : LoginTask.Missing;
        check(store.Task == expected && store.Run == normal,
            $"{stage} completion cannot trigger a late task, registry cleanup or rollback");
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            try
            {
                var retry = await access.ReadAsync(null, false, _ => store, TimeSpan.FromSeconds(3));
                check(retry.Mode == (stage == Stall.Submitted ? LoginMode.Automatic : LoginMode.Normal) &&
                    (stage == Stall.Submitted ? retry.Error?.Contains("两条登录启动项") == true : retry.Error == null) &&
                    store.Run == normal && store.Task == expected,
                    $"{stage} accepts a new, independent read once the old operation has drained");
                break;
            }
            catch (IOException) { await Task.Delay(10, watchdog.Token); }
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        const string sid = "S-1-5-21-101-102-103-1001";
        var scope = UpdateGate.Scope(sid, 4);
        var cmd = UpdateGate.Command(File, LaunchIntent.Switch, scope)!;
        var args = cmd.ArgumentList.ToArray();
        check(cmd.FileName == File && cmd.Verb == "runas" && cmd.UseShellExecute &&
            args.SequenceEqual(["--switch", "--elevated-for", scope]) &&
            UpdateGate.Parse(args, scope, true) == LaunchIntent.Switch &&
            UpdateGate.Parse(args, UpdateGate.Scope(sid, 5), true) == LaunchIntent.Invalid &&
            UpdateGate.Parse(["--login-admin"], scope, false) == LaunchIntent.Invalid &&
            UpdateGate.Parse(["--tray", "--admin"], scope, true) == LaunchIntent.Invalid,
            "manual elevation stays scoped to the session and login never prompts for admin");
        var store = new Fake();
        Startup.Change(store, LoginMode.Normal, false);
        check(store.Run == $"\"{File}\" --tray" && Startup.Read(store) == LoginMode.Normal,
            "normal login preserves the legacy quoted Run command");
        check(Refused(store, LoginMode.Automatic, false) && store.Task == LoginTask.Missing,
            "a non-elevated session cannot silently register administrator login");
        check(await UpdateGate.StartAsync(File, LaunchIntent.Switch, scope, _ => throw new Win32Exception(1223))
            == Handoff.Cancelled && Startup.Read(store) == LoginMode.Normal && store.Task == LoginTask.Missing,
            "cancelling manual elevation does not change login mode");
        store.BlockCreate = true;
        check(Refused(store, LoginMode.Automatic), "failed task creation keeps prior login");
        store.BlockCreate = false;
        store.BlockRun = true;
        check(Refused(store, LoginMode.Automatic), "failed Run removal rolls back the new task");
        store.BlockRun = false;
        Startup.Change(store, LoginMode.Automatic, true);
        Startup.Change(store, LoginMode.Automatic, true);
        check(store.Run == null && Startup.Read(store) == LoginMode.Automatic && Refused(store, LoginMode.Off, false),
            "automatic login uses one task with no duplicate Run entry");
        store.BlockRemove = true;
        check(Refused(store, LoginMode.Normal), "a failed task removal rolls back the Run entry");
        store.BlockRemove = false;
        Startup.Change(store, LoginMode.Normal, true);
        check(store.Task == LoginTask.Missing && Startup.Read(store) == LoginMode.Normal,
            "return to normal removes the administrator task");
        Startup.Change(store, LoginMode.Automatic, true);
        Startup.Change(store, LoginMode.Off, true);
        check(store.Run == null && store.Task == LoginTask.Missing && Startup.Read(store) == LoginMode.Off,
            "turning off administrator login removes both entries");
        check(Refused(new Fake { Task = LoginTask.Other }, LoginMode.Off) &&
            Refused(new Fake { Run = "" }, LoginMode.Normal) &&
            Refused(new Fake { Run = "another app" }, LoginMode.Normal) &&
            Refused(new Fake { Program = @"C:\tools\dotnet.exe" }, LoginMode.Normal),
            "unrelated tasks, launchers and values cannot be overwritten");
        store.Task = LoginTask.Disabled;
        check(Startup.Read(store) == LoginMode.DisabledTask && Refused(store, LoginMode.Automatic)
            && Refused(store, LoginMode.Off, false), "a disabled task is visible and never reactivated implicitly");
        Startup.Change(store, LoginMode.Off, true);
        check(Startup.Read(store) == LoginMode.Off && store.Task == LoginTask.Missing,
            "an administrator can remove a disabled login task");
        store.Task = LoginTask.LoginOnly;
        store.BlockUpgrade = true;
        check(Startup.Read(store) == LoginMode.LoginOnly && WindowsLogin.PreferAdmin(store, () => true) &&
            Refused(store, LoginMode.Automatic, false) && Refused(store, LoginMode.Automatic) &&
            store.Task == LoginTask.LoginOnly && store.Run == null,
            "the original login-only task remains effective and survives a cancelled or failed upgrade");
        store.BlockUpgrade = false;
        Startup.Change(store, LoginMode.Automatic, true);
        check(store.Task == LoginTask.Active && store.Run == null && WindowsLogin.PreferAdmin(store, () => true) &&
            !WindowsLogin.PreferAdmin(store, () => false) &&
            !WindowsLogin.PreferAdmin(new Fake { Task = LoginTask.Other }, () => true) &&
            !WindowsLogin.PreferAdmin(new Fake { Task = LoginTask.Disabled }, () => true) &&
            !WindowsLogin.PreferAdmin(new Fake(), () => true),
            "only a matching enabled task in a verified installation can request UAC on manual launch");
        check(Refused(new Fake { Task = LoginTask.LoginOnly, Run = Startup.Command(File) }, LoginMode.Automatic),
            "an ambiguous Run entry prevents in-place task migration");
        var descriptor = new RawSecurityDescriptor(WindowsLogin.Security(sid));
        var access = descriptor.DiscretionaryAcl!.Cast<CommonAce>().ToArray();
        check(descriptor.Owner!.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) &&
            descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) && access.Length == 3 &&
            access.All(ace => ace.AceQualifier == AceQualifier.AccessAllowed) &&
            access.Single(ace => ace.SecurityIdentifier.Value == sid).AccessMask == 0x120089 &&
            access.Count(ace => ace.AccessMask == 0x1f01ff && ace.SecurityIdentifier.Value is "S-1-5-18" or "S-1-5-32-544") == 2,
            "task ACL grants the account read access and reserves full access for administrators and SYSTEM");
        const string root = @"C:\Program Files";
        check(WindowsLogin.ProtectedLocation(File, root) &&
            !WindowsLogin.ProtectedLocation(@"C:\Program Files X\Luma\Luma.exe", root) &&
            !WindowsLogin.ProtectedLocation(@"C:\Program Files\..\user\Luma.exe", root) &&
            !WindowsLogin.ProtectedLocation(@"C:\Program Files\%APPDATA%\Luma.exe", root) &&
            !WindowsLogin.ProtectedLocation(@"C:\Users\owner\Luma.exe", root),
            "administrator tasks require a fixed Program Files subdirectory before ACL verification");
        string xml = WindowsLogin.Definition(sid, File, sid);
        var old = XElement.Parse(xml);
        var n = old.Name.Namespace;
        old.Descendants(n + "Source").Single().Value = "LumaRGB.Login.v1";
        old.Descendants(n + "MultipleInstancesPolicy").Single().Value = "IgnoreNew";
        old.Descendants(n + "SessionStateChangeTrigger").Single().Remove();
        check(WindowsLogin.Matches(old.ToString(), sid, File) &&
            !WindowsLogin.Matches(old.ToString().Replace("IgnoreNew", "Parallel"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("ConsoleConnect", "RemoteConnect"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("AllowStartOnDemand>false", "AllowStartOnDemand>true"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("PT0S", "PT1H"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("Parallel", "IgnoreNew"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("</SessionStateChangeTrigger>", "<Enabled>false</Enabled></SessionStateChangeTrigger>"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("</Triggers>", "<LogonTrigger/></Triggers>"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("LumaRGB.Login.v2", "LumaRGB.Login.v1"), sid, File),
            "v1 remains readable and v2 requires exactly one local console reconnect and one login trigger");
        var different = XElement.Parse(xml);
        different.Descendants(n + "SessionStateChangeTrigger").Single().Element(n + "UserId")!.Value = sid + "0";
        check(!WindowsLogin.Matches(different.ToString(), sid, File), "the console trigger must target the logon account");
        check(WindowsLogin.Matches(xml, sid, File) && !WindowsLogin.Matches(xml, sid + "0", File) &&
            !WindowsLogin.Matches(xml, sid, File + "x") && !WindowsLogin.Matches(xml.Replace("--tray", "--admin"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("InteractiveToken", "Password"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("HighestAvailable", "LeastPrivilege"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("</LogonTrigger>", "<Enabled>false</Enabled></LogonTrigger>"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("</LogonTrigger>", "<Repetition/></LogonTrigger>"), sid, File) &&
            !WindowsLogin.Matches(xml.Replace("</Actions>", "<Exec/></Actions>"), sid, File),
            "task identity includes the logon user, interactive token, fixed executable, arguments and single action");

        using var current = WindowsIdentity.GetCurrent();
        string currentSid = current.User!.Value;
        string WithTrigger(string principal, string trigger)
        {
            var task = XElement.Parse(WindowsLogin.Definition(principal, File, principal));
            XNamespace ns = task.Name.Namespace;
            task.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value = trigger;
            return task.ToString();
        }
        check(WindowsLogin.Matches(WithTrigger(currentSid, current.Name), currentSid, File) &&
            !WindowsLogin.Matches(WithTrigger(currentSid, current.Name + "-other"), currentSid, File) &&
            !WindowsLogin.Matches(WithTrigger(currentSid, ""), currentSid, File) &&
            !WindowsLogin.Matches(WithTrigger(sid, current.Name), sid, File),
            "saved logon triggers may use the current qualified name only with the matching principal SID");
        check(WindowsLogin.Matches(WindowsLogin.Definition(currentSid, File, current.Name), currentSid, File) &&
            !WindowsLogin.Matches(WindowsLogin.Definition(currentSid, File, current.Name.Split('\\').Last()), currentSid, File) &&
            !WindowsLogin.Matches(WindowsLogin.Definition(sid, File, current.Name), sid, File),
            "a bare name or a qualified name for the wrong principal cannot authorize a console trigger");
    }

    // Explicit read-only check. Registration may normalize more than NewTask.
    internal static void Inspect(string executable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        try
        {
            service.Connect();
            dynamic folder = service.GetFolder(@"\");
            try
            {
                dynamic task = folder.GetTask("Luma RGB - " + sid);
                try
                {
                    string xml = task.Xml;
                    if (!task.Enabled || !WindowsLogin.Matches(xml, sid, Path.GetFullPath(executable)))
                        throw new Exception("The installed login task did not match the expected program and account.");
                    Console.WriteLine("PASS  Registered task matches the current account, trigger, tray action and installation.");
                }
                finally { Marshal.ReleaseComObject(task); }
            }
            finally { Marshal.ReleaseComObject(folder); }
        }
        finally { Marshal.ReleaseComObject(service); }
    }

    // Explicit opt-in. Let Windows parse and reserialize a definition in memory.
    // No task folder, registration, Run key, UAC or real program is involved.
    internal static void Schema()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        try
        {
            service.Connect();
            dynamic task = service.NewTask(0);
            try
            {
                task.XmlText = WindowsLogin.Definition(sid, File, identity.Name);
                string xml = task.XmlText;
                if (!WindowsLogin.Matches(xml, sid, File) || task.Settings.ExecutionTimeLimit != "PT0S" ||
                    task.Settings.DisallowStartIfOnBatteries || task.Settings.StopIfGoingOnBatteries ||
                    task.Settings.AllowDemandStart || task.Settings.Hidden)
                    throw new Exception("Windows did not preserve the intended in-memory login task");

                Console.WriteLine("PASS  Windows Task Scheduler in-memory XML round trip. No task registered.");
            }
            finally { Marshal.ReleaseComObject(task); }
        }
        finally { Marshal.ReleaseComObject(service); }
    }
}
