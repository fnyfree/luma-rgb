using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// Deliberately exercise stale results at ownership boundaries. Each scenario
// uses its own in-memory transports or uniquely named, disposable test events.
internal static class RaceChecks
{
    private sealed class DelayedLight : IOutputFactory, ILightOutput
    {
        internal readonly TaskCompletionSource Opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<Rgb> Colors = [];
        public IReadOnlyList<LightDevice> Devices { get; } = [new("test", "Mock", "", 1)];
        public bool IsAvailable => true;
        public string Description => "Virtual";
        public string? Conflict(OutputKind kind) => null;
        public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            if (!Opening.TrySetResult()) throw new Exception("Unexpected reconnect");
            await Resume.Task.WaitAsync(token);
            return this;
        }
        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
        {
            Colors.Add(color);
            First.TrySetResult();
            return ValueTask.CompletedTask;
        }
        public void Dispose() => Released.TrySetResult();
    }

    private static async Task ExitDuringLogin(Action<bool, string> check, bool late, bool blackout)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var login = new ManualResetEventSlim();
        var editing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lamp = new DelayedLight();
        var folder = Directory.CreateTempSubdirectory("luma-virtual-rgb-exit-");
        var prefs = new Preferences { Output = OutputKind.Aura, Power = true, OffOnExit = blackout };
        var session = new Session(prefs, new SettingsStore(folder.FullName), lamp, () => TimeSpan.Zero);
        Task? stopped = null, saving = null;
        bool independent;
        try
        {
            session.Start();
            await lamp.Opening.Task.WaitAsync(limit.Token);
            if (!late)
            {
                lamp.Resume.SetResult();
                await lamp.First.Task.WaitAsync(limit.Token);
            }
            saving = session.Login.ReadAsync(LoginMode.Normal, false, _ =>
            {
                editing.TrySetResult();
                login.Wait(limit.Token);
                return new LoginChecks.Fake();
            }, LoginAccess.Budget);
            await editing.Task.WaitAsync(limit.Token);
            stopped = Luma.Windows.App.StopSessionAsync(session, null);
            lamp.Resume.TrySetResult();
            await Task.WhenAny(lamp.Released.Task, saving, Task.Delay(1800, limit.Token));
            independent = lamp.Released.Task.IsCompleted && !saving.IsCompleted && !stopped.IsCompleted;
        }
        finally
        {
            lamp.Resume.TrySetResult();
            login.Set();
            if (stopped != null) await stopped.WaitAsync(limit.Token);
            else await session.DisposeAsync();
            if (saving != null) await saving.WaitAsync(limit.Token);
            folder.Delete(true);
        }
        var lit = session.State.ColorAt(0);
        Rgb[] expected = late ? [Rgb.Black] : blackout ? [lit, Rgb.Black] : [lit];
        check(lit != Rgb.Black && lamp.Colors.SequenceEqual(expected),
            $"RGB exit (late={late}, off={blackout}) delivers only the intended frames during login save");
        check(independent, "RGB retires while the session still awaits the bounded login transaction");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        List<Exception> failures = [];
        async Task Exercise(string name, Func<Task> run)
        {
            try { await run(); }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL  {name}: {e.Message}");
                failures.Add(e);
            }
        }
        await Exercise("Active vendor", () => RoutingChecks.VendorHandoff(check));
        await Exercise("Manual SDK conflict", () => RoutingChecks.ManualHandoff(check));
        await Exercise("Mixed boards", () => { RoutingChecks.MixedBoards(check); return Task.CompletedTask; });
        await Exercise("Chroma hotplug", () => RoutingChecks.ChromaHotplug(check));
        foreach (bool withPad in new[] { false, true })
            await Exercise($"Transient Chroma duplicate (pad={withPad})", () => RoutingChecks.TransientDuplicate(check, withPad));
        foreach (bool sameModel in new[] { false, true })
            await Exercise($"Equal-count Chroma swap (sameModel={sameModel})", () => RoutingChecks.ChromaPathSwap(check, sameModel));
        foreach (bool withPad in new[] { false, true })
            await Exercise($"Missing Chroma duplicate (pad={withPad})", () => RoutingChecks.MissingDuplicate(check, withPad));
        await Exercise("Chroma assignments", () => { ChromaChecks.DuplicateInventory(check); return Task.CompletedTask; });
        await Exercise("SteelSeries assignments", () => { SteelChecks.Assignments(check); return Task.CompletedTask; });
        foreach (bool originalFirst in new[] { true, false })
            await Exercise($"SteelSeries handoff (originalFirst={originalFirst})", () => RoutingChecks.MouseHandoff(check, originalFirst));
        await Exercise("Mixed USB handoff", () => RoutingChecks.MouseHandoff(check, originalFirst: true, withChroma: true));
        await Exercise("HID inventory", () => { RoutingChecks.HidInventory(check); return Task.CompletedTask; });
        foreach (bool survivor in new[] { false, true })
            await Exercise($"Chroma planner scan (survivor={survivor})", () => RoutingChecks.ChromaInventoryFailure(check, survivor));
        await Exercise("Chroma same-path replug", () => RoutingChecks.ChromaReplug(check));
        await Exercise("Static Chroma replug", () => RoutingChecks.StaticReplug(check, new(10, 13, 15)));
        await Exercise("Black Chroma replug", () => RoutingChecks.StaticReplug(check, Luma.Core.Rgb.Black));
        await Exercise("First Chroma handshake", () => RoutingChecks.PartialHandshake(check));
        foreach (var fault in Enum.GetValues<RoutingChecks.PadFault>().Where(f => f != RoutingChecks.PadFault.None))
            foreach (bool pair in new[] { false, true })
                await Exercise($"Chroma all unavailable ({fault}, pair={pair})",
                    () => RoutingChecks.NoChromaSurvivors(check, fault, pair));
        foreach (var fault in new[] { RoutingChecks.PadFault.Busy, RoutingChecks.PadFault.ColorBusy,
                     RoutingChecks.PadFault.OldQuery, RoutingChecks.PadFault.Alternating })
            await Exercise($"Chroma retry limit ({fault})", () => RoutingChecks.HandshakeLimit(check, fault));
        await Exercise("First firmware reply", () => { ChromaChecks.FirmwareReply(check); return Task.CompletedTask; });
        await Exercise("Chroma budget during SDK edits", () =>
            RoutingChecks.HandshakeLimit(check, RoutingChecks.PadFault.Busy, editSdk: true));
        await Exercise("All Chroma endpoints lost during SDK edits", () =>
            RoutingChecks.NoChromaSurvivors(check, RoutingChecks.PadFault.ColorBusy, pair: true, editSdk: true));
        await Exercise("SteelSeries recovery", () => SteelChecks.Recovery(check));
        await Exercise("USB program summary", () => { DiagnosticChecks.UsbPrograms(check); return Task.CompletedTask; });
        foreach (var kind in new[] { OutputKind.Chroma, OutputKind.Mystic, OutputKind.Fusion, OutputKind.Wooting })
            await Exercise($"Blocked {kind} feature", () => FeatureChecks.Switch(check, kind));
        await Exercise("HID feature on exit", () => FeatureChecks.Exit(check));
        foreach (var kind in new[] { OutputKind.Mystic, OutputKind.Wooting })
            await Exercise($"{kind} transfer deadline", () => FeatureChecks.Deadline(check, kind));
        await Exercise("Windows ASUS handoff", () => RoutingChecks.WindowsHandoff(check));
        await Exercise("Participant marker", () => DesktopOwnershipChecks.Participant(check));
        await Exercise("Legacy peer", () => DesktopOwnershipChecks.SameDesktop(check));
        foreach (var point in Enum.GetValues<VirtualRig.SwitchAt>())
            await Exercise($"Handoff while switching ({point})", () => VirtualRig.SwitchDesktop(check, point));
        await Exercise("Foreign startup", () => { LoginChecks.ForeignStartup(check); return Task.CompletedTask; });
        await Exercise("Chroma replies", () => { ChromaChecks.StaleReply(check); return Task.CompletedTask; });
        await Exercise("LCD detach", () => ScreenBusChecks.LateConnect(check));
        foreach (var (dark, sample) in new[] { (false, false), (true, false), (false, true) })
            await Exercise("LCD TRCC takeover", () => ScreenBusChecks.VendorTakeover(check, dark, sample));
        await Exercise("TRCC during disable", () => ScreenBusChecks.DisableTakeover(check));
        await Exercise("TRCC during exit", () => ScreenBusChecks.DisableAndClose(check, true, true, true));
        foreach (var (off, busy) in new[] { (true, false), (false, false), (true, true) })
            await Exercise("Disable and quit", () => ScreenBusChecks.DisableAndClose(check, off, busy));
        await Exercise("LCD quit during login", () => ScreenBusChecks.SessionExit(check, false));
        await Exercise("LCD quit during panel exit", () => ScreenBusChecks.SessionExit(check, true));
        foreach (var (late, off) in new[] { (true, true), (false, true), (false, false) })
            await Exercise($"RGB quit during login (late={late}, off={off})", () => ExitDuringLogin(check, late, off));
        await Exercise("Scheduler timeout", () => LoginChecks.StalledAccess(check));
        foreach (bool panel in new[] { false, true })
            foreach (bool rollback in new[] { false, true })
                await Exercise($"Login exit (panel={panel}, rollback={rollback})",
                    () => LoginChecks.ExitDuringChange(check, panel, rollback));
        await Exercise("Login exit deadline", () => LoginChecks.ExitAtDeadline(check));
        if (failures.Count != 0) throw new AggregateException(failures);
    }
}
