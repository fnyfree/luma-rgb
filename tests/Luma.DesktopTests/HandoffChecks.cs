using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Services;
using System.ComponentModel;
using System.IO;

namespace Luma.DesktopTests;

internal static class HandoffChecks
{
    // Rapidly replace the listener without changing the installation or
    // session name. The first veto must not leak handles into the next
    // startup. An accepted request may still be draining physical I/O.
    internal static async Task Repeat(int rounds)
    {
        string key = $@"Local\Luma-Test-Churn-{Guid.NewGuid():N}";
        NamedWaitHandleOptions local = new() { CurrentSessionOnly = true, CurrentUserOnly = true };
        string[] suffixes = ["-retire-v1", "-busy-v1", "-changed-v2", "-requester-v1"];
        Dictionary<string, int> stale = [];
        int veto = 0, delayed = 0, ready = 0;
        for (int round = 0; round < rounds; round++)
        {
            using var owner = new EventWaitHandle(false, EventResetMode.AutoReset, key, out bool created);
            if (!created) throw new Exception($"Owner was still held before round {round}");
            for (int pass = 0; pass < 3; pass++)
            {
                bool release = pass == 2;
                bool refuse = !release && (pass == 0 || round % 16 != 0);
                using (var listener = UpdateGate.Listen(key, () =>
                {
                    if (release) owner.Dispose();
                    return Task.FromResult(!refuse);
                }))
                {
                    if (listener == null)
                    {
                        stale["unavailable"] = stale.GetValueOrDefault("unavailable") + 1;
                        break;
                    }
                    var result = await UpdateGate.PrepareAsync(key, !refuse && !release ? 35 : 3000).ConfigureAwait(false);
                    var expected = release ? Handoff.Ready : refuse ? Handoff.Busy : Handoff.Timeout;
                    if (result != expected || !release && owner.WaitOne(0))
                        throw new Exception($"Handoff #{round}.{pass} got {result}, expected {expected}");
                    if (refuse) veto++;
                    else if (release) ready++;
                    else delayed++;
                }
                foreach (string suffix in suffixes)
                {
                    if (!EventWaitHandle.TryOpenExisting(key + suffix, local, out var handle)) continue;
                    handle.Dispose();
                    stale[suffix] = stale.GetValueOrDefault(suffix) + 1;
                }
            }
        }
        Console.WriteLine($"Transfer cycles {rounds}, veto {veto}, timeout {delayed}, release {ready}");
        if (stale.Count > 0 || ready != rounds)
            throw new Exception("Stale listener events: " + string.Join(", ", stale.Select(e => $"{e.Key}={e.Value}")));
    }

