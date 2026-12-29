using System.Diagnostics;
using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class ScreenBusChecks
{
    private sealed class SimulatedBus : IScreenBus, IOutputFactory, IOutputPlanner
    {
        public OutputPlan Plan(Preferences settings, bool refresh) => OutputPlan.Preview;
        public string? Conflict(OutputKind kind) => null;
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
            throw new Exception("The simulated display never opens a light transport");
        internal SimulatedBus(ScreenTransfer? transfer = null) => Transfer = transfer ?? new ScreenTransfer(51, 0, 32);
        internal readonly ScreenTransfer Transfer;
        internal volatile bool Attached = true, Competing, CachedIdle;
        internal int Opens, Active, Writes, BlackWrites, MaxActive, OwnerThread, Refreshes;
        internal volatile bool WrongThread;
        internal volatile bool Black;
        internal int FirstPixel;
        internal byte[][]? Capture;
        internal volatile bool ThermalActive;
        internal int ThermalRequests;
        internal Action? DuringConnect, OnDisplayOrClose, DuringSample;

        public MonitorSample ReadSensors(bool directCpu)
        {
            DuringSample?.Invoke();
            if (directCpu)
            {
                if (Active != 1 || Competing) throw new Exception("CPU sampled without an active screen");
                Interlocked.Increment(ref ThermalRequests);
            }
            ThermalActive = directCpu;
            return default;
        }

        public void ReleaseSensors() => ThermalActive = false;

        public bool Present() => Attached;
        public bool Busy() => !CachedIdle && Competing;
        public bool RefreshBusy()
        {
            Interlocked.Increment(ref Refreshes);
            CachedIdle = false;
            return Competing;
        }
        public IScreenPanel Connect(CancellationToken token)
        {
            if (!Attached || Competing) throw new IOException();
            Opens++;
            DuringConnect?.Invoke();
            MaxActive = Math.Max(MaxActive, Interlocked.Increment(ref Active));
            return new Panel(this);
        }

        private sealed class Panel(SimulatedBus bus) : IScreenPanel
        {
            public byte Model => bus.Transfer.Model;
            public ScreenTransfer? LastTransfer { get; private set; }
            public void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation)
            {
                int thread = Environment.CurrentManagedThreadId;
                int owner = Interlocked.CompareExchange(ref bus.OwnerThread, thread, 0);
                if (Thread.CurrentThread.IsThreadPoolThread || (owner != 0 && owner != thread))
                    bus.WrongThread = true;
                if (!bus.Attached) throw new IOException("Simulated unplug");
                if (frame.Length != TrccProtocol.FrameBytes || frame[4] != 2)
                    throw new InvalidDataException("Unexpected packet");
                bus.Black = frame[20..].IndexOfAnyExcept((byte)0) == -1;
                if (bus.Black) Interlocked.Increment(ref bus.BlackWrites);
                LastTransfer = bus.Transfer;
                Volatile.Write(ref bus.FirstPixel, BitConverter.ToUInt16(frame[TrccProtocol.Header..]));
                if (bus.Capture is { } frames && bus.Writes < frames.Length)
                    frames[bus.Writes] = frame.ToArray();
                Interlocked.Increment(ref bus.Writes);
                bus.OnDisplayOrClose?.Invoke();
            }
            public void Dispose()
            {
                Interlocked.Decrement(ref bus.Active);
                bus.OnDisplayOrClose?.Invoke();
            }
        }
    }

    internal static async Task DisableAndClose(Action<bool, string> check, bool blackout, bool busy, bool cached = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var release = new ManualResetEventSlim();
        var encoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = new SimulatedBus { OnDisplayOrClose = () => lit.TrySetResult() };
        await using var worker = new ScreenRuntime(_ => { }, bus, () =>
        {
            encoded.TrySetResult();
            release.Wait(limit.Token);
        });
        var options = new ScreenSettings { Enabled = true, Brightness = 85, Face = ScreenFace.Clock };
        var request = new ScreenRequest(options, "", true, true, false, false, 0, 0, 1);
        Task stop;
        int before;
        try
        {
            worker.Update(request);
            await lit.Task.WaitAsync(limit.Token);
            worker.Update(request with { Options = options with { Enabled = false } });
            await encoded.Task.WaitAsync(limit.Token);
            before = bus.Writes;
            if (before == 0 || bus.BlackWrites != 0) throw new Exception("Missing lit frame before disable");
            bus.CachedIdle = cached;
            bus.Competing = busy;
            stop = worker.CloseAsync(blackout).AsTask();
        }
        finally { release.Set(); }
        await stop.WaitAsync(limit.Token);
        int expected = blackout && !busy ? 1 : 0;
        check(bus.Opens == 1 && bus.Active == 0 && bus.BlackWrites == expected && bus.Writes == before + expected,
            $"disable during encoding hands the panel to exit (blackout={blackout}, busy={busy}, cached={cached}, black frames={expected})");
    }

    internal static async Task VendorTakeover(Action<bool, string> check, bool dark, bool duringSample)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = new SimulatedBus { OnDisplayOrClose = () => first.TrySetResult() };
        void Takeover()
        {
            bus.CachedIdle = true;
            bus.Competing = true;
        }
        if (duringSample) bus.DuringSample = Takeover;
        else bus.DuringConnect = Takeover;
        await using var worker = new ScreenRuntime(_ => { }, bus);
        var options = new ScreenSettings { Enabled = true, Brightness = dark ? 0 : 85,
            Face = duringSample ? ScreenFace.Monitor : ScreenFace.Clock };
        var request = new ScreenRequest(options, "", true, true, false, false, 0, 0, 1);
        worker.Update(request);
        await first.Task.WaitAsync(limit.Token);
        check(bus.Opens == 1 && bus.Active == 0 && !bus.CachedIdle && bus.Writes == 0 && worker.Frames == 0,
            $"TRCC launch before first frame suppresses the write (dark={dark}, sensor wait={duringSample})");
        bus.DuringConnect = bus.DuringSample = null;
        bus.Competing = false;
        worker.Update(request with { Generation = 2 });
        while (Volatile.Read(ref bus.Writes) == 0) await Task.Delay(5, limit.Token);
        check(bus.Opens == 2 && bus.MaxActive == 1 && bus.Black == dark,
            "refresh after TRCC exit reconnects once and restores the current display target");
    }

    internal static async Task DisableTakeover(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var bus = new SimulatedBus();
        await using var worker = new ScreenRuntime(_ => { }, bus, () =>
        {
            bus.CachedIdle = true;
            bus.Competing = true;
        });
        var options = new ScreenSettings { Enabled = true, Brightness = 85, Face = ScreenFace.Clock };
        var request = new ScreenRequest(options, "", true, true, false, false, 0, 0, 1);
        worker.Update(request);
        while (Volatile.Read(ref bus.Writes) == 0) await Task.Delay(5, limit.Token);
        worker.Update(request with { Options = options with { Enabled = false } });
        while (Volatile.Read(ref bus.Active) != 0) await Task.Delay(5, limit.Token);
        check(bus.Competing && !bus.CachedIdle && bus.BlackWrites == 0 && bus.Opens == 1,
            "TRCC launch while encoding disable invalidates the cached idle snapshot");
    }

    internal static async Task SessionExit(Action<bool, string> check, bool panel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var connect = new ManualResetEventSlim();
        using var login = new ManualResetEventSlim();
        var panelExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = new SimulatedBus
        {
            DuringConnect = () => { entered.TrySetResult(); connect.Wait(limit.Token); },
            OnDisplayOrClose = () => observed.TrySetResult()
        };
        var folder = Directory.CreateTempSubdirectory("luma-virtual-exit-");
        var prefs = new Preferences
        {
            Power = true, OffOnExit = false, Output = OutputKind.Auto,
            Screen = new() { Enabled = true, Face = ScreenFace.Clock, Brightness = panel ? 82 : 0 }
        };
        var session = new Session(prefs, new SettingsStore(folder.FullName), bus, () => TimeSpan.Zero);
        Task? stopped = null, saving = null;
        bool idle;
        try
        {
            session.Start();
            await entered.Task.WaitAsync(limit.Token);
            if (!panel)
                saving = session.Login.ReadAsync(LoginMode.Normal, false, _ =>
                {
                    login.Wait(limit.Token);
                    return new LoginChecks.Fake();
                }, TimeSpan.FromSeconds(4));
            stopped = Luma.Windows.App.StopSessionAsync(session, panel ? () => panelExit.Task : null);
            connect.Set();
            await observed.Task.WaitAsync(limit.Token);
            idle = !stopped.IsCompleted && Volatile.Read(ref bus.Writes) == 0;
        }
        finally
        {
            connect.Set();
            login.Set();
            panelExit.TrySetResult();
            if (stopped != null) await stopped.WaitAsync(limit.Token);
            else await session.DisposeAsync();
            if (saving != null) await saving.WaitAsync(limit.Token);
            folder.Delete(true);
        }
        check(idle && bus.Opens == 1 && bus.Active == 0 && bus.Writes == 0 && session.ScreenFrames == 0,
            panel ? "no delayed clock frame while waiting for the detached panel to exit"
                  : "no delayed black frame while waiting for an inline login change");
    }

    internal static async Task LateConnect(Action<bool, string> check)
    {
        foreach (bool closing in new[] { false, true })
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var usb = new SimulatedBus
            {
                DuringConnect = () =>
                {
                    entered.TrySetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(6))) throw new TimeoutException();
                }
            };
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var worker = new ScreenRuntime(r =>
            {
                if (!r.Connected && r.Diagnostic?.State == LogState.Preview) paused.TrySetResult();
            }, usb);
            var options = new ScreenSettings { Enabled = true, FollowPower = true,
                Brightness = closing ? 0 : 80, Face = ScreenFace.Clock };
            var request = new ScreenRequest(options, "", true, closing, false, false, 0, 0, 1);
            worker.Update(request);
            Task stopped;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                if (closing) stopped = worker.CloseAsync(false).AsTask();
                else
                {
                    worker.Update(request with { AllowOutput = false });
                    stopped = paused.Task;
                }
            }
            finally { release.Set(); }
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
            check(usb.Opens == 1 && usb.Active == 0 && usb.Writes == 0 && worker.Frames == 0,
                closing ? "close without blackout discards a delayed zero-brightness connection" :
                    "desktop detach before connect returns suppresses the stale hidden blackout");
            if (closing) continue;
            worker.Update(request);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (Volatile.Read(ref usb.Writes) == 0) await Task.Delay(10, deadline.Token);
            check(usb.Black && usb.Opens == 2 && usb.MaxActive == 1, "return to the console still sends the required black frame");
        }
    }

    public static async Task Exercise()
    {
        await ReplayChecks();
        var clockFrames = new byte[3][];
        var usb = new SimulatedBus { Capture = clockFrames };
        // Advance wall time only after a simulated transfer. USB deadlines still use Stopwatch.
        var nextMinute = new DateTime(2026, 1, 1, 12, 35, 0);
        DateTime Clock() => usb.Writes switch
        {
            0 => nextMinute.AddMilliseconds(-250),
            1 => nextMinute,
            _ => nextMinute.AddSeconds(1)
        };
        ScreenReport report = ScreenReport.Initial;
        ScreenReport Read() => Volatile.Read(ref report);
        await using var worker = new ScreenRuntime(r => Volatile.Write(ref report, r), usb, localNow: Clock);
        async Task Until(string what, Func<bool> ready, int budget = 3000)
        {
            long start = Stopwatch.GetTimestamp();
            while (!ready())
            {
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > budget)
                    throw new Exception($"{what} timed out. {Read().Message}");
                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Clock };
        var request = new ScreenRequest(options, "", false, true, true, false, 0, 0, 1);
        worker.Update(request with { Options = options with { Face = ScreenFace.Monitor, DirectCpu = true } });
        await Until("no direct CPU without output", () => !Read().Connected && Read().Preview != null);
        if (usb.ThermalRequests != 0 || usb.ThermalActive) throw new Exception("Preview used direct CPU");
        var monitorPreview = Read().Preview;
        int monitorRenders = worker.Renders;
        worker.Update(request);
        await Until("clock preview", () => Read().Preview is { PixelWidth: 320, PixelHeight: 240 } preview &&
            !ReferenceEquals(preview, monitorPreview));
        if (worker.Renders != monitorRenders + 1) throw new Exception("Expected one new clock preview");
        if (usb.Opens != 0 || usb.Writes != 0 || Read().Connected) throw new Exception("Preview used USB");

        request = request with { AllowOutput = true, Observe = false };
        worker.Update(request);
        await Until("live clock", () => Read().Connected && Read().Preview == null &&
            Volatile.Read(ref usb.Writes) >= clockFrames.Length);
        if (Read().Diagnostic is not { Area: LogArea.Display, State: LogState.Written })
            throw new Exception("Missing display transfer status");
        if (Read().LastTransfer != new ScreenTransfer(51, 0, 32))
            throw new Exception("Missing successful screen transport values");
        if (usb.Black || worker.Renders != monitorRenders + 2 ||
            clockFrames[0].AsSpan().SequenceEqual(clockFrames[1]) ||
            !clockFrames[1].AsSpan().SequenceEqual(clockFrames[2]))
            throw new Exception("Clock must redraw exactly once at 12:35 and reuse the new frame at 12:35:01");
        Console.WriteLine("PASS clock preview replaces the monitor, redraws once across a minute and reuses the new packet");
        worker.Update(request with { LightsOn = false });
        await Until("follow black", () => usb.Black && Read().Diagnostic?.State == LogState.Dark);
        int darkRenders = worker.Renders;
        int darkFrames = usb.Writes;
        int repeats = worker.RepeatedFrames;
        await Until("black keep-alive", () => usb.Writes >= darkFrames + 2 && worker.RepeatedFrames >= repeats + 2);
        if (usb.Refreshes != 1) throw new Exception("Steady frames must not force extra process scans");
        if (worker.RepeatedFrames > worker.Frames - 3) throw new Exception("New clock or blackout counted as repeat");
        if (!usb.Black || worker.Renders != darkRenders) throw new Exception("Hidden black display rendered pixels");
        // Each Observe transition is confirmed by its published preview. The
        // live panel must stay black, even though the editor needs the clock.
        var dark = request with { LightsOn = false };
        var start = Stopwatch.GetTimestamp();
        int beforeEdits = usb.Writes;
        for (int i = 0; i < 3; i++)
        {
            worker.Update(dark with { Observe = true });
            await Until("dark preview", () => Read().Preview != null);
            worker.Update(dark);
            await Until("hidden again", () => Read().Preview == null);
        }
        // Allow one frame already due on entry and any subsequent deadlines.
        if (!usb.Black || usb.Writes - beforeEdits > 1 + Stopwatch.GetElapsedTime(start).TotalMilliseconds / 500)
            throw new Exception("Editing a dark screen sent extra USB frames.");
        worker.Update(request with { LightsOn = false, Options = options with { FollowPower = false } });
        await Until("independent", () => !usb.Black);
        usb.Competing = true;
        await Until("yield", () => usb.Active == 0 && Read().Message.Contains("TRCC"));
        if (Read().LastTransfer != null) throw new Exception("Stale screen transport after release");
        if (Read().Diagnostic?.State != LogState.Trcc) throw new Exception("TRCC handover not recorded");
        int writes = usb.Writes;
        worker.Update(request);
        await Task.Delay(100).ConfigureAwait(false);
        if (writes != usb.Writes || usb.Active != 0) throw new Exception("Writing during a conflict");
        usb.Competing = false;
        await Until("automatic resume", () => Read().Connected && usb.Active == 1, 4000);
        usb.Attached = false;
        await Until("unplug", () => !Read().Connected && usb.Active == 0);
        if (Read().Diagnostic is not { Area: LogArea.ScreenWrite, State: LogState.Error })
            throw new Exception("A failed transfer was mistaken for a discovery failure");
        usb.Attached = true;
        await Until("automatic reconnect", () => Read().Connected && usb.Active == 1, 6500);

        worker.Update(request with { Options = options with { Enabled = false } });
        await Until("disable", () => !Read().Connected && usb.Active == 0);
        if (!usb.Black) throw new Exception("Disable failed to clear the screen");
        worker.Update(request);
        await Until("enable", () => Read().Connected && !usb.Black);
        var monitor = request with { Options = options with
            { Face = ScreenFace.Monitor, UpdateSeconds = 10, DirectCpu = true } };
        worker.Update(monitor);
        await Until("direct CPU opt-in", () => usb.ThermalActive);
        worker.Update(monitor with { Options = monitor.Options with { DirectCpu = false } });
        await Until("direct CPU opt-out", () => !usb.ThermalActive);
        worker.Update(monitor);
        await Until("resume sensors", () => usb.ThermalActive);
        worker.Update(monitor with { LightsOn = false, Observe = true });
        await Until("no direct CPU in dark preview", () => !usb.ThermalActive && Read().Preview != null && usb.Black);
        int requests = usb.ThermalRequests;
        worker.Update(request);
        await Until("clock does not sample CPU", () => Read().Connected && !usb.Black && !usb.ThermalActive);
        if (usb.ThermalRequests != requests) throw new Exception("CPU access outside selected mode");
        // A valid timeline can contain a frame rejected during compositing,
        // after the reusable pixel surface was cleared. Returning to the previous
        // face must redraw it rather than send those partially modified pixels.
        var folder = Directory.CreateTempSubdirectory("LumaInvalidPlayback");
        try
        {
            using var image = new System.Drawing.Bitmap(481, 240);
            using var png = new MemoryStream();
            image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            var file = Path.Combine(folder.FullName, "screen.lmc");
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("LUMALCD\u0001"u8);
                writer.Write(1);
                writer.Write(100);
                writer.Write(1);
                writer.Write(0);
                writer.Write((int)png.Length);
                writer.Write(png.ToArray());
            }
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            int before = worker.Renders;
            worker.Update(request with { Folder = folder.FullName,
                Options = options with { Face = ScreenFace.Motion, ClipHash = hash } });
            await Until("invalid motion frame", () => !Read().Connected && Read().Message.Contains("过大"));
            if (Read().Diagnostic is not { Area: LogArea.ScreenMedia, State: LogState.CheckFailed })
                throw new Exception("Bad media was mistaken for a USB failure");
            worker.Update(request);
            await Until("redraw after failed motion", () => Read().Connected && !usb.Black && worker.Renders > before);
        }
        finally { folder.Delete(true); }
        await worker.CloseAsync(true);
        if (!usb.Black || usb.Active != 0 || usb.MaxActive != 1 || usb.Opens != 5)
            throw new Exception("Unexpected owner lifetime or final packet");
        if (usb.WrongThread || usb.OwnerThread == 0)
            throw new Exception("LCD writes moved across workers during a reconnect or shutdown");
    }

    // A hidden blackout is woken by every differing request. The first frame goes out at
    // once; an unchanged one must then keep the deadline of its own keep-alive interval,
    // 500 ms when grouped and 250 ms on every other path, instead of being resent on
    // each of those wakes.
    public static async Task HiddenBlackout()
    {
        foreach (var path in new[] { new ScreenTransfer(51, 0, 32), new ScreenTransfer(51, 0, 1), new ScreenTransfer(58, 0, 1) })
        {
            var usb = new SimulatedBus(path);
            ScreenReport report = ScreenReport.Initial;
            await using var worker = new ScreenRuntime(r => Volatile.Write(ref report, r), usb);
            var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Clock, Brightness = 0, FollowPower = true };
            var request = new ScreenRequest(options, "", true, true, false, false, 0, 0, 1);
            worker.Update(request);
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref usb.Writes) < 1 || !Volatile.Read(ref report).Connected)
            {
                if (watch.ElapsedMilliseconds > 3000) throw new Exception("The blackout never reached the screen.");
                await Task.Delay(10).ConfigureAwait(false);
            }
            int first = Volatile.Read(ref usb.Writes);
            bool lights = true;
            // About twenty early wakes inside two keep-alive intervals.
            while (watch.ElapsedMilliseconds < 1300)
            {
                lights = !lights;
                worker.Update(request with { LightsOn = lights });
                await Task.Delay(60).ConfigureAwait(false);
            }
            int resends = Volatile.Read(ref usb.Writes) - first;
            ScreenReport Read() => Volatile.Read(ref report);
            // The 1.3 s hold has room for two 500 ms intervals or five 250 ms ones.
            int most = 1300 / ScreenRefresh.StaticInterval(path) + 1;
            if (resends < 1 || resends > most || !usb.Black || Read().Diagnostic?.State != LogState.Dark ||
                Read().LastTransfer != path)
                throw new Exception($"{resends} blackout resends for unchanged power toggles on " +
                    $"PM {path.Model} in groups of {path.GroupSize}.");
            await worker.CloseAsync(true);
        }
    }

    // A controller wedged inside its driver must not hang the shutdown: the closing wait
    // is bounded and leaves the stuck worker to process teardown. No real USB involved.
    public static async Task WedgedExit()
    {
        using var gate = new ManualResetEventSlim(false);
        int entered = 0;
        var wedged = new WedgedBus(() => Interlocked.Increment(ref entered), gate);
        try
        {
            var closing = default(ScreenReport);
            await using var worker = new ScreenRuntime(r => Volatile.Write(ref closing, r), wedged);
            var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Clock };
            worker.Update(new ScreenRequest(options, "", true, true, false, false, 0, 0, 1));
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref entered) == 0)
            {
                if (watch.ElapsedMilliseconds > 3000) throw new Exception("The wedged panel never received a frame.");
                await Task.Delay(15).ConfigureAwait(false);
            }
            watch.Restart();
            // The outer bound turns a regression into a failure instead of a hung suite.
            await worker.CloseAsync(true).AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (watch.ElapsedMilliseconds > 8000)
                throw new Exception($"Closing waited {watch.ElapsedMilliseconds} ms on a wedged LCD transfer.");
        }
        finally
        {
            // Always let the deliberately wedged worker unwind so the pool thread returns.
            gate.Set();
        }
    }

    private static async Task ReplayChecks()
    {
        var folder = Directory.CreateTempSubdirectory("LumaReplay");
        try
        {
            ClipInfo info;
            using (var file = new FileStream(Path.Combine(folder.FullName, "screen.lmc"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = new ScreenClip.ClipWriter(file, true, null, default);
                using var frame = new System.Drawing.Bitmap(320, 240);
                using var pen = System.Drawing.Graphics.FromImage(frame);
                pen.Clear(System.Drawing.Color.Red);
                writer.Add(frame, 0);
                pen.Clear(System.Drawing.Color.Lime);
                writer.Add(frame, 10000);
                info = writer.Finish(20000);
            }
            var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Motion,
                Brightness = 100, ClipHash = info.Hash };
            const int cap = ScreenRuntime.LoopPackets.Limit;
            if (cap * TrccProtocol.FrameBytes > 4 * 1024 * 1024 ||
                !ScreenRuntime.LoopPackets.Eligible(options, cap) ||
                ScreenRuntime.LoopPackets.Eligible(options, cap + 1) ||
                ScreenRuntime.LoopPackets.Eligible(options with { Loop = false }, 2) ||
                ScreenRuntime.LoopPackets.Eligible(options with { Overlay = true }, 2))
                throw new Exception("Loop memory limit or eligibility mismatch");

            var bus = new SimulatedBus();
            ScreenReport report = ScreenReport.Initial;
            await using var worker = new ScreenRuntime(value => Volatile.Write(ref report, value), bus);
            var request = new ScreenRequest(options, folder.FullName, true, true, false, false, 0, 0, 1);
            async Task WaitFor(ScreenRequest next, Func<bool> condition)
            {
                int before = Volatile.Read(ref bus.Writes);
                request = next with { SeekVersion = request.SeekVersion + 1 };
                worker.Update(request);
                using var timeout = new CancellationTokenSource(3000);
                while (Volatile.Read(ref bus.Writes) <= before || !condition())
                    await Task.Delay(10, timeout.Token);
            }
            await WaitFor(request, () => !bus.Black && Volatile.Read(ref report).Connected);
            int first = Volatile.Read(ref bus.FirstPixel);
            await WaitFor(request with { Seek = 10000 }, () => Volatile.Read(ref bus.FirstPixel) != first);
            int second = Volatile.Read(ref bus.FirstPixel);
            await WaitFor(request with { Seek = 0 }, () => Volatile.Read(ref bus.FirstPixel) == first);
            if (worker.Renders != 2 || worker.CanvasBytes != 0 || Volatile.Read(ref report).Preview != null)
                throw new Exception("A replay decoded twice or leaked a preview");
            await WaitFor(request with { Observe = true, Paused = true, Seek = 10000 },
                () => Volatile.Read(ref bus.FirstPixel) == second && Volatile.Read(ref report).Preview != null);
            await WaitFor(request with { Observe = false, Paused = false, Options = options with { Brightness = 33 } },
                () => Volatile.Read(ref bus.FirstPixel) != second && !bus.Black);
            await WaitFor(request with { LightsOn = false }, () => bus.Black);
            await WaitFor(request with { LightsOn = true, Options = options, Seek = 0 },
                () => !bus.Black && Volatile.Read(ref bus.FirstPixel) == first);
            if (worker.Transfers?.Timing() == null) throw new Exception("Missing screen transfer sample");
            Console.WriteLine("PASS bounded LCD loop packets survive seek, preview, brightness and blackout");

            var path = Path.Combine(folder.FullName, "still.png");
            using (var photo = new System.Drawing.Bitmap(320, 240))
            {
                using (var graphics = System.Drawing.Graphics.FromImage(photo))
                    graphics.Clear(System.Drawing.Color.CornflowerBlue);
                photo.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            var picture = new ScreenSettings { Face = ScreenFace.Picture, Enabled = true,
                ImageHash = ScreenRenderer.Import(path, folder.FullName), Brightness = 95 };
            await WaitFor(request with { Options = picture }, () =>
                Volatile.Read(ref bus.FirstPixel) != first && !bus.Black && worker.CanvasBytes == 0);
            int photoPixel = Volatile.Read(ref bus.FirstPixel), draws = worker.Renders;
            await WaitFor(request, () => Volatile.Read(ref bus.FirstPixel) == photoPixel);
            if (worker.Renders != draws || worker.CanvasBytes != 0) throw new Exception("Still image redrawn during idle");
            await WaitFor(request with { Options = picture with { Brightness = 25 } }, () =>
                !bus.Black && Volatile.Read(ref bus.FirstPixel) != photoPixel && worker.CanvasBytes == 0);
            await WaitFor(request with { Observe = true }, () =>
                Volatile.Read(ref report).Preview != null && worker.CanvasBytes == TrccProtocol.PixelBytes);
            await WaitFor(request with { Observe = false }, () =>
                Volatile.Read(ref report).Preview == null && worker.CanvasBytes == 0);
            await WaitFor(request with { LightsOn = false }, () => bus.Black && worker.CanvasBytes == 0);
            await WaitFor(request with { LightsOn = true, Options = picture }, () =>
                Volatile.Read(ref bus.FirstPixel) == photoPixel && worker.CanvasBytes == 0);
            Console.WriteLine("PASS hidden still releases canvas, retains the packet and restores full preview and brightness");
        }
        finally { folder.Delete(true); }
    }

    private sealed class WedgedBus(Action enter, ManualResetEventSlim gate) : IScreenBus
    {
        public bool Present() => true;
        public bool Busy() => false;
        public IScreenPanel Connect(CancellationToken token) => new Panel(enter, gate);

        private sealed class Panel(Action enter, ManualResetEventSlim gate) : IScreenPanel
        {
            public byte Model => 51;
            // Deliberately ignores the cancellation, like a driver stuck in kernel space.
            public void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation)
            {
                enter();
                gate.Wait();
            }
            public void Dispose() { }
        }
    }
}
