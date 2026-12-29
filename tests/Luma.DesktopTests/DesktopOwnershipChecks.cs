using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class DesktopOwnershipChecks
{
    // Every local and machine-wide object in this suite has a throwaway name.
    // Different suffixes stand in for separate Windows session namespaces.
    private static readonly MemoryModule[] Slots =
        [new("A", "DDR5", "A2", 32768, 0x22), new("A", "DDR5", "B2", 32768, 0x22)];

    private static int Zones(bool elevated)
    {
        var plan = OutputFactory.Automatic(new(false, false, false, false, false), true, true, false,
            memory: elevated && OutputFactory.UseMemory(Slots, null));
        return plan.Kinds.Sum(kind => kind switch
        {
            OutputKind.Aura => 4, OutputKind.Colorful => 1, OutputKind.Ene => Slots.Length,
            _ => throw new InvalidOperationException()
        });
    }

    private const string File = @"C:\Program Files\Luma RGB\Luma.exe";
    private static readonly Func<Task<bool>> Manual = () => Task.FromResult(false);
    private static readonly Func<Task<bool>> Automatic = () => Task.FromResult(true);

    private static DesktopOwnership ProcessGate(Guid id, int session) =>
        new($@"Local\Luma-ProcessTest-{id:N}-{session}", File, true, false,
            new ConsoleSeat(session, () => (uint)session), $@"Global\Luma-ProcessTest-{id:N}");

    // A second copy of this test executable, without a dispatcher, settings or
    // device code. Both ends use a fresh random test name, never a Luma name.
    internal static async Task<int> OwnerProcess(Guid id)
    {
        var lease = ProcessGate(id, 2);
        if (await lease.EnterAsync(LaunchIntent.Normal, true, () => false, Manual) != null) return 1;
        lease.Publish(() => { }, () => Task.FromResult(false));
        lease.HoldThroughExit();
        Console.WriteLine("HELD");
        if (Console.ReadLine() != "EXIT") return 2;
        // No Dispose. Exercise the kernel cleanup path, including loss of a
        // process before its normal hardware cleanup could run.
        return 0;
    }

    internal static async Task ProcessExit()
    {
        var id = Guid.NewGuid();
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(DesktopOwnershipChecks).Assembly.Location);
        else if (!Path.GetFileName(start.FileName).Equals("Luma.DesktopTests.exe", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Run this check from the desktop test host.");
        start.ArgumentList.Add("--virtual-sessions-owner");
        start.ArgumentList.Add(id.ToString("N"));
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
        using var child = Process.Start(start) ?? throw new Exception("Missing child");
        try
        {
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) != "HELD")
                throw new Exception("Test process could not acquire the lease");
            using var rival = ProcessGate(id, 3);
            if (await rival.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0) != Handoff.HardwareBusy ||
                rival.OwnsHardware) throw new Exception("Concurrent hardware owners");
            await child.StandardInput.WriteLineAsync("EXIT");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync();
        }
        using var next = ProcessGate(id, 3);
        if (child.ExitCode != 0 || await next.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0) != null ||
            !next.CanStart) throw new Exception("Stale lease after process exit");
        Console.WriteLine("PASS  real test processes block simultaneous ownership and recover after exit without Dispose");
    }

    internal static async Task SameDesktop(Action<bool, string> check)
    {
        // Use this test process as the peer on the same desktop. The two
        // accounts have different local activation names and no shared SID.
        using var peer = Process.GetCurrentProcess();
        int caller = peer.Id ^ 1;
        string key = "Luma-Test-" + Guid.NewGuid().ToString("N");
        string machine = @"Global\" + key;
        bool verified = false;
        bool Legacy() => DesktopOwnership.HasLegacyDesktop([peer], caller, pid => pid == peer.Id && verified);
        using var entering = new DesktopOwnership(key + "-other-account", File, false, false, new(7, () => 7), machine, Legacy);
        check(await entering.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0) == Handoff.LegacyDesktop &&
            !entering.CanStart && !entering.OwnsHardware, "same-desktop unmarked peer prevents a second account from taking hardware");
        verified = true;
        check(!Legacy() && !DesktopOwnership.HasLegacyDesktop([peer], peer.Id, _ => throw new Exception("self probed")),
            "a marked same-desktop view is harmless and the current PID is never probed");
        using var retry = new DesktopOwnership(key + "-retry", File, true, false, new(7, () => 7), machine, Legacy);
        check(await retry.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0) == null && retry.OwnsHardware,
            "a blocked same-session launch releases its startup ticket and machine lease");
    }

    internal static async Task Participant(Action<bool, string> check)
    {
        string key = "Luma-Test-" + Guid.NewGuid().ToString("N");
        string name = @"Global\" + key + "-marker";
        string machine = @"Global\" + key + "-hardware";
        var auth = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        using (var marker = DesktopOwnership.MarkParticipant(name) ?? throw new IOException("No test marker"))
        {
            var rules = marker.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<EventWaitHandleAccessRule>().ToArray();
            check(rules.Any(r => r.IdentityReference.Equals(auth) && r.AccessControlType == AccessControlType.Allow &&
                r.EventWaitHandleRights == EventWaitHandleRights.Synchronize),
                "a preview marker grants other authenticated accounts only synchronization rights");
        }
        check(!DesktopOwnership.Participating(name), "a missing participant stays unverified");
        using (var collision = new Semaphore(0, 1, name))
            check(!DesktopOwnership.Participating(name) && DesktopOwnership.MarkParticipant(name) == null,
                "a wrong-type marker cannot verify a foreign process");
        var noSync = new EventWaitHandleSecurity();
        noSync.SetAccessRuleProtection(true, false);
        noSync.AddAccessRule(new(auth, EventWaitHandleRights.ReadPermissions, AccessControlType.Allow));
        using (var denied = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out _, noSync))
            check(!DesktopOwnership.Participating(name), "access denial remains an unverified participant");
        // Reproduce the access a different signed-in account gets. This test
        // event allows SYNCHRONIZE but not the default MODIFY_STATE access.
        var restricted = new EventWaitHandleSecurity();
        restricted.SetAccessRuleProtection(true, false);
        restricted.AddAccessRule(new(auth, EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        using var preview = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out bool fresh, restricted);
        bool writable;
        try
        {
            writable = EventWaitHandleAcl.TryOpenExisting(name, EventWaitHandleRights.Modify, out var edit);
            edit?.Dispose();
        }
        catch (UnauthorizedAccessException) { writable = false; }
        check(fresh && !writable && DesktopOwnership.Participating(name),
            "a synchronize-only preview can be identified without opening it for modification");
        using var console = new DesktopOwnership(key + "-console", File, false, false, new(3, () => 3),
            machine, () => !DesktopOwnership.Participating(name));
        using var rival = new DesktopOwnership(key + "-rival", File, true, false, new(5, () => 5), machine);
        check(await console.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0) == null &&
            console.OwnsHardware && await rival.EnterAsync(LaunchIntent.Normal, true, () => false, Manual, 0)
                == Handoff.HardwareBusy, "a cross-account preview never blocks the sole local hardware lease or grants a second one");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var id = Guid.NewGuid().ToString("N");
        var key = $@"Local\Luma-SessionTest-{id}";
        var machine = $@"Global\Luma-SessionTest-{id}";
        uint active = 1;
        DesktopOwnership Start(int session, bool elevated = false, string? path = null,
            bool preview = false, bool packaged = false, bool legacy = false) =>
            new($"{key}-{session}-{(preview ? "preview" : "tray")}", path ?? File, elevated, packaged,
                preview ? null : new ConsoleSeat(session, () => Volatile.Read(ref active)), machine, () => legacy);
        static Task<Handoff?> Enter(DesktopOwnership process, bool tray = true, int wait = 2500) =>
            process.EnterAsync(LaunchIntent.Normal, tray, () => false, Manual, wait);
        static Task<bool> Refuse() => Task.FromResult(false);
        static Task<bool> Unexpected() => throw new Exception("Unexpected login preference or retirement request");
        using (var console = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-1", out var first))
        using (var other = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-17", out var second))
        using (var login = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-1", out var third))
            check(first && second && !third && Zones(false) == 5 && Zones(true) == 7,
                "legacy local-only model reproduces two independent claims, five console zones and a blocked local admin");

        check(!OutputFactory.DirectMemoryEligible(false, true, Slots, null) &&
            !OutputFactory.DirectMemoryEligible(true, true, Slots, false) &&
            !OutputFactory.DirectMemoryEligible(true, false, Slots, true) &&
            !OutputFactory.DirectMemoryEligible(true, true, [], true) &&
            OutputFactory.DirectMemoryEligible(true, true, Slots, null),
            "administrator control respects memory opt-out, package limits, eligibility and the actual token");
        var seat = new ConsoleSeat(1, () => active);
        check(seat.Attached && !seat.ShouldRetire(0) && !new ConsoleSeat(0, () => 0).Attached,
            "the physical session is eligible and session zero is refused");
        active = uint.MaxValue;
        check(!await seat.AtStartupAsync(0) && !seat.ShouldRetire(1000) && !seat.ShouldRetire(5000),
            "the attach gap cannot grant a lease or retire the tray on a transient disconnect");
        active = 1;
        check(!seat.ShouldRetire(9000), "a reattached or locked console keeps its owner");
        int reads = 0;
        var attaching = new ConsoleSeat(1, () => ++reads == 1 ? uint.MaxValue : 1);
        check(await attaching.AtStartupAsync(1000) && reads == 2, "logon waits through a transient attach gap");
        active = 17;
        check(!seat.ShouldRetire(11000) && seat.ShouldRetire(13000), "persistent console migration drains the old desktop");
        active = uint.MaxValue;
        check(seat.ShouldRetire(13100), "an ambiguous session ID cannot resume a detached controller");
        active = 1;
        check(!seat.ShouldRetire(15000), "returning during a pending save cancels a stale retirement");
        using (var secondary = Start(17, true))
        using (var remote = Start(17))
        using (var prepare = Start(17, true))
        using (var isolated = Start(17, preview: true))
        {
            check(await secondary.EnterAsync(LaunchIntent.Normal, true, () => true, Unexpected) == Handoff.OtherDesktop &&
                await remote.EnterAsync(LaunchIntent.Admin, false, () => true, Unexpected) == Handoff.OtherDesktop &&
                await prepare.EnterAsync(LaunchIntent.Prepare, false, () => true, Unexpected) == Handoff.OtherDesktop &&
                !secondary.OwnsHardware && !remote.OwnsHardware && !prepare.OwnsHardware,
                "secondary login, manual UAC and a remote prepare cannot open devices or ask for retirement");
            check(await isolated.EnterAsync(LaunchIntent.Normal, false, () => false, Unexpected) == null &&
                isolated.CanStart && !isolated.OwnsHardware,
                "preview can run on another desktop and never claims hardware");
        }

        using (var requested = Start(1))
        {
            check(await requested.EnterAsync(LaunchIntent.Normal, false, () => false, Automatic) == Handoff.Access &&
                requested.RequestedAdmin && !requested.OwnsHardware,
                "manual start with administrator login requests UAC before any device or settings access");
        }
        using (var delayed = Start(1))
        using (var successor = Start(1, true))
        {
            // A scheduler RPC can remain blocked past the ACL walk's own
            // cancellation budget. No actual scheduler or UAC is involved.
            var lookup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = delayed.EnterAsync(LaunchIntent.Switch, false, () => false, () => lookup.Task, 80);
            try
            {
                var first = await Task.WhenAny(pending, Task.Delay(2000));
                check(first == pending && await pending == Handoff.LoginTimeout &&
                    !delayed.RequestedAdmin && !delayed.OwnsHardware,
                    "a stalled login query cannot hold the startup ticket indefinitely or request elevation");
                check(await Enter(successor, wait: 0) == null && successor.CanStart,
                    "an administrator login can proceed before a timed-out lookup returns");
                lookup.SetResult(true);
                await Task.Yield();
                check(!delayed.RequestedAdmin && !delayed.CanStart && successor.CanStart,
                    "a late preference result cannot retire the new owner or revive a UAC request");
            }
            finally
            {
                lookup.TrySetResult(true);
                await pending;
            }
        }
        using (var loggedOut = Start(1))
        {
            check(await loggedOut.EnterAsync(LaunchIntent.Normal, false, () => false, () =>
            {
                active = 17;
                return Task.FromResult(true);
            }) == Handoff.OtherDesktop && !loggedOut.OwnsHardware, "desktop change during task lookup cancels elevation");
        }
        active = 1;
        var scope = UpdateGate.Scope("test-user", 1);
        var command = UpdateGate.Command(File, LaunchIntent.Admin, scope)!;
        check(command.Verb == "runas" && command.ArgumentList.SequenceEqual(["--admin", "--elevated-for", scope]) &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), scope, true) == LaunchIntent.Admin &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), UpdateGate.Scope("test-user", 17), true) == LaunchIntent.Invalid &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), UpdateGate.Scope("different-user", 1), true) == LaunchIntent.Invalid &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), scope, false) == LaunchIntent.Invalid,
            "manual administrator start is bound to the initiating account, session and elevated token");
        using (var blocked = Start(1, legacy: true))
        {
            check(await Enter(blocked, wait: 0) == Handoff.LegacyDesktop && !blocked.OwnsHardware && !blocked.CanStart,
                "an uncoordinated older desktop prevents startup");
        }

        using var ordinary = Start(1);
        check(await ordinary.EnterAsync(LaunchIntent.Normal, true, () => false, Unexpected) == null &&
            ordinary.OwnsHardware && ordinary.CanStart, "ordinary tray login never prompts at logon");
        bool busy = true;
        int requests = 0;
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ordinary.Publish(() => { }, async () =>
        {
            Interlocked.Increment(ref requests);
            if (busy) return false;
            draining.TrySetResult();
            await drained.Task;
            ordinary.Dispose();
            return true;
        });
        await CheckZones(ordinary, false, check);
        using (var second = Start(17, true))
        using (var different = Start(1, true, @"C:\Other\Luma.exe"))
        using (var same = Start(1))
        {
            check(await Enter(second) == Handoff.OtherDesktop && await Enter(different) == Handoff.Ready &&
                await Enter(same) == Handoff.Ready && requests == 0 && ordinary.OwnsHardware,
                "neither a foreign elevated login nor a different installation displaces the owner");
        }

        using (var launch = Start(1))
        {
            check(await launch.EnterAsync(LaunchIntent.Normal, false, () => false, Automatic) == Handoff.Access &&
                await UpdateGate.StartAsync(File, LaunchIntent.Admin, scope, _ => throw new System.ComponentModel.Win32Exception(1223))
                    == Handoff.Cancelled && requests == 0 && ordinary.OwnsHardware && !launch.OwnsHardware,
                "cancelling UAC leaves the original ordinary tray and pending settings intact");
        }
        using (var refused = Start(1, true))
            check(await Enter(refused, tray: false) == Handoff.Busy && requests == 1 && ordinary.OwnsHardware && !refused.OwnsHardware,
                "a busy or unsaved owner can veto a priority request");
        busy = false;
        using var admin = Start(1, true);
        var upgrade = Enter(admin);
        await draining.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using (var impatient = Start(1))
            check(!upgrade.IsCompleted && !admin.OwnsHardware && ordinary.OwnsHardware &&
                await Enter(impatient, wait: 0) == Handoff.Busy && !impatient.OwnsHardware,
                "a third start cannot take the lease while the first tray saves, drains RGB and closes LCD");
        drained.SetResult();
        check(await upgrade == null && admin.CanStart && admin.TookOver && !ordinary.OwnsHardware && requests == 2,
            "a delayed administrator login replaces the ordinary owner after drain");
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int shows = 0;
        admin.Publish(() => { Interlocked.Increment(ref shows); activated.TrySetResult(); }, Refuse);
        await CheckZones(admin, true, check);
        using (var repeat = Start(1, path: File.ToLowerInvariant()))
        {
            check(await repeat.EnterAsync(LaunchIntent.Normal, false, () => throw new Exception("Unexpected switch"),
                Unexpected) == Handoff.Ready && !repeat.OwnsHardware && !repeat.RequestedAdmin && admin.CanStart,
                "a duplicate foreground launch shows the same administrator without a task lookup or new UAC");
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check(Volatile.Read(ref shows) == 1, "the foreground request reaches the published tray exactly once");
        }
        using (var fromElsewhere = Start(1, path: @"C:\Second\Luma.exe"))
        using (var switcher = Start(1))
        {
            check(await fromElsewhere.EnterAsync(LaunchIntent.Normal, false, () => false, Automatic) == Handoff.Access &&
                await switcher.EnterAsync(LaunchIntent.Switch, false, () => false, Automatic) == Handoff.Access &&
                fromElsewhere.RequestedAdmin && switcher.RequestedAdmin && admin.CanStart,
                "other paths and explicit switches never use the administrator display shortcut");
        }
        using (var again = Start(1, true))
        using (var regular = Start(1))
        using (var late = Start(1, true))
        {
            check(await Enter(again) == Handoff.Ready && await Enter(regular) == Handoff.Ready &&
                await late.EnterAsync(LaunchIntent.Admin, false, () => false, Unexpected) == Handoff.Ready &&
                !again.OwnsHardware && !regular.OwnsHardware && !late.OwnsHardware && admin.OwnsHardware,
                "an existing administrator keeps ownership on duplicate logins, UAC completion or ordinary starts");
            for (int i = 0; i < 200 && Volatile.Read(ref shows) < 2; i++) await Task.Delay(10);
            check(Volatile.Read(ref shows) == 2, "tray starts stay silent and only the UAC completion opens the panel");
        }
        active = 17;
        using (var updater = Start(17, true))
            check(await updater.EnterAsync(LaunchIntent.Prepare, false, () => false, Unexpected, 0) ==
                Handoff.HardwareBusy && !updater.CanStart, "update readiness covers owners on other desktops");
        using (var impatient = Start(17, true))
            check(!admin.CanStart && await Enter(impatient, wait: 0) == Handoff.HardwareBusy && !impatient.OwnsHardware,
                "even a newly attached desktop must wait for the machine-wide lease");
        using var next = Start(17, true);
        var takeover = Enter(next);
        check(!takeover.IsCompleted && !next.OwnsHardware, "the incoming console waits without creating a second writer");
        admin.Dispose();
        check(await takeover == null && next.CanStart && !admin.OwnsHardware,
            "a clean release transfers the lease across desktop namespaces");
        next.Publish(() => { }, Refuse);
        active = 1;
        using (var middle = Start(1))
        {
            var start = Enter(middle);
            active = 17;
            check(await start == Handoff.OtherDesktop && !middle.OwnsHardware && next.OwnsHardware,
                "a desktop that detaches while queued cannot claim a stale lease");
        }
        next.Dispose();
        active = 1;
        using (var updater = Start(1))
            check(await updater.EnterAsync(LaunchIntent.Prepare, false, () => false, Unexpected, 0) ==
                Handoff.Ready && !updater.CanStart && !updater.OwnsHardware,
                "prepare-update never publishes a controller or triggers a manual launch preference");
        using (var back = Start(1, true))
        {
            check(await Enter(back) == null && back.OwnsHardware, "the original desktop can regain administrator control");
            back.Publish(() => { }, Refuse);
            back.BeginClose();
            using var returning = Start(1, true);
            var reconnect = Enter(returning);
            check(!reconnect.IsCompleted && back.OwnsHardware && !returning.OwnsHardware,
                "a reconnect during shutdown does not signal the closing tray");
            back.Dispose();
            check(await reconnect == null && returning.CanStart,
                "a fast reconnect on the same desktop recovers after teardown");
        }
        using (var store = Start(1, packaged: true))
            check(await store.EnterAsync(LaunchIntent.Normal, false, () => false, Unexpected) == null && store.CanStart,
                "a packaged launch participates in exclusion without consulting administrator preferences");
        using (var justStarted = Start(1))
        using (var automatic = Start(1, true))
        {
            int attempts = 0;
            if (await Enter(justStarted) != null) throw new Exception("Unexpected existing owner");
            var incoming = Enter(automatic);
            check(!incoming.IsCompleted && !automatic.OwnsHardware, "a simultaneous login waits for startup publication");
            justStarted.Publish(() => { }, () =>
            {
                if (Interlocked.Increment(ref attempts) == 1) return Task.FromResult(false);
                justStarted.Dispose();
                return Task.FromResult(true);
            });
            check(await incoming == null && automatic.TookOver && attempts == 2 && !justStarted.OwnsHardware,
                "silent administrator login retries a temporarily busy panel and takes over exactly once");
        }
        using (var sameUser = Start(1))
        using (var change = Start(1))
        {
            if (await Enter(sameUser) != null) throw new Exception("Unexpected existing owner");
            int retired = 0;
            sameUser.Publish(() => { }, () => { Interlocked.Increment(ref retired); return Refuse(); });
            check(await change.EnterAsync(LaunchIntent.Switch, false, () => false, Automatic) == Handoff.Access &&
                change.RequestedAdmin && retired == 0 && sameUser.CanStart,
                "an administrator preference asks for consent before a switch could retire the original owner");
        }
        // Model two launchers racing with conflicting console snapshots. Even
        // stale OS information cannot override the independent global lease.
        for (int i = 0; i < 24; i++)
        {
            using var a = new DesktopOwnership(key + "-a", File, true, false, new(3, () => 3), machine);
            using var b = new DesktopOwnership(key + "-b", File, false, false, new(5, () => 5), machine);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<Handoff?> Race(DesktopOwnership process)
            {
                await start.Task;
                return await Enter(process, wait: 0);
            }
            var one = Race(a);
            var two = Race(b);
            start.SetResult();
            var results = await Task.WhenAll(one, two);
            if (a.OwnsHardware == b.OwnsHardware || results.Count(v => v == null) != 1 ||
                results.Count(v => v == Handoff.HardwareBusy) != 1)
                throw new Exception("Hardware exclusion failed in simultaneous console race");
        }
        check(true, "24 simultaneous competing console claims each elect exactly one hardware writer");
        using (var collision = new Mutex(false, machine))
        using (var closed = Start(1))
            check(await Enter(closed) == Handoff.Failed && !closed.OwnsHardware,
                "wrong-type global name collisions fail closed without a local-only fallback");
        check(!EventWaitHandle.TryOpenExisting(machine, out _), "every temporary hardware lease has been released");
    }

    private static async Task CheckZones(DesktopOwnership owner, bool elevated, Action<bool, string> check)
    {
        if (!owner.CanStart || !owner.OwnsHardware) throw new Exception("Missing lease");
        var settings = new Preferences { Output = OutputKind.Auto, Power = false };
        bool allow = OutputFactory.DirectMemoryEligible(true, elevated, Slots, settings.DirectMemory);
        var plan = OutputFactory.Automatic(new(false, false, false, false, false), true, true, false, memory: allow);
        int connected = await VirtualRig.CheckBlackoutAsync(plan, settings);
        check(connected == (elevated ? 7 : 5) && !settings.Power && owner.CanStart,
            elevated ? "administrator tray routes two simulated ENE modules and five other zones with blackout preserved" :
            "ordinary tray routes only five non-memory zones and all remain dark");
    }
}
