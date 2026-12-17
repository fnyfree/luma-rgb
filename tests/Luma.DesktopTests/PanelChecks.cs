using System.IO;
using System.IO.Pipes;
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
}
