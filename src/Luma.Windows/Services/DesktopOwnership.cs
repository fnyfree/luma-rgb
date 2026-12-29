using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Luma.Windows.Services;

// A logon trigger can run in a disconnected session, even for the same SID.
// Only Windows decides which session is attached to the physical console.
internal sealed class ConsoleSeat(int session, Func<uint> read)
{
    private long? _away;
    private bool _lost;
    internal static ConsoleSeat Current()
    {
        using var process = Process.GetCurrentProcess();
        return new(process.SessionId, WTSGetActiveConsoleSessionId);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    private bool Here(uint id) => session > 0 && id == session;
    internal bool Attached => Here(read());

    internal async Task<bool> AtStartupAsync(int timeoutMs = 6000)
    {
        long start = Environment.TickCount64;
        while (true)
        {
            var id = read();
            if (Here(id)) return true;
            // 0xffffffff is the documented detach/attach gap. A definite
            // foreign session (including session zero) must never take over.
            if (id != uint.MaxValue || Environment.TickCount64 - start >= timeoutMs) return false;
            await Task.Delay(100);
        }
    }

    // Sample on the existing one-second heartbeat, never on a device thread.
    // A screen lock, a stray disconnect notification or a short reattach
    // must not retire the owner. Check again after any asynchronous UI veto.
    internal bool ShouldRetire(long now)
    {
        uint id = read();
        if (Here(id))
        {
            _away = null;
            _lost = false;
            return false;
        }
        _away ??= now;
        // After a confirmed detach, an ambiguous read cannot resume output.
        _lost |= now - _away >= (id == uint.MaxValue ? 6000 : 1500);
        return _lost;
    }
}

// The hardware lease conveys no commands, settings, PID, window or privilege.
// Existence alone excludes every other account, session and installation.
// Never use a local fallback if access to the global namespace is denied.
internal sealed class DesktopOwnership(string owner, string file, bool elevated, bool packaged,
    ConsoleSeat? console, string machine, Func<bool>? legacy = null) : IDisposable
{
    internal const string Machine = @"Global\LumaRGB-Hardware-v1";
    private static string Participant(int pid) => $@"Global\LumaRGB-Participant-v1-{pid}";

    // Older releases know only their local activation object. Don't assume
    // an empty machine lease is safe while one still runs under a different
    // account, even when both tokens belong to the same interactive session.
    // A presence marker also keeps an isolated preview or view in this build
    // from being mistaken for a legacy tray. It grants no right to start.
    internal static EventWaitHandle? MarkProcess() => MarkParticipant(Participant(Environment.ProcessId));

    internal static EventWaitHandle? MarkParticipant(string name)
    {
        try
        {
            // Only the version marker crosses accounts. Neither the hardware
            // lease nor any command, activation or handoff channel uses this ACL.
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user) return null;
            var security = new EventWaitHandleSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                EventWaitHandleRights.Synchronize, AccessControlType.Allow));
            var marker = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out bool created, security);
            if (created) return marker;
            marker.Dispose();
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    internal static bool Participating(string name)
    {
        try
        {
            if (!EventWaitHandleAcl.TryOpenExisting(name, EventWaitHandleRights.Synchronize, out var marker))
                return false;
            marker.Dispose();
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static bool HasLegacyDesktop()
    {
        var processes = Process.GetProcessesByName("Luma");
        try { return HasLegacyDesktop(processes, Environment.ProcessId, static pid => Participating(Participant(pid))); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static bool HasLegacyDesktop(IEnumerable<Process> processes, int current, Func<int, bool> marked)
    {
        foreach (var other in processes)
        {
            try
            {
                if (other.Id == current) continue;
                if (!marked(other.Id)) return true;
            }
            catch (InvalidOperationException) { /* process already gone */ }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or
                System.ComponentModel.Win32Exception or WaitHandleCannotBeOpenedException) { return true; }
        }
        return false;
    }

    private EventWaitHandle? _opening, _local, _lease, _adminMarker;
    private static DesktopOwnership? _teardown;
    private UpdateGate? _updates, _upgrade;
    private RegisteredWaitHandle? _show;
    private readonly string _channel = UpdateGate.UpgradeChannel(owner, file);
    private string AdminMarker => _channel + "-admin-ui-v1";
    private static readonly NamedWaitHandleOptions Local = new() { CurrentSessionOnly = true, CurrentUserOnly = true };
    private readonly string _ticket = owner + "-starting-v1";
    internal bool OwnsHardware => _lease != null;
    internal bool RequestedAdmin { get; private set; }
    internal bool TookOver { get; private set; }
    internal bool CanStart => _local != null && (console == null || OwnsHardware && console.Attached);
    internal bool ShouldRetire => console?.ShouldRetire(Environment.TickCount64) == true;
    private bool Portable => console != null && !packaged;

    // The startup ticket serializes the short window between retiring an old
    // local tray and publishing its replacement. Never hold it over UAC.
    private static async Task<EventWaitHandle?> ClaimAsync(string name, int timeoutMs, Func<bool>? eligible = null)
    {
        long start = Environment.TickCount64;
        int retry = 8;
        do
        {
            if (eligible?.Invoke() == false) return null;
            try
            {
                var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out bool created);
                if (created) return handle;
                handle.Dispose();
            }
            catch (UnauthorizedAccessException) { /* an owner at another integrity level */ }
            long remaining = timeoutMs - (Environment.TickCount64 - start);
            if (remaining <= 0) return null;
            await Task.Delay((int)Math.Min(remaining, retry));
            retry = Math.Min(retry * 2, 160);
        } while (true);
    }

    // A null verdict is the only path that permits opening settings or a
    // transport. Ready means a request was handled by an existing instance.
    internal async Task<Handoff?> EnterAsync(LaunchIntent intent, bool silent, Func<bool> askSwitch,
        Func<Task<bool>> preferAdmin, int timeoutMs = 20000)
    {
        bool acquired = false;
        try
        {
            var verdict = await TryEnterAsync(intent, silent, askSwitch, preferAdmin, timeoutMs);
            acquired = verdict == null;
            return verdict;
        }
        finally
        {
            // Do not delay a waiting login while an error, a UAC prompt or an
            // activation-only process is still on screen.
            if (!acquired) Dispose();
        }
    }

    private async Task<Handoff?> TryEnterAsync(LaunchIntent intent, bool silent, Func<bool> askSwitch,
        Func<Task<bool>> preferAdmin, int timeoutMs)
    {
        if (console != null && !await console.AtStartupAsync()) return Handoff.OtherDesktop;
        if (intent == LaunchIntent.Admin && !elevated) return Handoff.Access;
        try
        {
            _opening = await ClaimAsync(_ticket, timeoutMs, () => console?.Attached != false);
            if (console is { Attached: false }) return Handoff.OtherDesktop;
            if (_opening == null) return Handoff.Busy;

            // A second click is a display request, not a new administrator
            // launch. A marker is only a shortcut to the existing show event.
            // Never use it to authorize a command, retirement or device access.
            if (Portable && !elevated && !silent && intent == LaunchIntent.Normal && TryShowExistingAdmin())
                return Handoff.Ready;

            // Never retire an existing tray (including --switch) before a
            // requested UAC. Cancelling must leave the original owner intact.
            if (Portable && !elevated && !silent && intent is (LaunchIntent.Normal or LaunchIntent.Switch))
            {
                // Scheduler RPCs can block before the ACL walk even starts.
                // Bound the whole read while we hold the startup ticket. Only
                // this continuation may decide to elevate or retire a tray.
                bool prefer;
                try
                {
                    prefer = await preferAdmin().WaitAsync(TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 4000)));
                }
                catch (TimeoutException) { return Handoff.LoginTimeout; }
                if (!console!.Attached) return Handoff.OtherDesktop;
                if (prefer)
                {
                    RequestedAdmin = true;
                    return Handoff.Access;
                }
            }
            if (console is { Attached: false }) return Handoff.OtherDesktop;

            if (intent is LaunchIntent.Switch or LaunchIntent.Prepare)
            {
                var result = await UpdateGate.PrepareAsync(owner, timeoutMs);
                if (result != Handoff.Ready) return result;
                // An updater must not be told it is safe to replace files while
                // another session is still draining or a pre-lease copy is active.
                if (intent == LaunchIntent.Prepare) return await ReserveMachineAsync(timeoutMs) ?? Handoff.Ready;
            }

            _local = new(false, EventResetMode.AutoReset, owner, out bool first);
            if (!first)
            {
                if (intent == LaunchIntent.Switch) return Handoff.Busy;
                if (Portable && elevated)
                {
                    // Only a non-elevated tray from this exact installation
                    // listens. Never signal a general update as a fallback.
                    _local.Dispose();
                    _local = null;
                    if (!console!.Attached) return Handoff.OtherDesktop;
                    var result = await UpgradeAsync(silent, timeoutMs);
                    if (result is not (Handoff.Ready or Handoff.Legacy)) return result;
                    _local = new(false, EventResetMode.AutoReset, owner, out first);
                    TookOver = first && result == Handoff.Ready;
                }
                if (!first)
                {
                    if (!silent && Portable && askSwitch())
                    {
                        _local.Dispose();
                        _local = null;
                        if (!console!.Attached) return Handoff.OtherDesktop;
                        var result = await UpdateGate.PrepareAsync(owner, timeoutMs);
                        if (result != Handoff.Ready) return result;
                        _local = new(false, EventResetMode.AutoReset, owner, out first);
                        if (!first) return Handoff.Busy;
                    }
                    else
                    {
                        if (!silent) _local.Set();
                        return Handoff.Ready;
                    }
                }
            }

            return await ReserveMachineAsync(timeoutMs);
        }
        catch (UnauthorizedAccessException) { return Handoff.Access; }
        catch (Exception e) when (e is IOException or WaitHandleCannotBeOpenedException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        { return Handoff.Failed; }
    }

    private async Task<Handoff?> ReserveMachineAsync(int timeoutMs)
    {
        if (console == null) return null; // An isolated --preview has no physical transport.
        _lease = await ClaimAsync(machine, timeoutMs, () => console.Attached);
        if (!console.Attached) return Handoff.OtherDesktop;
        if (_lease == null) return Handoff.HardwareBusy;
        // A concurrent short-lived login may still be loading the CLR and
        // not have published its version marker yet.
        long since = Environment.TickCount64;
        while (legacy?.Invoke() == true)
        {
            if (!console.Attached) return Handoff.OtherDesktop;
            if (Environment.TickCount64 - since >= Math.Min(2000, timeoutMs)) return Handoff.LegacyDesktop;
            await Task.Delay(200);
        }
        return console.Attached ? null : Handoff.OtherDesktop;
    }

    private async Task<Handoff> UpgradeAsync(bool silent, int timeoutMs)
    {
        long start = Environment.TickCount64;
        while (true)
        {
            if (!console!.Attached) return Handoff.OtherDesktop;
            int left = timeoutMs - (int)(Environment.TickCount64 - start);
            if (left <= 0) return Handoff.Busy;
            var result = await UpdateGate.PrepareAsync(owner, left, _channel);
            // A logon trigger can arrive before a launched panel is ready.
            // Never force a save or close a busy panel on timeout.
            if (result != Handoff.Busy || !silent || left < 500) return result;
            await Task.Delay(500);
        }
    }

    private bool TryShowExistingAdmin()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(AdminMarker, Local, out var marker)) return false;
            using (marker)
            {
                if (!EventWaitHandle.TryOpenExisting(owner, out var panel)) return false;
                using (panel)
                {
                    if (!console!.Attached) return false;
                    panel.Set();
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        { return false; } // Keep all existing access checks and the UAC fallback.
    }

    internal void Publish(Action show, Func<Task<bool>> retire)
    {
        _show = ThreadPool.RegisterWaitForSingleObject(_local!, (_, _) => show(), null, Timeout.Infinite, false);
        if (Portable)
        {
            _updates = UpdateGate.Listen(owner, retire);
            if (!elevated) _upgrade = UpdateGate.Listen(_channel, retire);
            else
            {
                try { _adminMarker = new(false, EventResetMode.ManualReset, AdminMarker, Local, out _); }
                catch (Exception e) when (e is IOException or WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
                { /* Optional fast path. The original activation channel is still available. */ }
            }
        }
        _opening?.Dispose();
        _opening = null;
    }

    private void StopListening(bool releaseLocal = false)
    {
        _adminMarker?.Dispose();
        _adminMarker = null;
        _upgrade?.Dispose();
        _updates?.Dispose();
        if (releaseLocal && _local != null)
        {
            UpdateGate.StopListening(_show, _local);
            _local = null;
        }
        else _show?.Unregister(null);
        _show = null;
        _upgrade = _updates = null;
    }

    // A fast console return may launch this same desktop while its old copy
    // is still closing. Queue that launch instead of activating a dying tray.
    internal void BeginClose()
    {
        if (_opening != null || _lease == null) return;
        try { _opening = new(false, EventResetMode.ManualReset, _ticket); }
        catch (Exception e) when (e is IOException or WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        { /* A higher-integrity successor may already hold the startup ticket. */ }
    }

    // A native transfer can outlive the bounded shutdown wait. In the real
    // app leave both names rooted until Windows tears down the process.
    internal void HoldThroughExit()
    {
        StopListening();
        Interlocked.Exchange(ref _teardown, this);
    }

    public void Dispose()
    {
        StopListening(releaseLocal: true);
        _lease?.Dispose();
        _lease = null;
        _opening?.Dispose();
        _opening = null;
    }
}
