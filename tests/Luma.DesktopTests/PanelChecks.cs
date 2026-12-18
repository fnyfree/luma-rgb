using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class PanelChecks
{
    internal static async Task LocalPipe()
    {
        Guid id = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(6000);
        var ct = deadline.Token;
        using var server = PanelWire.Listen(id);
        var accepting = PanelWire.Accept(server, Environment.ProcessId, ct);
        using var client = await PanelWire.Connect(id, Environment.ProcessId, ct);
        using var host = await accepting;
        var settings = new Preferences { Screen = new() { Enabled = true } };
        var state = Automation.Evaluate(settings, DateTime.Now, TimeSpan.Zero, false);
        var health = new ScreenReport(true, true, "connected", MonitorSample.Example);
        var packet = new PanelPacket(PanelOp.Welcome)
        {
            Position = new(5, 150, 120, 875, 590, false), Settings = settings, State = state,
            Folder = Path.GetTempPath(), Screen = health, Color = new Rgb(252, 11, 127),
            Devices = new(ConnectionState.Ready, "ready", [new("aura-test", "灯带", "", 12, DeviceClass.Strip)])
        };
        // The owner may still have a preview from a retiring window. The initial
        // state must never introduce binary data before the view starts observing.
        var prior = ScreenPreview.Publish(null, 320, new byte[TrccProtocol.PixelBytes]);
        host.Send(packet with { Screen = health with { Preview = prior } });
        var hello = await client.Receive(ct);
        if (hello.Settings?.Validate().Current != settings.Current || hello.Position != packet.Position ||
            hello.Color != packet.Color || hello.State != state || hello.Screen != health ||
            hello.Devices?.Devices.Single().Category != DeviceClass.Strip)
            throw new Exception("Invalid initial view state.");
        var remote = new PanelClient(client, hello);
        var view = new Session(remote, hello);
        if (view.IsPreviewSession || !view.HasScreen || view.DataFolder != packet.Folder)
            throw new Exception("View started with incorrect capabilities.");
        view.Downloading = true;
        host.Send(new(PanelOp.CheckHandoff, 17));
        view.Receive(await client.Receive(ct));
        if (await host.Receive(ct) is not { Op: PanelOp.BusyHandoff, Number: 17 })
            throw new Exception("Panel allowed replacement during a download.");
        view.Downloading = false;
        host.Send(new(PanelOp.CheckHandoff, 18));
        view.Receive(await client.Receive(ct));
        if (await host.Receive(ct) is not { Op: PanelOp.ReadyHandoff, Number: 18 })
            throw new Exception("Idle panel did not release for an update.");
        var failure = LogEvent.Failure(LogArea.PawnIoDownload, new UnauthorizedAccessException("secret username"));
        view.Record(failure);
        var logMessage = await host.Receive(ct);
        if (logMessage.Op != PanelOp.Record || logMessage.Event != failure || logMessage.Text != null)
            throw new Exception("Diagnostic channel must contain only structured codes.");
        var log = new DiagnosticLog();
        log.Add(failure);
        var reading = view.ReadLogAsync();
        var logRequest = await host.Receive(ct);
        if (logRequest.Op != PanelOp.ReadLog || logRequest.Text != null) throw new Exception("Unexpected log request");
        host.Send(new(PanelOp.ReadLog, logRequest.Number, log.Format()));
        view.Receive(await client.Receive(ct));
        if (await reading != log.Format() || log.Format().Contains("secret"))
            throw new Exception("Did not receive the anonymous diagnostic snapshot.");
        var expanded = view.ReadOutputValuesAsync();
        var optIn = await host.Receive(ct);
        if (optIn.Op != PanelOp.ReadOutputValues || optIn.Text != null)
            throw new Exception("Adapter values need an explicit, separate request.");
        try { await view.ReadLogAsync(); throw new Exception("Normal log received expanded values."); }
        catch (TimeoutException) { }
        view.Receive(new(PanelOp.ReadLog, optIn.Number, "stale"));
        if (expanded.IsCompleted) throw new Exception("Incorrect operation matched the request.");
        var displayPort = new HidShape(0xFF06, 1, 37, 513, 9);
        host.Send(new(PanelOp.ReadOutputValues, optIn.Number, "#114488") { DisplayHid = displayPort });
        view.Receive(await client.Receive(ct));
        if (await expanded != "#114488" || view.DisplayHid != displayPort) throw new Exception("Missing opt-in values.");
        var fresh = view.ReadLogAsync();
        var next = await host.Receive(ct);
        view.Receive(new(PanelOp.ReadOutputValues, next.Number, "#114488"));
        if (view.DisplayHid != null) throw new Exception("Opt-in display descriptor leaked into a normal log.");
        view.Receive(new(PanelOp.ReadLog, next.Number, log.Format()));
        if (await fresh != log.Format()) throw new Exception("Late response appeared in a normal log.");
        view.TestHeaders(true);
        if (await host.Receive(ct) is not { Op: PanelOp.HeaderTest, Number: 1, Settings: null })
            throw new Exception("Header test must be a transient command.");
        host.Send(new(PanelOp.Devices) { Devices = packet.Devices, HeaderTest = HeaderPhase.Colors });
        view.Receive(await client.Receive(ct));
        if (view.HeaderTest != HeaderPhase.Colors || !view.CanTestHeaders)
            throw new Exception("Active ARGB identification state lost.");
        view.TestHeaders(false);
        if (await host.Receive(ct) is not { Op: PanelOp.HeaderTest, Number: 0 })
            throw new Exception("Cannot cancel ARGB identification.");
        view.Receive(new(PanelOp.Devices) { Devices = packet.Devices });
        if (view.HeaderTest != HeaderPhase.None) throw new Exception("ARGB identification stuck.");
        view.Receive(new(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Ready, "OpenRGB", [new LightDevice("sdk-test", "Mouse", "SteelSeries", 3,
                DeviceClass.Mouse) { SteelSeriesProduct = 0x1838 }])
        });
        view.RefreshReceiver();
        if (await host.Receive(ct) is not { Op: PanelOp.RefreshReceiver, Text: null, Settings: null })
            throw new Exception("A receiver retry must not transfer a device path or cause a global refresh.");
        view.Receive(new(PanelOp.Devices) { Devices = packet.Devices });
        var board = new LightDevice("sdk-board", "Aura", "ASUS", 3, DeviceClass.Motherboard)
        {
            Headers = [new(1, 1, "header1", 3, 0, 240)]
        };
        var deviceState = new PanelPacket(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Ready, "ready",
                [board, new LightDevice("ram", "ENE DRAM", "", 8, DeviceClass.Memory) { MemoryAddress = 0x73 }])
        };
        host.Send(deviceState);
        view.Receive(await client.Receive(ct));
        if (view.CanTestHeaders || !view.CanConfigureHeaders || view.Report.Devices[1].MemoryAddress != 0x73)
            throw new Exception("Header or DIMM details were lost between tray and panel.");
        view.ConfigureHeaders(board.Id, [new(1, 1, 0, 0)]);
        view.ConfigureHeaders(board.Id, [new(1, 1, 0, 241)]);
        view.ConfigureHeaders(board.Id, [new(1, 1, 0, 120)]);
        if (await host.Receive(ct) is not { Op: PanelOp.ConfigureHeaders, Text: "sdk-board",
            Lengths: [{ Zone: 1, Number: 1, Before: 0, After: 120 }], Settings: null })
            throw new Exception("Only changed, valid header lengths may be sent to the owner.");
        host.Send(deviceState with { ChangingHeaders = true });
        view.Receive(await client.Receive(ct));
        if (view.CanConfigureHeaders || !view.ChangingHeaders) throw new Exception("Concurrent edits enabled.");
        var inactive = board with { LedCount = 0, Detail = "MSI", Headers =
            [new(0, 4, "jaf", 0, 0, 240), new(1, 1, "j1", 0, 0, 240), new(2, 2, "j2", 0, 0, 240), new(3, 3, "j3", 0, 0, 240)] };
        host.Send(new(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Unavailable, "empty", []) { Skipped = [new(inactive, "set length")] }
        });
        view.Receive(await client.Receive(ct));
        if (!view.CanConfigureHeaders || view.CanTestHeaders || view.Report.Devices.Count != 0)
            throw new Exception("A zero-length controller may be configured but cannot be tested.");
        view.ConfigureHeaders(inactive.Id, [new(0, 4, 0, 0), new(1, 1, 0, 36), new(2, 2, 0, 0), new(3, 3, 0, 0)]);
        if (await host.Receive(ct) is not { Op: PanelOp.ConfigureHeaders, Lengths: [_, { After: 36 }, _, _] })
            throw new Exception("Inactive connector edits were lost.");
        view.Receive(deviceState);
        var brightness = view.Settings.Current with { Brightness = 63 };
        view.Edit(brightness);
        var request = await host.Receive(ct);
        if (request is not { Op: PanelOp.Edit, Number: 1, Settings.Current.Brightness: 63 })
            throw new Exception("Missing user edit.");
        view.Receive(packet with { Op = PanelOp.State, Number = 0 });
        if (view.Settings.Current.Brightness != 63) throw new Exception("Late state reverted a pending edit.");
        byte[] frame = new byte[TrccProtocol.PixelBytes];
        var copied = new byte[frame.Length];
        foreach (int width in new[] { 320, 320, 240, 320 })
        {
            Random.Shared.NextBytes(frame);
            var image = ScreenPreview.Publish(null, width, frame);
            host.Send(new(PanelOp.Screen) { Paused = true, Screen = health with { Preview = image, Position = 365 } });
            var screen = await client.Receive(ct);
            view.Receive(screen);
            if (!view.ClipPaused || view.Screen.Preview?.PixelWidth != width || view.Screen.Position != 365)
                throw new Exception("Frame metadata lost");
            view.Screen.Preview.CopyTo(copied);
            if (!frame.AsSpan().SequenceEqual(copied)) throw new Exception("Frame payload changed.");
        }
        view.RestartClip();
        if ((await host.Receive(ct)).Op != PanelOp.RestartClip)
            throw new Exception("Replaying the same clip must clear pause in the owner.");
        var action = remote.StartAsync();
        if (!remote.Busy || (await host.Receive(ct)).Op != PanelOp.StartEngine)
            throw new Exception("Background engine command not delivered.");
        view.Receive(new(PanelOp.EngineDone) { Engine = new(false, false, true, "ready", true) });
        await action.WaitAsync(ct);
        if (!remote.Running || remote.Busy || !remote.PreservingMsi) throw new Exception("Engine status lost.");
        await view.DisposeAsync();
        if ((await host.Receive(ct)).Op != PanelOp.Save) throw new Exception("Expected a final save.");
    }

    // The real PanelHost serving loop over a live pipe, driven together with the real
    // PanelClient session — no hand-made merge calls and no hand-written acknowledgements.
    internal static async Task HostedSync()
    {
        using var deadline = new CancellationTokenSource(15000);
        var ct = deadline.Token;
        Guid id = Guid.NewGuid();
        using var server = PanelWire.Listen(id);
        var accepting = PanelWire.Accept(server, Environment.ProcessId, ct);
        using var client = await PanelWire.Connect(id, Environment.ProcessId, ct);
        using var wire = await accepting;
        var preferences = new Preferences { Output = OutputKind.Preview, Screen = new() { Enabled = true } };
        var area = Directory.CreateTempSubdirectory("luma-hosted-");
        Session? model = null;
        PanelHost? host = null;
        Session? view = null;
        try
        {
            // The owner keeps a real settings folder so the Welcome carries a data folder,
            // while the fake factory guarantees no hardware is ever opened.
            model = new Session(preferences, new SettingsStore(area.FullName), new NoHardware());
            host = new PanelHost(model, () => { }, () => throw new Exception("unexpected exit"), () => { });
            using var setup = new CancellationTokenSource(10000);
            var serving = Task.Run(() => host.Serve(wire, setup));
            try
            {
                var hello = await client.Receive(ct);
                if (hello.Op != PanelOp.Welcome || hello.Settings?.Current != preferences.Current || hello.Version != 1)
                    throw new Exception("Welcome must carry settings and the first state version.");
                var remote = new PanelClient(client, hello);
                view = new Session(remote, hello);
                client.Send(new(PanelOp.Ready));
                static async Task Until(Func<bool> check, CancellationToken token)
                {
                    while (!check()) await Task.Delay(5, token);
                }
                // The owner also streams preview colours and minute ticks; keep consuming
                // packets until the view itself reaches the expected state. If no matching
                // packet is ever sent, the bounded wait fails the check.
                async Task SyncUntil(Func<bool> check)
                {
                    while (!check())
                        view.Receive(await client.Receive(ct).WaitAsync(TimeSpan.FromSeconds(3)));
                }

                // The public export must survive an actual owner/view round trip. It must not
                // expose the endpoint name, real settings folder or UI-provided reason text.
                view.Record(new(LogArea.Skipped, LogState.Skipped, 3, Skipped: 1, Source: OutputKind.OpenRgb,
                    Cause: SkipCause.Rejected, Category: DeviceClass.Graphics));
                var reading = view.ReadLogAsync();
                while (true)
                {
                    var reply = await client.Receive(ct);
                    view.Receive(reply);
                    if (reply.Op == PanelOp.ReadLog) break;
                }
                var content = await reading;
                if (!content.Contains("当前状态") || !content.Contains("事件记录") || !content.Contains("跳过 显卡 × 1")
                    || !content.Contains("代码 3") || content.Contains(area.FullName) || content.Contains(id.ToString("N")))
                    throw new Exception("The owner did not return the sanitized diagnostic snapshot.");

                // 1. The tray turns the lights off and the panel has seen it; asking for lights
                //    on again is a real change against that base and must reach the owner.
                model.Set(preferences with { Power = false });
                await SyncUntil(() => !view.Settings.Power);
                if (remote.Version != 2) throw new Exception("The blackout never reached the view.");
                view.TogglePower();
                await Until(() => model.Settings.Power, ct);
                // The view applies its own edit locally at once, so wait for the owner's
                // confirmation instead: only the relight state makes version 3 arrive.
                await SyncUntil(() => remote.Version == 3);
                if (!view.Settings.Power || !model.Settings.Power)
                    throw new Exception("The panel's deliberate relight was swallowed.");

                // 2. The tray blacks out again while that state is still in flight; a panel edit
                //    built on the older view must not turn the lights back on. Confirm the
                //    relight version first so the next edit rides on an exact base.
                if (remote.Version != 3) throw new Exception("The relight was not confirmed before the next change.");
                model.Set(model.Settings with { Power = false });
                view.Edit(view.Settings.Current with { Brightness = 33 });
                await Until(() => !model.Settings.Power && model.Settings.Current.Brightness == 33, ct);
                await SyncUntil(() => !view.Settings.Power && view.Settings.Current.Brightness == 33);

                // 3. A panel edit that merges into exactly the authoritative settings must still
                //    resync the view. The panel has refused the tray's older acknowledgement
                //    (its own edit is newer), so only the no-op merge's forced push-back can
                //    still deliver the second, unseen tray field.
                if (remote.Version != 5) throw new Exception("The panel did not confirm the merged state.");
                model.Set(model.Settings with
                {
                    IdleMinutes = 22, Current = model.Settings.Current with { Brightness = 77 }
                });
                view.Edit(view.Settings.Current with { Brightness = 77 });
                await Until(() => model.Settings.Current.Brightness == 77 && model.Settings.IdleMinutes == 22, ct);
                await SyncUntil(() => view.Settings.IdleMinutes == 22);
                if (remote.Version != 7 || view.Settings.Current.Brightness != 77)
                    throw new Exception("A no-op merge never resynced the panel view.");

                // 4. An edit built on a confirmation that has been evicted from the snapshot
                //    ring is refused whole: applying the stale view would resurrect fields the
                //    tray has since moved. The authoritative state is pushed back instead.
                for (int i = 0; i < PanelHost.KeptSnapshots + 2; i++)
                    model.Set(model.Settings with { IdleBrightness = 40 + i });
                view.Edit(view.Settings.Current with { Brightness = 11 });
                await Until(() => model.Settings.IdleBrightness == 40 + PanelHost.KeptSnapshots + 1, ct);
                await SyncUntil(() => view.Settings.Current.Brightness == 77 &&
                    view.Settings.IdleBrightness == 40 + PanelHost.KeptSnapshots + 1);
                if (model.Settings.Current.Brightness != 77 ||
                    remote.Version != 7 + PanelHost.KeptSnapshots + 3)
                    throw new Exception("An evicted merge base must refuse the edit and push the tray state back.");
            }
            finally
            {
                client.Send(new(PanelOp.Close));
                await serving.WaitAsync(TimeSpan.FromSeconds(5));
                await host.StopAsync();
            }
        }
        finally
        {
            if (view != null) await view.DisposeAsync();
            if (model != null) await model.DisposeAsync();
            area.Delete(true);
        }
    }

    private sealed class NoHardware : IOutputFactory
    {
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
            throw new IOException("Desktop checks never open hardware.");
        public string? Conflict(OutputKind kind) => null;
    }

    internal static async Task Guard()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "Luma.exe");
        if (PanelHost.CanLaunch(null, true, out _) ||
            PanelHost.CanLaunch("Luma.exe", true, out _) ||
            PanelHost.CanLaunch(Path.Combine(AppContext.BaseDirectory, "Other.exe"), true, out _) ||
            PanelHost.CanLaunch(Path.Combine(Path.GetTempPath(), "Luma.exe"), true, out _) ||
            PanelHost.CanLaunch(executable, true, out _) ||
            !PanelHost.CanLaunch(executable, false, out var pin) || pin != null)
            throw new Exception("A privileged view must be pinned to the running Luma image.");
        // The verdict before every later view is the same one, without a second pin.
        if (!PanelHost.RemainsLaunchable(executable, false) || PanelHost.RemainsLaunchable("Luma.exe", true) ||
            PanelHost.RemainsLaunchable(Path.Combine(Path.GetTempPath(), "Luma.exe"), true))
            throw new Exception("Re-judging the panel location gave a different verdict.");
        using var deadline = new CancellationTokenSource(5000);
        var id = Guid.NewGuid();
        using var listener = PanelWire.Listen(id);
        var accept = PanelWire.Accept(listener, -1, deadline.Token);
        using var impostor = new NamedPipeClientStream(".", PanelWire.Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await impostor.ConnectAsync(deadline.Token);
        try { using var wrong = await accept; throw new Exception("Unexpected client was accepted."); }
        catch (IOException) { }

        var second = Guid.NewGuid();
        using var server = PanelWire.Listen(second);
        var connect = PanelWire.Accept(server, Environment.ProcessId, deadline.Token);
        using var peer = new NamedPipeClientStream(".", PanelWire.Name(second), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await peer.ConnectAsync(deadline.Token);
        using var channel = await connect;
        await peer.WriteAsync(new byte[] { 42, 0, 0, 0, 5, 0, 0, 0 }, deadline.Token);
        try { _ = await channel.Receive(deadline.Token); throw new Exception("Invalid frame width accepted."); }
        catch (InvalidDataException) { }
    }

    // An elevated view loads every assembly beside the image again on each launch. Only a
    // location that a standard user can neither own nor alter may start one; anything else
    // keeps the in-process view.
    internal static void Location()
    {
        const string installer = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        string[] standard = ["S-1-5-21-1-2-3-1001", "WD", "BU", "AU", "S-1-15-2-1"];
        // Security descriptors from SDDL keep generic rights (GA, GW) as the generic bits a
        // stored entry may carry instead of specific rights.
        static DirectorySecurity Folder(string descriptor)
        {
            var raw = new RawSecurityDescriptor(descriptor);
            var binary = new byte[raw.BinaryLength];
            raw.GetBinaryForm(binary, 0);
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorBinaryForm(binary);
            return security;
        }
        string Owned(string owner, params string[] entries) => $"O:{owner}D:{string.Concat(entries)}";
        string Allow(string rights, string sid, string flags = "") => $"(A;{flags};{rights};;;{sid})";
        bool Guarded(FileSystemSecurity entry) =>
            !PanelHost.Alterable(entry, PanelHost.Replaceable) && !PanelHost.Alterable(entry, PanelHost.Writable);
        bool Open(FileSystemSecurity entry) =>
            PanelHost.Alterable(entry, PanelHost.Replaceable) && PanelHost.Alterable(entry, PanelHost.Writable);
        // A denied grant can only restrict. CREATOR OWNER (inherit-only or not) and OWNER RIGHTS
        // apply to the owner alone, who is judged on its own.
        var guarded = Folder(Owned("BA", "(D;;GA;;;WD)", Allow("FA", "SY", "OICI"), Allow("FA", "BA"), Allow("GA", installer),
            Allow("GA", "CO", "OICIIO"), Allow("GA", "S-1-3-4"), Allow("0x1200a9", "BU", "OICI"),
            Allow("0x1200a9", "AU", "OICIIO"), Allow("0x1200a9", "S-1-15-2-1")));
        if (!Guarded(guarded))
            throw new Exception("A folder owned and changed only by administrators, SYSTEM and TrustedInstaller was refused.");
        foreach (string sid in standard)
            // Write (0x100116), Modify (0x1301bf), delete, delete child, write attributes, write DAC, write owner.
            foreach (string rights in new[] { "FW", "0x1301bf", "SD", "FA", "GW", "GA", "WD", "WO", "0x100", "0x40" })
                if (!Open(Folder(Owned("BA", Allow(rights, sid)))))
                    throw new Exception($"A grant of {rights} to {sid} did not refuse the location.");
        // Creating a sibling above the folder changes nothing the view loads. Inside it, a
        // planted library or folder would.
        foreach (string rights in new[] { "0x2", "0x4" })
        {
            var above = Folder(Owned("BA", Allow(rights, "AU")));
            if (PanelHost.Alterable(above, PanelHost.Replaceable) || !PanelHost.Alterable(above, PanelHost.Writable))
                throw new Exception($"Creating an entry ({rights}) must only matter inside the application folder.");
        }
        if (Guarded(Folder(Owned(standard[0], Allow("FA", "SY"), Allow("FA", "BA")))) ||
            Guarded(Folder(Owned("BA", Allow("FA", "CG")))) ||
            !Guarded(Folder(Owned("BA", Allow("GA", standard[0], "OICIIO"), Allow("FA", "CO"), Allow("GA", "S-1-3-4")))))
            throw new Exception("The owner or CREATOR GROUP must decide; an inherit-only or owner-only grant must not.");
        // An entry the rules cannot represent, such as one bound to an object GUID, is not skipped.
        if (Guarded(Folder(Owned("BA", Allow("FA", "SY"), Allow("FA", "BA"), "(OA;;GA;bf967aa8-0de6-11d0-a285-00aa003049e2;;BU)"))))
            throw new Exception("An access entry bound to an object GUID must leave the location unjudged.");

        // Real permissions, read without elevation. The reference location is a protected
        // system folder that every supported Windows has; its walk also covers the ancestors.
        string systemFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Common Files", "System");
        string[] systemFiles =
        [
            Path.Combine(systemFolder, "ado", "msado15.dll"), Path.Combine(systemFolder, "wab32.dll")
        ];
        if (systemFiles.FirstOrDefault(File.Exists) is not { } sample)
            throw new Exception("This machine lacks the reference system folder for the elevated view check.");
        if (PanelHost.Unprotected(sample) != null)
            throw new Exception("A protected system location was refused for the elevated view.");

        // A folder the current account extracted stays in-process: its image, assemblies and
        // runtime belong to a principal that a standard user can hold.
        var area = Directory.CreateTempSubdirectory("luma-location-");
        try
        {
            string folder = area.FullName;
            string image = Path.Combine(folder, "Luma.exe");
            string component = Path.Combine(folder, "Components", "PawnIO_setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(component)!);
            foreach (string file in new[] { image, Path.Combine(folder, "wpfgfx_cor3.dll"), component })
                File.WriteAllBytes(file, [1, 2, 3]);
            if (PanelHost.Unprotected(image) != folder)
                throw new Exception("A user-writable application folder was accepted for the elevated view.");
            // Drive the real walk with a known verdict: one altered dependency deep inside an
            // otherwise clean location must refuse it. The folder and everything in it, the
            // image included, get the wide rule; only the chain above the folder gets the
            // narrow one, up to the root.
            var seen = new List<(string Entry, FileSystemRights Rule)>();
            if (PanelHost.Unprotected(image, (entry, rule) =>
                {
                    seen.Add((entry.FullName, rule));
                    return entry.Name == "PawnIO_setup.exe";
                }) != component || seen.Count != seen.Distinct().Count())
                throw new Exception("The walk for the elevated view skipped or repeated an entry.");
            var inside = seen.Where(e => e.Entry.StartsWith(folder + Path.DirectorySeparatorChar)).Select(e => e.Entry).ToList();
            var above = seen.Where(e => !e.Entry.StartsWith(folder + Path.DirectorySeparatorChar)).ToList();
            if (above.Count < 2 || above[0].Entry != folder || above[0].Rule != PanelHost.Writable ||
                above.Skip(1).Any(e => e.Rule != PanelHost.Replaceable) ||
                new DirectoryInfo(above[^1].Entry).Parent != null ||
                seen.Any(e => e.Entry.StartsWith(folder + Path.DirectorySeparatorChar) && e.Rule != PanelHost.Writable) ||
                !inside.Order().SequenceEqual(new[]
                {
                    component, Path.Combine(folder, "Components"), Path.Combine(folder, "Luma.exe"),
                    Path.Combine(folder, "wpfgfx_cor3.dll")
                }.Order()))
                throw new Exception("The walk for the elevated view judged an entry by the wrong rule.");
            // A walk that has been given up ends at the next entry it would have read.
            using var givenUp = new CancellationTokenSource();
            int read = 0;
            try
            {
                PanelHost.Unprotected(image, (_, _) => { givenUp.Cancel(); read++; return false; }, givenUp.Token);
                throw new Exception("A walk that was given up ran to the end.");
            }
            catch (OperationCanceledException) { }
            if (read != 1) throw new Exception($"A walk that was given up read {read} entries.");
        }
        finally { area.Delete(true); }
    }

    // The tray's first check owns a real file handle, even if Open returns
    // after exit or after the decision to stay in-process.
    internal static async Task Startup()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var pin = File.OpenRead(path);
            using (var startup = new PanelStartup(_ => (true, pin), 3000))
            {
                if (!await startup.WaitAsync() || !pin.CanRead)
                    throw new Exception("Startup did not keep the verified image open.");
            }
            if (pin.CanRead) throw new Exception("The owner did not release its image.");

            foreach (bool exiting in new[] { true, false })
            {
                using var gate = new ManualResetEventSlim();
                var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                var opened = new TaskCompletionSource<FileStream>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var startup = new PanelStartup(token =>
                {
                    entered.SetResult(token);
                    if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    var late = File.OpenRead(path);
                    opened.SetResult(late);
                    return (true, late);
                }, exiting ? 10000 : 1000);
                try
                {
                    var wait = startup.WaitAsync();
                    var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    if (exiting) startup.Dispose();
                    if (await wait.WaitAsync(TimeSpan.FromSeconds(4)) || !token.IsCancellationRequested)
                        throw new Exception("Startup accepted an abandoned image check.");
                    startup.Dispose();
                    gate.Set();
                    using var late = await opened.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    if (!SpinWait.SpinUntil(() => !late.CanRead, TimeSpan.FromSeconds(3)))
                        throw new Exception("A late startup check leaked its image handle.");
                }
                finally { gate.Set(); }
            }
        }
        finally { File.Delete(path); }
    }

    // The location is judged again before every view. A folder or a library that is no
    // longer protected, and permissions that cannot be read at all, keep the view
    // in-process: every verdict after the first starts nothing.
    internal static async Task Launch()
    {
        var area = Directory.CreateTempSubdirectory("luma-launch-");
        var model = new Session(new Preferences { Output = OutputKind.Preview, IdleEnabled = false },
            new SettingsStore(area.FullName), new NoHardware());
        PanelWire? peer = null;
        try
        {
            string folder = area.FullName;
            string image = Path.Combine(folder, "Luma.exe"), library = Path.Combine(folder, "wpfgfx_cor3.dll");
            File.WriteAllBytes(image, [1]);
            File.WriteAllBytes(library, [2]);
            int verdicts = 0, launches = 0, fallbacks = 0;
            string? altered = null;
            bool unreadable = false;
            using var deadline = new CancellationTokenSource(15000);
            var ct = deadline.Token;
            bool Judge(CancellationToken token)
            {
                // The verdict runs under the startup token, so an exit can give it up.
                if (!token.CanBeCanceled) throw new Exception("The location was judged without the startup token.");
                Interlocked.Increment(ref verdicts);
                if (unreadable) throw new InvalidOperationException("The permissions of the location cannot be read.");
                // The real walk over the real tree, with the one entry whose state changed.
                return PanelHost.Unprotected(image, (entry, _) => entry.FullName == altered, token) == null;
            }
            async Task<PanelWire> Start(Guid id, CancellationToken token)
            {
                // Nothing starts before the verdict of this view is in, nor with an ended token.
                if (Volatile.Read(ref verdicts) != Volatile.Read(ref launches) + 1)
                    throw new InvalidOperationException("A view was started before its location was judged.");
                if (token.IsCancellationRequested) throw new IOException("A view was started with an ended token.");
                launches++;
                // A real authenticated pair stands in for the view process.
                var server = PanelWire.Listen(id);
                var accepting = PanelWire.Accept(server, Environment.ProcessId, token);
                peer = await PanelWire.Connect(id, Environment.ProcessId, token);
                return await accepting;
            }
            var host = new PanelHost(model, () => { }, () => throw new Exception("unexpected exit"),
                () => Interlocked.Increment(ref fallbacks), Judge, Start);
            async Task Until(int count)
            {
                var watch = Stopwatch.StartNew();
                while (Volatile.Read(ref fallbacks) < count)
                {
                    if (watch.ElapsedMilliseconds > 5000) throw new Exception($"The view did not settle after verdict {count}.");
                    await Task.Delay(5, ct);
                }
            }

            // 1. Protected: the view starts, is greeted and then lost, like a view process
            //    that went away. The in-process view takes over.
            host.Show(null);
            while (peer == null) await Task.Delay(5, ct);
            if ((await peer.Receive(ct)).Op != PanelOp.Welcome) throw new Exception("The view was not greeted.");
            peer.Send(new(PanelOp.Ready));
            await Task.Delay(50, ct);
            peer.Dispose();
            await Until(1);
            // 2. The folder itself has become alterable. Nothing starts.
            altered = folder;
            host.Show(null);
            await Until(2);
            // 3. One library beside the image has. The same.
            altered = library;
            host.Show(null);
            await Until(3);
            // 4. The permissions can no longer be read. The same.
            altered = null;
            unreadable = true;
            host.Show(null);
            await Until(4);
            // The real launch ends at once for a token that ended before it, before a
            // pipe or a process exists.
            try { await host.Launch(Guid.NewGuid(), new CancellationToken(true)); throw new Exception("An ended token still launched a view."); }
            catch (OperationCanceledException) { }
            await host.StopAsync();
            if (verdicts != 4 || launches != 1 || fallbacks != 4)
                throw new Exception($"{verdicts} verdicts, {launches} launches and {fallbacks} fallbacks.");
        }
        finally
        {
            peer?.Dispose();
            await model.DisposeAsync();
            area.Delete(true);
        }
    }

    // Lights in memory. Every frame sets a signal; black is the color zero.
    private sealed class Lights(AutoResetEvent written) : IOutputFactory, ILightOutput
    {
        private long _color = -1;
        public string? Conflict(OutputKind kind) => null;
        public string Description => "In memory";
        public bool IsAvailable => true;
        public IReadOnlyList<LightDevice> Devices { get; } = [new("verdict", "Simulated strip", "In memory", 30)];
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
            Task.FromResult<ILightOutput>(this);
        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
        {
            Interlocked.Exchange(ref _color, color.R | color.G << 8 | color.B << 16);
            written.Set();
            return ValueTask.CompletedTask;
        }
        // True once a lit frame, or a black one, arrived within the time given.
        internal bool Seen(bool lit, int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < milliseconds)
                if (written.WaitOne(100) && (Interlocked.Read(ref _color) != 0) == lit) return true;
            return false;
        }
        public void Dispose() { }
    }

    // A verdict that does not return must not hold up an exit: the lights go out and the
    // session is released while it is still pending. Once given up it can no longer start
    // a view or choose the fallback. Without an exit, its own budget ends in the
    // in-process view exactly once.
    internal static async Task PendingVerdict()
    {
        foreach (bool exiting in new[] { true, false })
        {
            var area = Directory.CreateTempSubdirectory("luma-verdict-");
            using var gate = new ManualResetEventSlim(false);
            var lights = new Lights(new AutoResetEvent(false));
            var model = new Session(new Preferences
            {
                Current = Scene.Default with { Brightness = 40 }, IdleEnabled = false, OffOnExit = true
            }, new SettingsStore(area.FullName), lights);
            try
            {
                model.Start();
                if (!lights.Seen(lit: true, 5000)) throw new Exception("The lights never came on.");
                int verdicts = 0, returned = 0, launches = 0, fallbacks = 0;
                bool usable = false;
                var host = new PanelHost(model, () => { }, () => throw new Exception("unexpected exit"),
                    () => Interlocked.Increment(ref fallbacks),
                    token =>
                    {
                        // A file system that neither answers nor notices the token.
                        Interlocked.Increment(ref verdicts);
                        gate.Wait();
                        // The owner has let go of the token's source by now. The token
                        // itself must still say so instead of reporting the source gone.
                        usable = token.IsCancellationRequested;
                        try { token.ThrowIfCancellationRequested(); usable = false; }
                        catch (OperationCanceledException) { }
                        catch (ObjectDisposedException) { usable = false; }
                        Interlocked.Increment(ref returned);
                        return true;
                    },
                    (id, token) => { launches++; throw new IOException("A view started after its verdict was given up."); },
                    verdictMilliseconds: 3000);
                using var deadline = new CancellationTokenSource(20000);
                var ct = deadline.Token;
                async Task Until(Func<bool> ready, string what, int budget)
                {
                    var watch = Stopwatch.StartNew();
                    while (!ready())
                    {
                        if (watch.ElapsedMilliseconds > budget) throw new Exception($"{what} (exit {exiting}).");
                        await Task.Delay(5, ct);
                    }
                }

                host.Show(null);
                await Until(() => Volatile.Read(ref verdicts) == 1, "The verdict never began", 3000);
                if (exiting)
                {
                    // Well inside the verdict's own budget, so this is the exit and not a timeout.
                    try { await host.StopAsync().WaitAsync(TimeSpan.FromMilliseconds(1500)); }
                    catch (TimeoutException) { throw new Exception("An exit waited for a verdict that does not return."); }
                    await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                    if (!lights.Seen(lit: false, 1000)) throw new Exception("The exit never sent its final blackout.");
                }
                else
                {
                    // No exit: the verdict's budget ends and falls back, once.
                    await Until(() => Volatile.Read(ref fallbacks) == 1, "The verdict never timed out", 7000);
                    await host.StopAsync();
                    await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                }
                // The abandoned verdict returns now. It must change nothing.
                gate.Set();
                await Until(() => Volatile.Read(ref returned) == 1, "The verdict never returned", 3000);
                await Task.Delay(150, ct);
                if (verdicts != 1 || launches != 0 || fallbacks != (exiting ? 0 : 1))
                    throw new Exception($"{verdicts} verdicts, {launches} launches and {fallbacks} fallbacks " +
                        $"after the verdict returned (exit {exiting}).");
                if (!usable)
                    throw new Exception("The token handed to an abandoned verdict stopped reporting its cancellation.");
            }
            finally
            {
                gate.Set();
                await model.DisposeAsync();
                area.Delete(true);
            }
        }
    }

    // A thread that keeps what is posted to it until a check lets it go, like a UI thread
    // that is busy. What it runs, it runs under its own context again, so whatever that
    // code awaits comes back here too.
    private sealed class HeldThread : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Call, object? State)> _queue = new();
        private readonly object _gate = new();
        internal int Pending { get { lock (_gate) return _queue.Count; } }
        public override void Post(SendOrPostCallback call, object? state) { lock (_gate) _queue.Enqueue((call, state)); }
        internal void Run()
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                while (true)
                {
                    (SendOrPostCallback Call, object? State) work;
                    lock (_gate) { if (!_queue.TryDequeue(out work)) break; }
                    work.Call(work.State);
                }
            }
            finally { SetSynchronizationContext(previous); }
        }
    }

    // A verdict that came back in time is of no use if the thread that acts on it is busy
    // past the verdict's own budget: its token has ended by then and a later deadline
    // does not revive it. Nothing may be started with such a token. The view falls back
    // once, like any other late verdict.
    internal static async Task LateContinuation()
    {
        var area = Directory.CreateTempSubdirectory("luma-late-");
        var model = new Session(new Preferences { Output = OutputKind.Preview, IdleEnabled = false },
            new SettingsStore(area.FullName), new NoHardware());
        var held = new HeldThread();
        var previous = SynchronizationContext.Current;
        try
        {
            using var proceed = new ManualResetEventSlim(false);
            int verdicts = 0, launches = 0, fallbacks = 0;
            var host = new PanelHost(model, () => { }, () => throw new Exception("unexpected exit"),
                () => Interlocked.Increment(ref fallbacks),
                _ => { Interlocked.Increment(ref verdicts); proceed.Wait(); return true; },
                (id, token) => { launches++; throw new IOException("A view was started with an ended token."); },
                verdictMilliseconds: 500);
            SynchronizationContext.SetSynchronizationContext(held);
            host.Show(null);
            SynchronizationContext.SetSynchronizationContext(previous);
            // Up to the verdict: its work is running and its wait is pending.
            held.Run();
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref verdicts) == 0 && watch.ElapsedMilliseconds < 3000) await Task.Delay(5);
            // The verdict returns at once. What follows it has to come back to the held
            // thread, which stays busy until the budget of the verdict has ended.
            proceed.Set();
            while (held.Pending == 0 && watch.ElapsedMilliseconds < 3000) await Task.Delay(5);
            await Task.Delay(700);
            held.Run();
            held.Run();
            if (verdicts != 1 || launches != 0 || fallbacks != 1)
                throw new Exception($"{verdicts} verdicts, {launches} launches and {fallbacks} fallbacks " +
                    "for a verdict that was acted on late.");
            await host.StopAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            await model.DisposeAsync();
            area.Delete(true);
        }
    }
}
