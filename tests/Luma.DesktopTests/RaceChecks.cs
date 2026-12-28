namespace Luma.DesktopTests;

// Deliberately exercise stale results at ownership boundaries. Each scenario
// uses its own in-memory transports or uniquely named, disposable test events.
internal static class RaceChecks
{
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
        await Exercise("Chroma same-path replug", () => RoutingChecks.ChromaReplug(check));
        await Exercise("Static Chroma replug", () => RoutingChecks.StaticReplug(check, new(10, 13, 15)));
        await Exercise("Black Chroma replug", () => RoutingChecks.StaticReplug(check, Luma.Core.Rgb.Black));
        await Exercise("First Chroma handshake", () => RoutingChecks.PartialHandshake(check));
        await Exercise("Chroma retry limit", () => RoutingChecks.HandshakeLimit(check));
        await Exercise("First firmware reply", () => { ChromaChecks.FirmwareReply(check); return Task.CompletedTask; });
        await Exercise("Windows ASUS handoff", () => RoutingChecks.WindowsHandoff(check));
        await Exercise("Participant marker", () => DesktopOwnershipChecks.Participant(check));
        await Exercise("Legacy peer", () => DesktopOwnershipChecks.SameDesktop(check));
        await Exercise("Foreign startup", () => { LoginChecks.ForeignStartup(check); return Task.CompletedTask; });
        await Exercise("Chroma replies", () => { ChromaChecks.StaleReply(check); return Task.CompletedTask; });
        await Exercise("LCD detach", () => ScreenBusChecks.LateConnect(check));
        foreach (var (off, busy) in new[] { (true, false), (false, false), (true, true) })
            await Exercise("Disable and quit", () => ScreenBusChecks.DisableAndClose(check, off, busy));
        await Exercise("LCD quit during login", () => ScreenBusChecks.SessionExit(check, false));
        await Exercise("LCD quit during panel exit", () => ScreenBusChecks.SessionExit(check, true));
        await Exercise("Scheduler timeout", () => LoginChecks.StalledAccess(check));
        foreach (bool panel in new[] { false, true })
            foreach (bool rollback in new[] { false, true })
                await Exercise($"Login exit (panel={panel}, rollback={rollback})",
                    () => LoginChecks.ExitDuringChange(check, panel, rollback));
        await Exercise("Login exit deadline", () => LoginChecks.ExitAtDeadline(check));
        if (failures.Count != 0) throw new AggregateException(failures);
    }
}