    internal static async Task Run(Action<bool, string> verify)
    {
        await Repeat(16);
        verify(true, "successive vetoes and delays release all listener names before reuse in the same desktop");
        string key = $@"Local\Luma-Test-{Guid.NewGuid():N}";
        string scope = UpdateGate.Scope("example", 91);
        verify(scope != UpdateGate.Scope("example", 90) && scope != UpdateGate.Scope("other", 91) &&
            UpdateGate.Parse([], scope, false) == LaunchIntent.Normal &&
            UpdateGate.Parse(["--tray"], scope, false) == LaunchIntent.Normal &&
            UpdateGate.Parse(["--preview"], scope, true) == LaunchIntent.Normal &&
            UpdateGate.Parse(["--admin"], scope, false) == LaunchIntent.Admin &&
            UpdateGate.Parse(["--switch"], scope, true) == LaunchIntent.Switch &&
            UpdateGate.Parse(["--prepare-update"], scope, false) == LaunchIntent.Prepare,
            "plain startup and explicit switch actions are separate and elevation is scoped to one user and session");
        foreach (var bad in new string[][] { ["--admin", "other"], ["--tray", "--admin"],
            ["--switch", "--elevated-for", UpdateGate.Scope("second", 91)], ["--prepare-update", "--tray"],
            ["--unknown"], ["--switch", "C:\\external.exe"] })
            if (UpdateGate.Parse(bad, scope, true) != LaunchIntent.Invalid)
                throw new Exception("Unexpected command");
        const string program = @"C:\Program Files\Luma RGB\Luma.exe";
        var command = UpdateGate.Command(program, LaunchIntent.Switch, scope);
        verify(command is { FileName: program, Verb: "runas", UseShellExecute: true } &&
            command.ArgumentList.SequenceEqual(["--switch", "--elevated-for", scope]) &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), scope, true) == LaunchIntent.Switch &&
            UpdateGate.Parse(command.ArgumentList.ToArray(), scope, false) == LaunchIntent.Invalid &&
            UpdateGate.Command("Luma.exe", LaunchIntent.Switch, scope) == null &&
            UpdateGate.Command(@"C:\other.exe", LaunchIntent.Switch, scope) == null &&
            UpdateGate.Command(program, LaunchIntent.Normal, scope) == null,
            "administrator launch accepts only the current fully qualified Luma program and fixed flags");
        verify(await UpdateGate.StartAsync(program, LaunchIntent.Switch, scope,
            _ => throw new Win32Exception(1223)) == Handoff.Cancelled &&
            await UpdateGate.StartAsync(program, LaunchIntent.Prepare, scope,
            _ => throw new UnauthorizedAccessException()) == Handoff.Failed,
            "cancelled or denied UAC never starts a second hardware owner");

        verify(await UpdateGate.PrepareAsync(key) == Handoff.Ready &&
            !EventWaitHandle.TryOpenExisting(key, out _), "prepare-update without an owner exits without touching devices");
        using var owner = new EventWaitHandle(false, EventResetMode.AutoReset, key);
        verify(await UpdateGate.PrepareAsync(key) == Handoff.Legacy && !owner.WaitOne(0),
            "old versions without retirement support are left undisturbed");
        NamedWaitHandleOptions scopeOptions = new() { CurrentSessionOnly = true, CurrentUserOnly = true };
        using (var request = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-retire-v1", scopeOptions, out _))
        using (var veto = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-busy-v1", scopeOptions, out _))
        {
            var legacy = UpdateGate.PrepareAsync(key, 2000);
            if (!request.WaitOne(1000)) throw new Exception("Legacy listener did not receive a request");
            veto.Set();
            verify(await legacy == Handoff.Busy && !owner.WaitOne(0),
                "a v1 listener can still refuse retirement without implementing the notification event");
        }
        using (var busy = UpdateGate.Listen(key, () => Task.FromResult(false)))
        {
            verify(busy != null && UpdateGate.Listen(key, () => Task.FromResult(true)) == null &&
                await UpdateGate.PrepareAsync(key, 2500) == Handoff.Busy && !owner.WaitOne(0),
                "an occupied or unsaved owner vetoes handoff and retains its activation event");
        }
        using (var stuck = UpdateGate.Listen(key, () => Task.FromResult(true)))
        {
            verify(stuck != null && await UpdateGate.PrepareAsync(key, 140) == Handoff.Timeout,
                "a delayed hardware shutdown times out without acquiring a second connection");
        }
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = UpdateGate.Listen(key, async () =>
        {
            started.TrySetResult();
            await release.Task;
            owner.Dispose();
            return true;
        });
        var prepare = UpdateGate.PrepareAsync(key, 4000);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using (var hint = EventWaitHandle.OpenExisting(key + "-changed-v2", scopeOptions))
        {
            hint.Set();
            await Task.Delay(50);
            verify(!prepare.IsCompleted && !owner.WaitOne(0),
                "a stale change notification cannot stand in for actual owner exit");
        }
        verify(!prepare.IsCompleted && await UpdateGate.PrepareAsync(key) == Handoff.Busy,
            "a second switch request cannot overtake a draining owner");
        release.SetResult();
        verify(await prepare == Handoff.Ready && !EventWaitHandle.TryOpenExisting(key, out _),
            "a successor waits until the original owner releases its hardware lease");

        var root = Directory.CreateTempSubdirectory("Luma-switch-");
        var blocked = Path.Combine(root.FullName, "blocked");
        try
        {
            File.WriteAllText(blocked, "in use");
            var store = new SettingsStore(blocked);
            await using var session = new Session(new Preferences { Power = false, Output = OutputKind.Preview },
                store, new Performance());
            verify(!session.SaveForHandoff() && session.SaveProblem != null && File.ReadAllText(blocked) == "in use",
                "a failed configuration save prevents an update without overwriting the original file");
            File.Delete(blocked);
            session.Downloading = true;
            verify(!session.SaveForHandoff() && !Directory.Exists(blocked), "component transfer blocks replacement");
            session.Downloading = false;
            verify(session.SaveForHandoff() && session.SaveProblem == null && !store.Load().Settings.Power,
                "after recovery the same session saves its blackout preference before retiring");
        }
        finally
        {
            File.Delete(Path.Combine(blocked, "settings.json"));
            if (Directory.Exists(blocked)) Directory.Delete(blocked);
            else File.Delete(blocked);
            root.Delete();
        }
    }
}
