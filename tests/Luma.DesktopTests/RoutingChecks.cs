using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using static Luma.Core.OutputKind;

namespace Luma.DesktopTests;

// Exercise the real router and output pumps, without inventory, SDK, USB or driver calls.
internal static class RoutingChecks
{
    private sealed class Clock : TimeProvider
    {
        internal int Tick;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Volatile.Read(ref Tick));
    }

    internal enum PadFault { None, Missing, Busy, Corrupt, Unsupported, ColorBusy, OldQuery, Alternating, PathGap, ScanFailed }

    private sealed class Rig : IOutputFactory, IOutputPlanner
    {
        private readonly object _sync = new();
        private readonly Dictionary<OutputKind, Rgb?> _lights = [];
        private readonly Dictionary<OutputKind, int> _opens = [];
        internal int Plans, Forced, Activated;
        internal int ChromaWrites, Writes;
        internal volatile bool ReserveChroma, SdkRunning, AsusService, AsusIdle;
        internal volatile string[]? InventoryPaths, HandshakePaths;
        internal volatile ChromaChecks.Port? Pad, Keyboard;
        internal volatile SteelChecks.Port? Mouse;
        internal int MouseDescriptors;
        internal PadFault InitialPadFailure;
        internal bool FailEveryModel;
        internal int PadAttempts, FailAttempts;
        internal int Checked;
        internal UsbOwner Filter { get { lock (_sync) return _filter; } }
        private readonly LightingPort.HidInventory _hid = new();
        internal volatile bool FailInventory, FullInventory = true;
        internal bool Overlap;
        private UsbOwner _filter;

        public string? Conflict(OutputKind kind) => null;
        public bool WaitForInventory(OutputKind kind, OutputStage stage, Exception error) =>
            _hid.Chroma.WaitForInventory(kind, stage, error);
        public void ResetRetries() => _hid.Chroma.ResetRetries();

        public OutputPlan Plan(Preferences s, bool refresh)
        {
            Interlocked.Increment(ref Plans);
            if (refresh) Interlocked.Increment(ref Forced);
            const string board = "MPG B850 EDGE TI WIFI (MS-7E62)";
            var state = new OutputFactory.EnvironmentState(false, SdkRunning, AsusService, false, AsusIdle)
            {
                OtherUsb = ReserveChroma ? UsbOwner.Chroma : UsbOwner.None
            };
            if (s.Output != Auto) return OutputFactory.Manual(state, s.Output, s.PreserveMsiBoard == true);
            var paths = InventoryPaths;
            if (paths != null)
                _hid.Refresh(s, board, FullInventory, () => FailInventory
                    ? throw new System.IO.IOException("HID list changed during enumeration") : paths);
            return OutputFactory.Automatic(state, !s.MysticEnabled, true, true, memory: s.DirectMemory != false,
                steel: paths != null ? _hid.Steel : s.DirectSteelSeries,
                extensions: paths != null ? _hid.Extensions : LightingPort.Requested(s, board), wled: s.WledAddress != null)
                with { ChromaRevision = _hid.Chroma.Revision };
        }

        public void Activate(OutputPlan plan)
        {
            lock (_sync)
            {
                var changing = plan.LampOwners ^ _filter;
                if (changing != UsbOwner.None && _lights.ContainsKey(OutputKind.Windows) ||
                    (changing & (UsbOwner.Steel | UsbOwner.SteelExtra)) != 0 && _lights.ContainsKey(SteelSeries))
                    Overlap = true;
                _filter = plan.LampOwners;
                Interlocked.Increment(ref Activated);
            }
        }

        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation)
        {
            var kind = settings.Output;
            lock (_sync)
            {
                if (!_lights.TryAdd(kind, null)) Overlap = true;
                _opens[kind] = _opens.GetValueOrDefault(kind) + 1;
            }
            try
            {
                ILightOutput? output = null;
                var paths = HandshakePaths ?? InventoryPaths;
                if (kind == Chroma && paths != null)
                {
                    if (Opens(Chroma) <= FailAttempts)
                    {
                        if (InitialPadFailure == PadFault.ScanFailed) throw new System.IO.IOException("Mock scan");
                        if (InitialPadFailure == PadFault.PathGap) paths = [];
                    }
                    output = ChromaChecks.Connect(paths, Open, _hid.Chroma);
                }
                else if (kind == SteelSeries && paths != null)
                {
                    var shape = new HidShape(0xFFC0, 1, 65, 65);
                    var (path, id) = SteelOutput.SelectInterface(settings, Filter, paths,
                        _ => { MouseDescriptors++; return shape; }, cancellation);
                    if (!LampOutput.Claimed(path, Filter)) Overlap = true;
                    output = new SteelOutput(id, shape, Mouse = new());
                }
                return Task.FromResult<ILightOutput>(new Port(this, kind, output));
            }
            catch { lock (_sync) _lights.Remove(kind); throw; }
        }

        private ChromaChecks.Port Open(ushort id)
        {
            if (id == 0x0241 && !FailEveryModel) return Keyboard = new(id);
            if (id != 0x0C04 && !FailEveryModel) return new(id);
            int attempt = id == 0x0C04 ? ++PadAttempts : Opens(Chroma);
            var fault = attempt <= FailAttempts ? InitialPadFailure : PadFault.None;
            if (fault == PadFault.Alternating) fault = attempt % 2 == 0 ? PadFault.ColorBusy : PadFault.Busy;
            if (fault == PadFault.Missing) throw new System.IO.IOException("Simulated device not started");
            var pad = new ChromaChecks.Port(id)
            {
                ForeverBusy = fault == PadFault.Busy, WrongCrc = fault == PadFault.Corrupt,
                ColorBusy = fault == PadFault.ColorBusy, StaleQuery = fault == PadFault.OldQuery
            };
            if (fault == PadFault.Unsupported) pad.Shape = pad.Shape with { Feature = 90 };
            return Pad = pad;
        }

        internal int Opens(OutputKind kind) { lock (_sync) return _opens.GetValueOrDefault(kind); }
        internal bool Has(OutputKind kind) { lock (_sync) return _lights.ContainsKey(kind); }
        internal bool ColorIs(OutputKind kind, Rgb color) { lock (_sync) return _lights.GetValueOrDefault(kind) == color; }

        internal bool All(Rgb color, int count)
        {
            lock (_sync) return count == _lights.Count && _lights.Values.All(c => c == color);
        }

        private sealed class Port(Rig rig, OutputKind kind, ILightOutput? output) : ILightOutput
        {
            private readonly LightDevice[] _devices = [new(kind.ToString(), "Virtual", "", 1)];
            public IReadOnlyList<LightDevice> Devices => output?.Devices ?? _devices;
            public IReadOnlyList<SkippedLight> Skipped => output?.Skipped ?? [];
            public string Description => "Mock";
            public bool IsAvailable
            {
                get
                {
                    bool valid = output?.IsAvailable ?? true;
                    if (kind == Chroma) Volatile.Write(ref rig.Checked, valid ? 1 : -1);
                    return valid;
                }
            }
            public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
            {
                if (output != null) await output.ApplyAsync(color, excluded, cancellation);
                lock (rig._sync)
                {
                    rig.Writes++;
                    if (kind == Chroma) rig.ChromaWrites++;
                    rig._lights[kind] = color;
                }
            }
            public void Dispose()
            {
                output?.Dispose();
                lock (rig._sync) rig._lights.Remove(kind);
            }
        }
    }

    internal static async Task ManualHandoff(Action<bool, string> check)
    {
        var clock = new Clock();
        var rig = new Rig();
        var settings = new Preferences { Output = Fusion };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        var first = new Rgb(5, 15, 25);
        var next = new Rgb(20, 30, 40);
        router.Send(settings, first, animation: new AnimationSample(Effect.Breathe, first));
        while (!rig.All(first, 1)) await Task.Delay(5, deadline.Token);
        rig.SdkRunning = true;
        Volatile.Write(ref clock.Tick, 3);
        router.Send(settings, next, animation: new AnimationSample(Effect.Breathe, next));
        while (rig.Has(Fusion) && !rig.ColorIs(Fusion, next)) await Task.Delay(5, deadline.Token);
        check(!rig.Has(Fusion) && rig.Writes == 1 && Volatile.Read(ref report).Fault?.Problem == OutputProblem.OpenRgb,
            "manual Fusion stops at the router check before the four-second worker cache expires");
        for (int i = 0; i < 20; i++)
            router.Send(settings, next, animation: new AnimationSample(Effect.Breathe, next));
        Volatile.Write(ref clock.Tick, 4);
        router.Send(settings, next);
        while (Volatile.Read(ref rig.Activated) < 3) await Task.Delay(5, deadline.Token);
        check(!rig.Has(Fusion) && rig.Writes == 1, "queued animation stays paused during an SDK retry");
        rig.SdkRunning = false;
        Volatile.Write(ref clock.Tick, 5);
        router.Send(settings, Rgb.Black);
        while (!rig.All(Rgb.Black, 1)) await Task.Delay(5, deadline.Token);
        check(rig.Opens(Fusion) == 2 && rig.Writes == 2 && !rig.Overlap,
            "manual mode recovers once with the newest target after the SDK leaves");
        var sdk = new OutputFactory.EnvironmentState(false, true, false, false, false);
        foreach (var kind in Enum.GetValues<OutputKind>().Where(k => k is not (Auto or Preview or OpenRgb)))
        {
            var plan = OutputFactory.Manual(sdk, kind, false);
            check(plan.Kinds.Length == 0 && plan.Idle?.Fault is { Problem: OutputProblem.OpenRgb, RetrySeconds: 1 },
                $"manual {kind} pauses when OpenRGB owns the device");
        }
        check(OutputFactory.Manual(sdk, OpenRgb, false).Kinds.SequenceEqual([OpenRgb]) &&
            OutputFactory.Automatic(sdk, true, true, true, ramOnly: true).Kinds.SequenceEqual([OpenRgb, Aura, Colorful]),
            "a selected SDK or explicitly shared memory stays usable");
    }

    internal static void MixedBoards(Action<bool, string> check)
    {
        var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
        OutputPlan Plan(bool busy, bool preserve) => OutputFactory.Automatic(state with { MysticLight = busy },
            false, false, true, addressable: true, extensions: UsbOwner.Mystic, preserveMsi: preserve);
        foreach (var (busy, preserve) in new[] { (false, false), (true, false), (false, true) })
        {
            var plan = Plan(busy, preserve);
            check(plan.Kinds.Contains(AuraAddressable) && plan.Kinds.Contains(Mystic) == !(busy || preserve) &&
                plan.LampOwners.HasFlag(UsbOwner.Mystic | UsbOwner.Addressable) &&
                plan.Blocked.Any(s => s.Kind == Mystic) == busy,
                $"independent ASUS ARGB survives MSI routing (busy={busy}, reserved={preserve})");
        }
        check(!OutputFactory.Automatic(state with { Lighting = true }, false, false, true,
                addressable: true, extensions: UsbOwner.Mystic).Kinds.Contains(AuraAddressable),
            "ASUS SDK still excludes a separate USB writer");
    }

    internal static async Task WindowsHandoff(Action<bool, string> check)
    {
        var clock = new Clock();
        var rig = new Rig();
        var prefs = new Preferences { Output = OutputKind.Windows };
        await using var router = new OutputRouter(rig, _ => { }, clock);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        foreach (int step in new[] { 0, 1, 2, 3, 4 })
        {
            rig.AsusService = step is 1 or 2 or 3;
            rig.AsusIdle = step == 2;
            bool held = step is 1 or 3;
            Volatile.Write(ref clock.Tick, step * 3);
            var color = new Rgb(11, 22, (byte)step);
            router.Send(prefs, color, animation: new AnimationSample(Effect.Breathe, color));
            while (!rig.ColorIs(OutputKind.Windows, color)) await Task.Delay(5, limit.Token);
            var filter = rig.Filter;
            check(!rig.Overlap && rig.Opens(OutputKind.Windows) == step + 1 &&
                LampOutput.Claimed("VID_0B05&PID_19AF", filter) == held &&
                LampOutput.Claimed("VID_0B05&PID_1867", filter) == held &&
                !LampOutput.Claimed("VID_1532&PID_0241&MI_02", filter),
                $"Windows scan {step} yields both ASUS families only while LightingService has an active group");
        }
    }

    private static Rig Pair() => new() { InventoryPaths =
        [@"\\?\HID#VID_1532&PID_0241&MI_02#keyboard", @"\\?\HID#VID_1532&PID_0C04&MI_00#pad"] };

    internal static async Task StaticReplug(Action<bool, string> check, Rgb target)
    {
        var rig = Pair();
        var clock = new Clock();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        await using var router = new OutputRouter(rig, _ => { }, clock);
        router.Send(prefs, target);
        while (!rig.All(target, 5)) await Task.Delay(5, limit.Token);
        var old = rig.Pad ?? throw new Exception("No simulated mouse mat");
        // A healthy idle heartbeat must not re-send a colour or reconnect.
        Volatile.Write(ref clock.Tick, 5);
        router.Send(prefs, target);
        while (Volatile.Read(ref rig.Checked) == 0) await Task.Delay(5, limit.Token);
        check(rig.Checked == 1 && old.Requests.Count == 2 && rig.ChromaWrites == 1 && rig.PadAttempts == 1,
            "a healthy static Chroma target still suppresses identical writes");
        old.Shape = old.Shape with { Error = 1167 };
        Volatile.Write(ref rig.Checked, 0);
        Volatile.Write(ref clock.Tick, 10);
        router.Send(prefs, target);
        while (Volatile.Read(ref rig.Checked) == 0) await Task.Delay(5, limit.Token);
        check(rig.Checked == -1, "an unchanged target checks the original HID handle even when every path still exists");
        while (Volatile.Read(ref rig.ChromaWrites) != 2) await Task.Delay(5, limit.Token);
        var fresh = rig.Pad;
        check(old.Closed && old.Requests.Count == 2 && fresh != null && fresh != old && fresh.Requests.Count == 2 &&
            fresh.Requests[1].AsSpan(15, 3).SequenceEqual(new byte[] { target.R, target.G, target.B }) &&
            rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Aura) == 1 && rig.Opens(Chroma) == 2 && !rig.Overlap,
            $"static replug restores the exact target ({target}) once after handshake");
    }

    internal static async Task PartialHandshake(Action<bool, string> check)
    {
        foreach (var fault in new[] { PadFault.Missing, PadFault.Busy, PadFault.Corrupt, PadFault.Unsupported })
        {
            var rig = Pair();
            rig.InitialPadFailure = fault;
            rig.FailAttempts = 1;
            var clock = new Clock();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
            await using var router = new OutputRouter(rig, _ => { }, clock);
            for (int i = 0; i < 3; i++)
            {
                var color = i == 1 ? Rgb.Black : new Rgb(5, 8, (byte)(21 + i));
                Volatile.Write(ref clock.Tick, i * 60);
                router.Send(prefs, color);
                while (!rig.All(color, 5)) await Task.Delay(5, limit.Token);
                bool recovered = i != 0 && fault is (PadFault.Missing or PadFault.Busy);
                check(rig.PadAttempts == (recovered ? 2 : 1) && rig.Opens(Chroma) == rig.PadAttempts &&
                    (!recovered || rig.Pad is { Closed: false } pad &&
                     pad.Requests[^1].AsSpan(15, 3).SequenceEqual(new byte[] { color.R, color.G, color.B })) &&
                    rig.Opens(Ene) == 1 && rig.Opens(OutputKind.Windows) == 1 && !rig.Overlap,
                    $"Chroma {fault} at first handshake, inventory {i} only retries transient errors");
            }
        }
    }

    internal static async Task HandshakeLimit(Action<bool, string> check, PadFault fault, bool editSdk = false)
    {
        var rig = Pair();
        rig.InitialPadFailure = fault;
        rig.FailAttempts = 5;
        var clock = new Clock();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        await using var router = new OutputRouter(rig, _ => { }, clock);
        // Four attempts in the first six scans. Reconnect explicitly, then
        // fail again after success to verify that a full budget is available.
        int[] expected = [1, 2, 3, 4, 4, 4, 5, 6, 6, 6, 7, 8, 9, 9, 9, 10];
        for (int step = 0; step < expected.Length; step++)
        {
            // The last retry is already pending. Rechecking SDK ownership
            // must not buy another three attempts on the same USB paths.
            if (editSdk && step == 3) prefs = prefs with { SdkPort = 6754 };
            if (editSdk && step == 12) prefs = prefs with { OpenRgbMemoryOnly = true };
            if (step == 9)
            {
                rig.Pad!.Reject = true;
                rig.FailAttempts = 9;
            }
            if (step == 15)
                rig.InventoryPaths = [rig.InventoryPaths![0], rig.InventoryPaths[1] + "-replacement"];
            var color = step is 3 or 7 or 12 or 15 ? Rgb.Black : new Rgb(12, 8, (byte)(step + 6));
            Volatile.Write(ref clock.Tick, step * 60);
            router.Send(prefs, color, refresh: step == 6);
            while (!rig.All(color, 5)) await Task.Delay(5, limit.Token);
            bool healthy = step is 7 or 8 or 15;
            bool firmware = fault == PadFault.Busy || fault == PadFault.Alternating && expected[step] % 2 == 1;
            check(rig.PadAttempts == expected[step] && rig.Opens(Chroma) == expected[step] &&
                rig.Opens(Aura) == (step < 6 ? 1 : 2) && !rig.Overlap &&
                (healthy ? rig.Pad is { Closed: false } pad &&
                    pad.Requests[^1].AsSpan(15, 3).SequenceEqual(new byte[] { color.R, color.G, color.B }) :
                    rig.Pad is { Closed: true } failed && (step == 9 || failed.Reads == (firmware ? 5 : 6))),
                $"{fault} scan {step} respects the shared three-retry cap, recovery and replacement (SDK edit={editSdk}, opens={rig.Opens(Chroma)})");
        }
        if (editSdk) check(rig.Forced == 4, "SDK port and memory-only edits still force SDK checks");
    }

    internal static async Task ChromaReplug(Action<bool, string> check)
    {
        var clock = new Clock();
        var rig = Pair();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        async Task Send(int tick, Rgb color)
        {
            Volatile.Write(ref clock.Tick, tick);
            router.Send(prefs, color);
            while (!rig.All(color, 5)) await Task.Delay(5, limit.Token);
        }
        await Send(0, new Rgb(50, 60, 70));
        var first = rig.Pad ?? throw new Exception("missing virtual mouse mat");
        first.Reject = true;
        await Send(1, new Rgb(30, 40, 50));
        while (Volatile.Read(ref report).Skipped.Count == 0) await Task.Delay(5, limit.Token);
        check(first.Closed && rig.Opens(Chroma) == 1 && Volatile.Read(ref report).Devices.Count == 5,
            "one failed Chroma endpoint leaves the keyboard online until the next inventory");
        await Send(60, Rgb.Black);
        check(rig.Opens(Chroma) == 2 && rig.Pad is { Closed: false } pad && pad != first &&
            pad.Requests.Count == 2 && pad.Requests[1].AsSpan(15, 3).IndexOfAnyExcept((byte)0) < 0,
            "a device reusing its old path between scans is handshaken and receives the latest blackout");
        await Send(120, new Rgb(20, 40, 60));
        check(rig.Opens(Chroma) == 2 && rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Aura) == 1 &&
            rig.Opens(Ene) == 1 && rig.Opens(Colorful) == 1 && !rig.Overlap,
            "successful replug clears retry state without reconnecting other transports");
    }

    internal static async Task NoChromaSurvivors(Action<bool, string> check, PadFault fault, bool pair, bool editSdk = false)
    {
        var rig = Pair();
        if (!pair) rig.InventoryPaths = [rig.InventoryPaths![1]];
        rig.FailEveryModel = true;
        rig.InitialPadFailure = fault;
        rig.FailAttempts = int.MaxValue;
        var clock = new Clock();
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, next => Volatile.Write(ref report, next), clock);
        int allowed = fault is PadFault.Corrupt or PadFault.Unsupported ? 1 : 4;
        async Task Frame(int step, int attempts)
        {
            var previous = Volatile.Read(ref report);
            if (editSdk && step == 3) prefs = prefs with { OpenRgbMemoryOnly = true };
            Volatile.Write(ref clock.Tick, step * 60);
            var color = new Rgb(10, 14, (byte)(step + 2));
            router.Send(prefs, color);
            while (!rig.ColorIs(Colorful, color) || rig.Opens(Chroma) < attempts ||
                step < allowed && (rig.Has(Chroma) || ReferenceEquals(previous, Volatile.Read(ref report))) ||
                !Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State == ConnectionState.Unavailable))
                await Task.Delay(4, limit.Token);
        }
        for (int step = 0; step < allowed; step++)
            await Frame(step, step + 1);
        // Advance far beyond the old 8 s generic retry timer. A subsequent
        // successful forced connection fences any outstanding worker work.
        for (int step = allowed; step < 9; step++) await Frame(step, allowed);
        var last = Volatile.Read(ref report).Sources.Single(s => s.Kind == Chroma);
        check(last.Fault is { RetrySeconds: 0 } && rig.Opens(Chroma) == allowed && rig.Opens(Aura) == 1 &&
            !rig.Overlap, $"{fault}, all {(pair ? 2 : 1)} endpoints unavailable: cap includes the final failure (SDK edit={editSdk}, opens={rig.Opens(Chroma)})");
        rig.FailAttempts = allowed;
        Volatile.Write(ref clock.Tick, 9 * 60);
        if (pair) rig.InventoryPaths = [rig.InventoryPaths![0], rig.InventoryPaths[1] + "-new"];
        router.Send(prefs, Rgb.Black, refresh: !pair);
        while (!rig.All(Rgb.Black, 5)) await Task.Delay(4, limit.Token);
        check(rig.Opens(Chroma) == allowed + 1 && !rig.Overlap && rig.Pad is { Closed: false } pad &&
            pad.Requests[^1].AsSpan(15, 3).IndexOfAnyExcept((byte)0) == -1,
            $"{fault} resets on {(pair ? "topology change" : "manual refresh")} and restores only the latest intent");
    }

    internal static void HidInventory(Action<bool, string> check)
    {
        const string pad = @"\\?\HID#VID_1532&PID_0C04&MI_00#pad";
        string[] paths = [pad, @"\\?\HID#VID_1038&PID_1838&MI_03#original", @"\\?\HID#VID_1038&PID_1830&MI_03#extra"];
        var hid = new LightingPort.HidInventory();
        var settings = new Preferences { DirectSteelSeries = true, DirectUsb = UsbLighting.Chroma | UsbLighting.SteelExtra };
        int reads = 0;
        Exception? error = new UnauthorizedAccessException();
        string[] Read()
        {
            reads++;
            if (error != null) throw error;
            return paths;
        }
        bool Scan(bool full = false) => hid.Refresh(settings, "", full, Read);

        check(!Scan(true) && !hid.Steel && hid.Extensions == UsbOwner.None && hid.Chroma.Revision == 0,
            "a failed first HID list cannot grant ownership");
        error = null;
        check(Scan() && hid.Steel && hid.Extensions == (UsbOwner.Chroma | UsbOwner.SteelExtra) &&
            !Scan() && reads == 2, "HID retry discovers devices on the next plan and stops after success");

        hid.Chroma.RetryOnScan();
        long revision = hid.Chroma.Revision;
        error = new System.Security.SecurityException();
        settings = settings with { DirectSteelSeries = false, DirectUsb = UsbLighting.Chroma | UsbLighting.Logitech };
        check(Scan(true) && !hid.Steel && hid.Extensions == UsbOwner.Chroma && hid.Chroma.Revision == revision,
            "failed HID inventory drops revoked receivers and cannot grant newly requested ones");
        error = null;
        check(!Scan() && hid.Chroma.Revision == revision + 1 && !Scan() && reads == 4,
            "HID recovery consumes one pending Chroma retry without changing Windows exclusions");

        error = new System.IO.IOException();
        check(!Scan(true) && !Scan() && !Scan() && reads == 6 && hid.Extensions == UsbOwner.Chroma &&
            hid.Chroma.Revision == revision + 1, "a persistent HID list error gets one early retry per full scan");
        error = null;
        paths = [];
        check(Scan(true) && hid.Extensions == UsbOwner.None && hid.Chroma.PathCount == 0 &&
            hid.Chroma.Revision == revision + 2, "a successful empty HID list releases the previous device");
        paths = [pad];
        check(Scan(true) && hid.Extensions == UsbOwner.Chroma, "HID recovery restores a reattached device");
        settings = settings with { DirectUsb = UsbLighting.Logitech };
        error = new System.IO.IOException();
        check(Scan(true) && hid.Extensions == UsbOwner.None && hid.Chroma.PathCount == 0,
            "disabling Chroma during an inventory failure forgets its paths immediately");
        settings = settings with { DirectUsb = UsbLighting.None };
        check(!Scan(true) && !Scan() && reads == 9, "no HID list reads or pending retries after opting out");
    }

    internal static async Task ChromaInventoryFailure(Action<bool, string> check, bool survivor)
    {
        var rig = Pair();
        rig.FailEveryModel = !survivor;
        rig.InitialPadFailure = PadFault.Busy;
        rig.FailAttempts = int.MaxValue;
        var clock = new Clock();
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, next => Volatile.Write(ref report, next), clock);
        bool retained = true;
        // Exhaust the budget. Lose the list (not the devices) twice, then return identical paths.
        for (int step = 0; step < 8; step++)
        {
            rig.FailInventory = step is 4 or 6;
            Volatile.Write(ref clock.Tick, step * 60);
            var color = new Rgb(17, 23, (byte)(step + 1));
            router.Send(prefs, color);
            while (!rig.ColorIs(Colorful, color) || !rig.ColorIs(OutputKind.Windows, color))
                await Task.Delay(5, limit.Token);
            if (rig.FailInventory)
            {
                if (survivor)
                {
                    while (rig.Has(Chroma) && !rig.ColorIs(Chroma, color)) await Task.Delay(5, limit.Token);
                    check(rig.ColorIs(Chroma, color), $"failed HID inventory {step} keeps the working keyboard current");
                }
                retained &= rig.Filter.HasFlag(UsbOwner.Chroma) && rig.Has(Chroma) == survivor;
                continue;
            }
            while (survivor ? !rig.All(color, 5) :
                rig.Opens(Chroma) < Math.Min(step + 1, 4) || rig.Has(Chroma) ||
                !Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State == ConnectionState.Unavailable))
                await Task.Delay(5, limit.Token);
            if (step >= 4)
                check(rig.Opens(Chroma) == 4 && rig.PadAttempts == 4 && retained &&
                    rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Aura) == 1 && !rig.Overlap,
                    $"HID recovery {step} preserves the retry limit and Windows exclusion (survivor={survivor}, opens={rig.Opens(Chroma)})");
        }
        rig.FailAttempts = 4;
        if (survivor) rig.InventoryPaths = [rig.InventoryPaths![0], rig.InventoryPaths[1] + "-new"];
        Volatile.Write(ref clock.Tick, 480);
        router.Send(prefs, Rgb.Black, refresh: !survivor);
        while (!rig.All(Rgb.Black, 5)) await Task.Delay(5, limit.Token);
        check(rig.Opens(Chroma) == 5 && rig.Pad is { Closed: false } pad &&
            pad.Requests[^1].AsSpan(15, 3).IndexOfAnyExcept((byte)0) < 0 && !rig.Overlap,
            $"HID recovery allows a new handshake after {(survivor ? "replacement" : "manual reconnect")}");

        // A cached match must still yield to the live vendor conflict check.
        int writes = rig.ChromaWrites;
        rig.FailInventory = rig.ReserveChroma = true;
        Volatile.Write(ref clock.Tick, 540);
        var next = new Rgb(13, 57, 90);
        router.Send(prefs, next);
        while (!rig.All(next, 4)) await Task.Delay(5, limit.Token);
        check(rig.ChromaWrites == writes && !rig.Has(Chroma) && rig.Filter.HasFlag(UsbOwner.Chroma) &&
            Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State == ConnectionState.Paused),
            "failed HID inventory still yields to vendor control without letting Windows take over");
    }

    internal static async Task MouseHandoff(Action<bool, string> check, bool originalFirst, bool withChroma = false)
    {
        const string original = @"\\?\HID#VID_1038&PID_1838&MI_03#original";
        const string extra = @"\\?\HID#VID_1038&PID_1830&MI_03#extra";
        var (from, to) = originalFirst ? (original, extra) : (extra, original);
        var rig = Pair();
        // In the mixed case only the first handshake misses the second keyboard.
        // Its pending retry must survive the same failed scan as the mouse handoff.
        var pair = rig.InventoryPaths!;
        string[] peers = withChroma ? [.. pair, pair[0] + "-second"] : [];
        rig.InventoryPaths = [from, to, .. peers];
        if (withChroma) rig.HandshakePaths = [from, to, .. pair];
        int writers = withChroma ? 6 : 5;
        var other = withChroma ? UsbLighting.Chroma : UsbLighting.None;
        var prefs = new Preferences { DirectSteelSeries = originalFirst,
            DirectUsb = originalFirst ? other : other | UsbLighting.SteelExtra };
        var clock = new Clock();
        var report = DeviceReport.Searching;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        var first = new Rgb(11, 23, 35);
        router.Send(prefs, first);
        while (!rig.All(first, writers)) await Task.Delay(5, limit.Token);
        var old = rig.Mouse ?? throw new Exception("Missing initial receiver");
        int packets = SteelSeriesUsb.Zones(SteelSeriesUsb.Product(from)!.Value);
        check(old.Sent.Count == packets && rig.MouseDescriptors == 1 && LampOutput.Claimed(from, rig.Filter) &&
            !LampOutput.Claimed(to, rig.Filter), $"Steel lease starts with only the selected receiver (originalFirst={originalFirst})");

        // The old receiver disappears as both families are enabled. Only the
        // open sees the replacement. Windows still owns its LampArray.
        rig.InventoryPaths = [to, .. peers];
        rig.HandshakePaths = null;
        rig.FailInventory = true;
        prefs = prefs with { DirectSteelSeries = true, DirectUsb = other | UsbLighting.SteelExtra };
        var pending = new Rgb(39, 17, 86);
        Volatile.Write(ref clock.Tick, 1);
        router.Send(prefs, pending);
        while (!rig.ColorIs(OutputKind.Windows, pending) || withChroma && !rig.ColorIs(Chroma, pending) ||
            rig.Opens(SteelSeries) < 2 ||
            !Volatile.Read(ref report).Sources.Any(s => s.Kind == SteelSeries && s.State != ConnectionState.Searching))
            await Task.Delay(5, limit.Token);
        check(!old.CanWrite && old.Sent.Count == packets && rig.Mouse == old && rig.MouseDescriptors == 1 &&
            !rig.Has(SteelSeries) && !rig.Overlap && !LampOutput.Claimed(to, rig.Filter) && rig.Opens(OutputKind.Windows) == 1,
            $"Steel lease refuses an unassigned receiver before probing (originalFirst={originalFirst}, probes={rig.MouseDescriptors}, overlap={rig.Overlap})");

        // Only the pending HID retry can transfer the lease on this short check.
        rig.FullInventory = false;
        rig.FailInventory = false;
        Volatile.Write(ref clock.Tick, 4);
        var latest = originalFirst ? Rgb.Black : new Rgb(22, 66, 17);
        router.Send(prefs, latest);
        while (!rig.All(latest, writers)) await Task.Delay(5, limit.Token);
        ushort product = SteelSeriesUsb.Product(to)!.Value;
        var mouse = rig.Mouse ?? throw new Exception("Missing replacement receiver");
        bool exact = mouse.Sent.Count == SteelSeriesUsb.Zones(product);
        var expected = new byte[SteelSeriesUsb.ReportSize];
        for (int i = 0; exact && i < mouse.Sent.Count; i++)
        {
            SteelSeriesUsb.ZoneColor(expected, product, i, latest);
            exact &= mouse.Sent[i].SequenceEqual(expected);
        }
        check(exact && mouse != old && !rig.Overlap && rig.MouseDescriptors == 2 && rig.Opens(SteelSeries) == 3 &&
            rig.Opens(OutputKind.Windows) == 2 && rig.Opens(Colorful) == 1 && LampOutput.Claimed(to, rig.Filter) &&
            !LampOutput.Claimed(from, rig.Filter), $"Steel lease transfers before sending only the latest command (originalFirst={originalFirst})");
        if (withChroma)
            check(rig.Keyboard == null && rig.Opens(Chroma) == 2 && rig.ChromaWrites == 3 &&
                rig.Pad is { Closed: false } pad && pad.Requests[^1].AsSpan(15, 3)
                    .SequenceEqual(new byte[] { latest.R, latest.G, latest.B }),
                "Steel lease and Chroma guard share a recovered inventory without touching the duplicate keyboards");
    }

    internal static async Task MissingDuplicate(Action<bool, string> check, bool withPad)
    {
        var rig = Pair();
        var key = rig.InventoryPaths![0];
        var pad = rig.InventoryPaths[1];
        var duplicate = key + "-second";
        rig.InventoryPaths = withPad ? [key, duplicate, pad] : [key, duplicate];
        rig.InitialPadFailure = PadFault.Busy;
        rig.FailAttempts = 3;
        var clock = new Clock();
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        var report = DeviceReport.Searching;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        // Both keyboards appear in every inventory. With a mat, the fourth
        // handshake loses B just as the mat recovers. Without it, every open
        // sees only A. The duplicate must remain skipped after retries run out.
        for (int i = 0; i < 6; i++)
        {
            rig.HandshakePaths = withPad ? (i == 3 ? [key, pad] : null) : [key];
            Volatile.Write(ref clock.Tick, i * 60);
            var color = i == 4 ? Rgb.Black : new Rgb(9, 19, (byte)(i + 2));
            router.Send(prefs, color);
            while (!rig.ColorIs(Colorful, color) || rig.Opens(Chroma) < Math.Min(i + 1, 4) ||
                !Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State != ConnectionState.Searching) ||
                rig.Has(Chroma) && !rig.ColorIs(Chroma, color))
                await Task.Delay(5, limit.Token);
            if (withPad && i >= 3)
                check(rig.Pad is { Closed: false } mat && mat.Requests[^1].AsSpan(15, 3)
                    .SequenceEqual(new byte[] { color.R, color.G, color.B }),
                    $"Chroma missing duplicate leaves the recovered mat live (scan={i})");
        }
        check(rig.Keyboard == null && rig.Opens(Chroma) == 4 && rig.Has(Chroma) == withPad &&
            Volatile.Read(ref report).Skipped.Count(s => s.Cause == SkipCause.DuplicateModel) == 1 &&
            !rig.Overlap, $"Chroma missing duplicate never opens a keyboard after the cap (pad={withPad}, opens={rig.Opens(Chroma)}, keyboard packets={rig.Keyboard?.Requests.Count ?? 0})");

        rig.HandshakePaths = null;
        rig.InventoryPaths = withPad ? [key, pad] : [key];
        Volatile.Write(ref clock.Tick, 360);
        router.Send(prefs, Rgb.Black);
        while (!rig.All(Rgb.Black, 5)) await Task.Delay(5, limit.Token);
        check(rig.Keyboard is { Closed: false } keyboard && keyboard.Requests.Count == 2 &&
            keyboard.Requests[1].AsSpan(15, 3).IndexOfAnyExcept((byte)0) < 0 && rig.Opens(Chroma) == 5 &&
            rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Colorful) == 1 && !rig.Overlap,
            $"Chroma missing duplicate recovers once inventory confirms removal (pad={withPad})");
    }

    internal static async Task TransientDuplicate(Action<bool, string> check, bool withPad)
    {
        var rig = Pair();
        var key = rig.InventoryPaths![0];
        if (!withPad) rig.InventoryPaths = [key];
        // B is absent from both inventories. Only the opening handshake sees A and B.
        rig.HandshakePaths = [.. rig.InventoryPaths, key + "-second"];
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        var clock = new Clock();
        var report = DeviceReport.Searching;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        var first = new Rgb(11, 13, 27);
        router.Send(prefs, first);
        while (!rig.ColorIs(Colorful, first) ||
            !Volatile.Read(ref report).Skipped.Any(s => s.Cause == SkipCause.DuplicateModel))
            await Task.Delay(5, limit.Token);
        check(rig.Keyboard == null && rig.Opens(Chroma) == 1 && rig.Has(Chroma) == withPad &&
            (!withPad || rig.ColorIs(Chroma, first)), $"transient duplicate skips both keyboards (pad={withPad})");

        rig.HandshakePaths = null;
        var latest = withPad ? Rgb.Black : new Rgb(91, 37, 12);
        Volatile.Write(ref clock.Tick, 60);
        router.Send(prefs, latest);
        // An independent writer reaching this frame fences the router's inventory decision.
        while (!rig.ColorIs(Colorful, latest)) await Task.Delay(5, limit.Token);
        check(!Volatile.Read(ref report).Skipped.Any(s => s.Cause == SkipCause.DuplicateModel),
            $"transient duplicate retires the stale skip on the next inventory (pad={withPad})");
        while (!rig.All(latest, 5)) await Task.Delay(5, limit.Token);
        check(rig.Keyboard is { Closed: false } keyboard && keyboard.Requests.Count == 2 &&
            keyboard.Requests[1].AsSpan(15, 3).SequenceEqual(new byte[] { latest.R, latest.G, latest.B }) &&
            rig.Opens(Chroma) == 2 && !rig.Overlap,
            $"transient duplicate restores only the latest target (pad={withPad})");

        Volatile.Write(ref clock.Tick, 120);
        var next = new Rgb(75, 44, 53);
        router.Send(prefs, next);
        while (!rig.All(next, 5)) await Task.Delay(5, limit.Token);
        check(rig.Opens(Chroma) == 2 && rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Aura) == 1 &&
            rig.Opens(Colorful) == 1 && rig.Opens(Ene) == 1 && !rig.Overlap,
            $"transient duplicate recovery settles without restarting other writers (pad={withPad})");
    }

    internal static async Task ChromaPathSwap(Action<bool, string> check, bool sameModel)
    {
        var rig = Pair();
        var key = rig.InventoryPaths![0];
        // B replaces either the mat or another keyboard of the same model.
        // In the latter case only the instance paths distinguish the two lists.
        if (sameModel) rig.InventoryPaths = [key, key + "-other"];
        rig.HandshakePaths = [key, key + "-second"];
        var clock = new Clock();
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        for (int step = 0; step < 6; step++)
        {
            Volatile.Write(ref clock.Tick, step * 60);
            var color = new Rgb(3, 9, (byte)(step + 1));
            router.Send(prefs, color);
            while (!rig.ColorIs(Colorful, color) ||
                !Volatile.Read(ref report).Skipped.Any(s => s.Cause == SkipCause.DuplicateModel))
                await Task.Delay(5, limit.Token);
            check(rig.Opens(Chroma) == Math.Min(step + 1, 4) && rig.Keyboard == null && rig.Pad == null &&
                rig.Opens(OutputKind.Windows) == 1 && !rig.Overlap,
                $"equal-count Chroma swap shares three retries (sameModel={sameModel}, scan={step}, opens={rig.Opens(Chroma)})");
        }
    }

    internal static async Task ChromaHotplug(Action<bool, string> check)
    {
        const string key = @"\\?\HID#VID_1532&PID_0241&MI_02#keyboard";
        const string mat = @"\\?\HID#VID_1532&PID_0C04&MI_00#pad";
        var clock = new Clock();
        var rig = new Rig();
        var prefs = new Preferences { DirectUsb = UsbLighting.Chroma };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, r => Volatile.Write(ref report, r), clock);
        int step = 0;
        async Task Scan(string[] paths, int opens, int devices, int duplicates)
        {
            rig.InventoryPaths = paths;
            Volatile.Write(ref clock.Tick, step * 60);
            var color = new Rgb((byte)++step, 28, 49);
            router.Send(prefs, color);
            while (!rig.All(color, 5)) await Task.Delay(5, deadline.Token);
            check(rig.Opens(Chroma) == opens, $"Chroma scan {step} renews only on collection changes");
            while (!Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State == ConnectionState.Ready))
                await Task.Delay(5, deadline.Token);
            var current = Volatile.Read(ref report);
            check(current.Devices.Count == 4 + devices && current.Skipped.Count(s => s.Cause == SkipCause.DuplicateModel) == duplicates &&
                !rig.Overlap && rig.Opens(OutputKind.Windows) == 1 && rig.Opens(Ene) == 1 && rig.Opens(Colorful) == 1 &&
                rig.Opens(Aura) == 1, $"Chroma scan {step} updates usable devices without resetting other writers");
        }
        await Scan([key], 1, 1, 0);
        await Scan([key, mat], 2, 2, 0);
        await Scan([mat.ToLowerInvariant(), key, key.Replace("MI_02", "MI_01")], 2, 2, 0);
        rig.HandshakePaths = [key + "2", mat.ToLowerInvariant(), key, key.Replace("MI_02", "MI_01")];
        await Scan([key, mat, key + "2"], 3, 1, 1);
        rig.HandshakePaths = null;
        await Scan([key, mat, key + "2"], 3, 1, 1);
        check(rig.Opens(Chroma) == 3, "stable Chroma duplicates ignore path order, casing and unrelated interfaces");
        await Scan([mat, key + "2"], 4, 2, 0);
        await Scan([mat, key], 5, 2, 0);
        await Scan([key], 6, 1, 0);
    }

    internal static async Task VendorHandoff(Action<bool, string> check)
    {
        var clock = new Clock();
        var rig = new Rig();
        var settings = new Preferences { DirectUsb = UsbLighting.Chroma };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var report = DeviceReport.Searching;
        await using var router = new OutputRouter(rig, value => Volatile.Write(ref report, value), clock);
        var first = new Rgb(10, 20, 30);
        var next = new Rgb(11, 21, 31);
        router.Send(settings, first, animation: new AnimationSample(Effect.Breathe, first));
        while (!rig.All(first, 5)) await Task.Delay(5, deadline.Token);
        rig.ReserveChroma = true;
        // Plan recheck at 3 s, while the worker's 4 s conflict cache is still valid.
        Volatile.Write(ref clock.Tick, 3);
        router.Send(settings, next, animation: new AnimationSample(Effect.Breathe, next));
        while (!rig.ColorIs(Colorful, next)) await Task.Delay(5, deadline.Token);
        check(!rig.Has(Chroma) && rig.ChromaWrites == 1 && rig.Opens(OutputKind.Windows) == 1,
            "a detected vendor takes over before the next RGB write without a LampArray reacquisition");
        var paused = Volatile.Read(ref report);
        check(paused.State == ConnectionState.Ready && paused.Sources.Count(s => s.Kind == Chroma &&
            s.State == ConnectionState.Paused && s.Fault?.Stage == OutputStage.Conflict) == 1,
            "mixed output keeps a single diagnostic for the paused device");
        var breathing = new Rgb(13, 23, 33);
        for (int i = 0; i < 20; i++)
            router.Send(settings, breathing, animation: new AnimationSample(Effect.Breathe, breathing));
        while (!rig.All(breathing, 4)) await Task.Delay(5, deadline.Token);
        check(rig.ChromaWrites == 1 && rig.Opens(Colorful) == 1 && rig.Opens(Ene) == 1,
            "the cached breathing route cannot revive the retired vendor writer");
        rig.ReserveChroma = false;
        Volatile.Write(ref clock.Tick, 6);
        router.Send(settings, Rgb.Black);
        while (!rig.All(Rgb.Black, 5)) await Task.Delay(5, deadline.Token);
        check(rig.Opens(Chroma) == 2 && rig.ChromaWrites == 2 && rig.Opens(Ene) == 1 && !rig.Overlap,
            "vendor exit reopens only the released writer with the latest black target");
        while (!Volatile.Read(ref report).Sources.Any(s => s.Kind == Chroma && s.State == ConnectionState.Ready))
            await Task.Delay(5, deadline.Token);
        check(Volatile.Read(ref report).Sources.Count(s => s.Kind == Chroma) == 1,
            "a resumed controller replaces its old paused status");
        var clear = new OutputFactory.EnvironmentState(false, false, false, false, false);
        foreach (var item in LightingPort.Independent)
        {
            var mask = item.Kind.ClaimedBy();
            var blocked = clear with { OtherUsb = mask };
            var mixed = OutputFactory.Automatic(blocked, false, true, true, extensions: mask);
            var alone = OutputFactory.Automatic(blocked, false, false, false, extensions: mask);
            check(!mixed.Kinds.Contains(item.Kind) && mixed.Kinds.Contains(Colorful) &&
                mixed.Kinds.Contains(OutputKind.Windows) && mixed.LampOwners.HasFlag(mask) &&
                alone.Kinds.Length == 0 && alone.Idle is { State: ConnectionState.Paused, Fault.RetrySeconds: 1 } &&
                mixed.Blocked.Single().Fault?.RetrySeconds == 3,
                $"{item.Kind} yields without dropping the Windows exclusion or masking the pause reason");
        }
        var vendors = clear with { MysticLight = true, SteelSeries = true, IGame = true, Fusion = true };
        var held = OutputFactory.Automatic(vendors, false, true, true, memory: true,
            extensions: UsbOwner.Mystic | UsbOwner.SteelExtra);
        check(held.Kinds.SequenceEqual([OutputKind.Windows]) &&
            held.LampOwners.HasFlag(UsbOwner.Mystic | UsbOwner.Steel | UsbOwner.SteelExtra) &&
            !OutputFactory.Automatic(vendors, false, false, true, fusion: true, steel: true).Kinds.Contains(Fusion),
            "simultaneous board, mouse, GPU and memory owners yield only their devices");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var factory = new Rig();
        var settings = new Preferences { DirectSteelSeries = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var router = new OutputRouter(factory, _ => { }, clock);
        byte n = 0;
        async Task Paint(int count, bool refresh = false)
        {
            var color = new Rgb(++n, 4, 7);
            router.Send(settings, color, refresh);
            while (!factory.All(color, count))
            {
                if (deadline.IsCancellationRequested) throw new Exception($"Partial routing step {n} timed out");
                await Task.Delay(5);
            }
        }

        await Paint(5);
        settings = settings with { DirectUsb = UsbLighting.Nzxt | UsbLighting.Corsair };
        await Paint(7);
        check(factory.Plans == 2 && factory.Forced == 1 && factory.Opens(OutputKind.Windows) == 2 &&
            factory.Opens(SteelSeries) == 1 && factory.Opens(Ene) == 1 && factory.Opens(Colorful) == 1 &&
            factory.Opens(Aura) == 1, "adding USB brands immediately replans and renews only LampArray");
        settings = settings with { CorsairLeds = 112 };
        await Paint(7);
        check(factory.Plans == 2 && factory.Opens(Corsair) == 2 && factory.Opens(Nzxt) == 1 &&
            factory.Opens(OutputKind.Windows) == 2, "a Corsair strip length edit reconnects only its controller");
        settings = settings with { HeaderLeds = 67, Order = ColorOrder.GRB };
        await Paint(7);
        check(factory.Plans == 2 && factory.Opens(Aura) == 2 && factory.Opens(Ene) == 1 &&
            factory.Opens(Colorful) == 1 && factory.Opens(OutputKind.Windows) == 2, "ARGB order and length affect only the Aura stream");
        settings = settings with { DirectSteelSeries = false, DirectUsb = settings.DirectUsb | UsbLighting.SteelExtra };
        await Paint(7);
        check(!factory.Overlap && factory.Opens(OutputKind.Windows) == 3 && factory.Opens(SteelSeries) == 2 &&
            factory.Opens(Ene) == 1 && factory.Opens(Colorful) == 1, "drain both mouse leases before Windows changes ownership");
        factory.ReserveChroma = true;
        Volatile.Write(ref clock.Tick, 4);
        await Paint(7);
        check(factory.Opens(OutputKind.Windows) == 4 && factory.Opens(SteelSeries) == 2 && !factory.Overlap,
            "a new vendor reservation renews LampArray even with an identical list of writers");
        settings = settings with { DirectMemory = false };
        await Paint(6);
        settings = settings with { DirectMemory = true };
        await Paint(7);
        check(factory.Opens(Ene) == 2 && factory.Opens(OutputKind.Windows) == 4 && factory.Opens(Colorful) == 1 &&
            factory.Opens(Aura) == 2, "direct memory can leave and rejoin without disturbing other devices");
        settings = settings with { SdkPort = 6743 };
        await Paint(7);
        check(factory.Opens(OutputKind.Windows) == 4 && factory.Opens(Ene) == 2 && factory.Opens(Aura) == 2 &&
            factory.Opens(Corsair) == 2 && factory.Opens(Colorful) == 1 && factory.Forced == 2,
            "a changed SDK port rechecks the plan without interrupting unrelated direct devices");
        await Paint(7, true);
        check(factory.Opens(OutputKind.Windows) == 5 && factory.Opens(Ene) == 3 && factory.Opens(Aura) == 3 &&
            factory.Opens(Nzxt) == 2 && factory.Opens(Corsair) == 3 && factory.Opens(Colorful) == 2 &&
            factory.Opens(SteelSeries) == 3 && !factory.Overlap, "an explicit reconnect still refreshes all seven writers");
        var extra = Enum.GetValues<UsbLighting>().Aggregate(UsbLighting.None, (mask, flag) => mask | flag);
        factory.ReserveChroma = false;
        settings = (settings with { DirectUsb = extra, UniFans = new(0, 0, 3, 0), WledAddress = "10.0.0.9" }).Validate();
        await Paint(15);
        check(factory.Opens(Mystic) == 1 && factory.Opens(Wled) == 1 && factory.Opens(Kraken) == 1 &&
            factory.Opens(Nzxt) == 2 && factory.Opens(Chroma) == 1 && factory.Opens(SteelSeries) == 3 &&
            factory.Opens(Ene) == 3 && factory.Opens(Colorful) == 2 && !factory.Overlap,
            "fifteen simulated outputs share one intent including every USB extension and LAN");
        int lamps = factory.Opens(OutputKind.Windows);
        settings = settings with { WledAddress = "10.0.0.10" };
        await Paint(15);
        settings = settings with { WledAddress = null };
        await Paint(14);
        check(factory.Opens(Wled) == 2 && factory.Opens(UniHub) == 1 && factory.Opens(OutputKind.Windows) == lamps &&
            factory.Opens(Mystic) == 1 && factory.Opens(Ene) == 3 && !factory.Overlap,
            "changing or deleting a WLED endpoint immediately affects only that sender");
        settings = settings with { UniFans = new(1, 0, 2, 0) };
        await Paint(14);
        check(factory.Opens(UniHub) == 2 && factory.Opens(Kraken) == 1 && factory.Opens(OutputKind.Windows) == lamps &&
            factory.Opens(Corsair) == 3, "a hub port-count edit reconnects only that hub");
        for (int i = 0; i < 10000; i++) router.Send(settings, new Rgb(1, 20, (byte)(i & 255)));
        router.Send(settings, Rgb.Black);
        while (!factory.All(Rgb.Black, 14)) await Task.Delay(5, deadline.Token);
        check(!factory.Overlap && factory.Opens(Ene) == 3 && factory.Opens(Kraken) == 1,
            "after 10000 rapid changes all fourteen remaining writers land on the final blackout");
        router.Send(settings with { Output = Preview }, Rgb.Black);
        while (!factory.All(Rgb.Black, 0)) await Task.Delay(5, deadline.Token);
        check(!factory.Overlap, "preview drains every transport with no duplicate connection");
    }
}
