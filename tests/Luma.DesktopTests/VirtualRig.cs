using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using D = System.Drawing;

namespace Luma.DesktopTests;

// Only the test assembly knows this transport. Nothing in this file resolves a
// device path, engine, driver, user profile, SDK endpoint or running instance.
internal sealed class VirtualRig(Stream captures, OutputPlan? plan = null) : IOutputFactory, IOutputPlanner, IScreenBus, IScreenPanel
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int Now => (int)_clock.ElapsedMilliseconds;
    private readonly Zone[] _zones = [
        new("主板", 3, DeviceClass.Motherboard), new("ARGB 1", 120, DeviceClass.Strip),
        new("ARGB 2", 120, DeviceClass.Strip), new("ARGB 3", 120, DeviceClass.Strip),
        new("内存 1", 8, DeviceClass.Memory), new("内存 2", 8, DeviceClass.Memory),
        new("显卡", 1, DeviceClass.Graphics)
    ];
    private readonly List<(int At, int Frame)> _lcd = new(512);
    private readonly byte[] _last = new byte[TrccProtocol.FrameBytes];
    private readonly List<Stage> _stages = [];
    private int _capture = -1, _samples, _active, _previews, _connections;
    private volatile int _panelBlack = -1;
    private TimeSpan _idle;
    private const int BoardDelay = 70;
    private const int RamDelay = 8;

    private sealed class Zone(string label, int count, DeviceClass group)
    {
        public readonly LightDevice Device = new("virtual-" + label, label, "SIM", count, group);
        public readonly List<(int At, Rgb Color)> Trace = new(2048);
        public volatile int Black = -1;
        public void Record(int at, Rgb color)
        {
            if (Trace.Count == 0 || Trace[^1].Color != color) Trace.Add((at, color));
            Black = color == Rgb.Black ? 1 : 0;
        }
    }

    public OutputPlan Plan(Preferences settings, bool refresh) =>
        plan ?? new([OutputKind.Aura, OutputKind.Ene, OutputKind.Colorful]);

    internal static async Task<int> CheckBlackoutAsync(OutputPlan targets, Preferences settings)
    {
        var bus = new VirtualRig(Stream.Null, targets);
        var connected = new TaskCompletionSource<DeviceReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var router = new OutputRouter(bus, report =>
        {
            // Combined state becomes Ready with the very first bus. Wait for
            // each planned transport so a partial report never proves control.
            if (report.State == ConnectionState.Ready && report.Sources.Count == targets.Kinds.Length &&
                report.Sources.All(s => s.State == ConnectionState.Ready)) connected.TrySetResult(report);
        });
        var command = Automation.Evaluate(settings, DateTime.Now, TimeSpan.Zero, false).ColorAt(0);
        Require(command == Rgb.Black, "Unexpected simulated lights-on request");
        router.Send(settings, command);
        var report = await connected.Task.WaitAsync(TimeSpan.FromSeconds(4));
        bool memory = targets.Kinds.Contains(OutputKind.Ene);
        bool WroteBlack(Zone zone) => zone.Black == (zone.Device.Category == DeviceClass.Memory && !memory ? -1 : 1);
        for (int tries = 0; tries < 200 && !bus._zones.All(WroteBlack); ++tries) await Task.Delay(10);
        Require(bus._zones.All(WroteBlack), "Simulated blackout delivery failed");
        Require(bus._zones.All(zone => zone.Trace.All(entry => entry.Color == Rgb.Black)),
            "Unexpected transient color while acquiring a dark controller");
        Require(report.Devices.Count(d => d.Category == DeviceClass.Memory) == (memory ? 2 : 0),
            "Unexpected simulated memory topology");
        return report.Devices.Count;
    }
    public string? Conflict(OutputKind kind) => null;
    public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<ILightOutput>(settings.Output switch
        {
            OutputKind.Aura => new Writer(this, 0, 4, BoardDelay),
            OutputKind.Ene => new Writer(this, 4, 2, RamDelay),
            OutputKind.Colorful => new Writer(this, 6, 1, 0),
            _ => throw new InvalidOperationException("Unexpected route in virtual session")
        });
    }

    // One independently paced worker per simulated bus. Feed the real packet
    // encoders, then decode the wire colors into seven independent traces.
    private sealed class Writer : ILightOutput
    {
        private readonly VirtualRig _rig;
        private readonly int _start, _delay;
        public IReadOnlyList<LightDevice> Devices { get; }
        public bool IsAvailable => true;
        public bool ReuseWriteDeadline => true;
        public string Description => "Virtual";
        public Writer(VirtualRig rig, int start, int count, int delay)
        {
            _rig = rig;
            _start = start;
            _delay = delay;
            var cadence = new TransferCadence(board: start == 0);
            Devices = rig._zones[start..(start + count)].Select(z => z.Device with { Cadence = cadence }).ToArray();
        }
        public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
        {
            if (_delay > 0) await Task.Delay(_delay, token).ConfigureAwait(false);
            for (int i = 0; i < Devices.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var device = Devices[i];
                var expected = excluded.Contains(device.Id) ? Rgb.Black : color;
                var wire = Encode(_start + i, device.LedCount, expected);
                if (wire != expected) throw new InvalidDataException("Virtual color mismatch");
                _rig._zones[_start + i].Record(_rig.Now, wire);
            }
        }
        private static Rgb Encode(int index, int leds, Rgb color)
        {
            if (index < 4)
            {
                byte channel = index == 0 ? (byte)4 : (byte)(index - 1);
                var zone = new AuraZone(channel, channel, leds);
                Span<byte> packet = stackalloc byte[AuraProtocol.Size];
                for (int at = 0; at < leds;)
                    at += AuraProtocol.Fill(packet, zone, at, color);
                if (packet[2] != (channel | 128) || packet[3] + packet[4] != leds)
                    throw new InvalidDataException("Incomplete ARGB update");
                int tail = 5 + (packet[4] - 1) * 3;
                return new(packet[tail], packet[tail + 1], packet[tail + 2]);
            }
            if (index < 6)
            {
                Span<ulong> fields = stackalloc ulong[9];
                var pixel = new EneTransfer((byte)(index == 4 ? 0x71 : 0x73), EneCommand.Pixel, Color: color);
                for (int j = 0; j < leds; ++j) pixel.Pack(fields);
                return new((byte)(fields[4] >> 8), (byte)(fields[4] >> 24), (byte)(fields[4] >> 16));
            }
            Span<byte> gpu = stackalloc byte[11];
            ColorfulProtocol.Encode(gpu, color);
            return new(gpu[6], gpu[7], gpu[8]);
        }
        public void Dispose() { }
    }

    public bool Present() => true;

    internal enum SwitchAt { WhileWaiting, Veto, BeforeExit, UnknownAtExit, Return, BriefReturn, StillHere }

    // Drive the actual tray handoff with a stalled panel and a synthetic console clock.
    // The display and all seven zones start lit so a late shutdown write is observable.
    internal static async Task SwitchDesktop(Action<bool, string> check, SwitchAt when)
    {
        uint active = 1;
        long now = 0;
        var seat = new ConsoleSeat(1, () => active);
        var rig = new VirtualRig(Stream.Null);
        var panel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var folder = Directory.CreateTempSubdirectory("Luma-Handoff-");
        var settings = new Preferences { Power = true, OffOnExit = true, IdleEnabled = false,
            Screen = new() { Enabled = true, Face = ScreenFace.Clock, Brightness = 85 } };
        var session = new Session(settings, new SettingsStore(folder.FullName), rig, () => TimeSpan.Zero);
        int prompts = 0, exits = 0;
        Luma.Windows.App.DesktopRetirement? handoff = null;
        handoff = new(session, () => seat.ShouldRetire(now), () => seat.Attached,
            () => { prompts++; return panel.Task; }, () => { exits++; handoff!.BeginClose(); });
        try
        {
            session.Start();
            while (rig._panelBlack != 0 || rig._zones.Any(zone => zone.Black != 0)) await Task.Delay(5, deadline.Token);
            var request = handoff.RetireAsync(deadline.Token);
            check(handoff.Pending && prompts == 1 && !await handoff.RetireAsync(deadline.Token),
                $"only one handoff can wait for the panel ({when})");
            bool away = when is SwitchAt.WhileWaiting or SwitchAt.Veto or SwitchAt.Return or SwitchAt.BriefReturn;
            if (away)
            {
                active = 2;
                handoff.CheckDesktop();
                now = 1499;
                handoff.CheckDesktop();
                check(!session.DesktopPaused, "unconfirmed console disconnect preserves the grace period");
                now = 1500;
                handoff.CheckDesktop();
                check(session.DesktopPaused && prompts == 1 && !request.IsCompleted,
                    $"confirmed console loss immediately pauses both outputs during an upgrade ({when})");
                while (Volatile.Read(ref rig._active) != 0) await Task.Delay(5, deadline.Token);
                active = when is SwitchAt.Return or SwitchAt.BriefReturn ? 1u : uint.MaxValue;
                now = 2250;
                handoff.CheckDesktop();
                if (when == SwitchAt.BriefReturn) active = uint.MaxValue;
            }
            // A change after the last heartbeat still vetoes the exit blackout.
            if (when == SwitchAt.BeforeExit) active = 2;
            if (when == SwitchAt.UnknownAtExit) active = uint.MaxValue;
            bool approve = when is not (SwitchAt.Veto or SwitchAt.Return or SwitchAt.BriefReturn);
            panel.SetResult(approve);
            bool done = await request.WaitAsync(deadline.Token);
            check(done == approve && !handoff.Pending && exits == (approve ? 1 : 0) && prompts == 1,
                $"handoff honors the panel decision without a second prompt ({when})");
            if (!approve)
            {
                check(session.DesktopPaused == (when is SwitchAt.Veto or SwitchAt.BriefReturn),
                    "veto resumes only an explicitly reattached console");
                if (when == SwitchAt.BriefReturn)
                {
                    now += 100;
                    handoff.CheckDesktop();
                    check(session.DesktopPaused && rig._connections == 1,
                        "a brief return while the panel was busy cannot resume on a now unknown console");
                    active = 1;
                    handoff.CheckDesktop();
                }
                if (when is SwitchAt.Return or SwitchAt.BriefReturn)
                {
                    while (Volatile.Read(ref rig._active) == 0) await Task.Delay(5, deadline.Token);
                    check(rig._connections == 2, "return restores the display once");
                }
                return;
            }
            await session.DisposeAsync();
            int expected = when == SwitchAt.StillHere ? 1 : 0;
            check(rig._zones.All(zone => zone.Black == expected) && rig._panelBlack == expected && rig._active == 0,
                $"only the attached console can send the final blackout to RGB and LCD ({when})");
        }
        finally
        {
            panel.TrySetResult(false);
            await session.DisposeAsync();
            folder.Delete(true);
        }
    }

    public bool Busy() => false;
    public IScreenPanel Connect(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _active, 1) != 0) throw new IOException("Overlapping screen owners");
        _connections++;
        return this;
    }
    public MonitorSample ReadSensors(bool directCpu)
    {
        int n = Interlocked.Increment(ref _samples);
        return new(48 + n % 10, 12 + 3 * n % 70, 39 + n % 15, 4 + 7 * n % 60, null, false);
    }
    private int _modelReads;
    public byte Model { get { _modelReads++; return 51; } }
    public ScreenTransfer? LastTransfer { get; private set; }
    public void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_active != 1 || frame.Length != TrccProtocol.FrameBytes || frame[4] != 2)
            throw new InvalidDataException("Invalid screen frame");
        int now = Now;
        if (!_last.AsSpan().SequenceEqual(frame))
        {
            captures.Write(frame);
            frame.CopyTo(_last);
            _capture++;
        }
        _lcd.Add((now, _capture));
        LastTransfer = new(51, 0, 32);
        _panelBlack = frame.Slice(TrccProtocol.Header, TrccProtocol.PayloadBytes).IndexOfAnyExcept((byte)0) < 0 ? 1 : 0;
    }
    public void Dispose()
    {
        LastTransfer = null;
        Interlocked.Exchange(ref _active, 0);
    }

    private static string MakeClip(string folder, int frameMs = 125)
    {
        using var file = new FileStream(Path.Combine(folder, "screen.lmc"), FileMode.CreateNew, FileAccess.ReadWrite);
        var writer = new ScreenClip.ClipWriter(file, true, null, default);
        using var frame = new D.Bitmap(320, 240);
        using var g = D.Graphics.FromImage(frame);
        g.SmoothingMode = D.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new D.Pen(D.Color.FromArgb(40, 56, 78), 2);
        using var brush = new D.SolidBrush(D.Color.FromArgb(125, 244, 204));
        using var font = new D.Font("Segoe UI", 24, D.FontStyle.Bold, D.GraphicsUnit.Pixel);
        for (int i = 0; i < 16; ++i)
        {
            g.Clear(D.Color.FromArgb(12, 19, 33));
            g.DrawEllipse(pen, 74, 34, 172, 172);
            double a = Math.Tau * i / 16;
            g.FillEllipse(brush, 149 + (int)(86 * Math.Sin(a)), 109 - (int)(86 * Math.Cos(a)), 22, 22);
            g.DrawString($"{i + 1:00} / 16", font, brush, 117, 103);
            writer.Add(frame, i * frameMs);
        }
        return writer.Finish(16 * frameMs).Hash;
    }
    // A held GIF cell still needs PM51 keep-alives. Count real worker passes
    // at its model query, excluding the one connection label. No polling by
    // the test thread and no extra instrumentation in the shipped worker.
    internal static ScreenSettings HeldFrames(string folder)
    {
        var bus = new VirtualRig(Stream.Null);
        var options = new ScreenSettings
        {
            Face = ScreenFace.Motion, ClipHash = MakeClip(folder, 1000), Enabled = true
        };
        var runtime = new ScreenRuntime(_ => { }, bus);
        try
        {
            runtime.Update(new(options, folder, true, true, false, false, 0, 0, 1));
            Thread.Sleep(5650);
        }
        finally { runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        var packets = bus._lcd;
        Require(bus._connections == 1 && bus._active == 0 && packets.Count >= 19 &&
            bus._samples == 0 && bus._capture == 5 && runtime.Renders == 6, "Held frame playback stalled");
        var largest = packets.Zip(packets.Skip(1), (a, b) => b.At - a.At).Max();
        Console.WriteLine($"held-gif polls={bus._modelReads - 1} frames={packets.Count} changed={runtime.Renders} max-ms={largest}");
        return options;
    }

    private sealed record Stage(string Name, int Start, int Sample, int End, double Core, double WorkingMiB,
        double PrivateMiB, int Reads, int Previews, int Frames, int Repeats, bool Breath, bool Dark,
        long Allocated, double CpuMs, ulong Cycles);
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private async Task Exercise(string folder, bool steady)
    {
        if (steady)
        {
            // Keep the trace itself from growing mid-measurement. The rest
            // of the fixture, including the wire delays, stays identical.
            foreach (var zone in _zones) zone.Trace.EnsureCapacity(4096);
            _lcd.EnsureCapacity(1024);
        }
        var options = new ScreenSettings { Enabled = true, Brightness = 88, FollowPower = true,
            Face = ScreenFace.Monitor, UpdateSeconds = 2 };
        var clip = MakeClip(folder);
        var mint = Scene.Default with { Color = new(137, 255, 202), Brightness = 40, Speed = 16 };
        var prefs = new Preferences { Current = mint, Screen = options, Output = OutputKind.Auto,
            Power = false, OffOnExit = true, IdleMinutes = 1, IdleEnabled = true, LockOff = false };
        var session = new Session(prefs, new SettingsStore(folder), this, () => _idle);
        Require(session.Engine == null && session.DataFolder == folder, "Unisolated session");
        ScreenPreview? previous = null;
        session.ScreenChanged += () =>
        {
            if (session.Screen.Preview is { } preview && preview != previous) _previews++;
            previous = session.Screen.Preview;
        };
        using var process = Process.GetCurrentProcess();
        async Task Hold(string name, int seconds, bool dark, bool breath = false, bool playback = false,
            bool watch = false, bool monitor = false)
        {
            int start = Now;
            int black = dark ? 1 : 0;
            bool Ready() => session.Report.Devices.Count == 7 && session.Screen.Connected &&
                _zones.All(zone => zone.Black == black) && _panelBlack == black;
            while (!Ready() && Now - start < 5000) await Task.Delay(25);
            Require(Ready(), $"{name} did not settle. {session.Report.Message} / {session.Screen.Message}");
            await Task.Delay(steady && breath ? 6000 : 900);
            int reads = _samples, previews = _previews, writes = session.ScreenFrames, repeats = session.ScreenRepeats;
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            ulong cycles = BreathProfile.Cycles(process);
            long before = GC.GetTotalAllocatedBytes(precise: true);
            int sample = Now;
            await Task.Delay(seconds * 1000);
            int end = Now;
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            cycles = BreathProfile.Cycles(process) - cycles;
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            double core = cpuMs * 100 / (end - sample);
            var stage = new Stage(name, start, sample, end, Math.Round(core, 3),
                Math.Round(process.WorkingSet64 / 1048576d, 2), Math.Round(process.PrivateMemorySize64 / 1048576d, 2),
                _samples - reads, _previews - previews, session.ScreenFrames - writes, session.ScreenRepeats - repeats,
                breath, dark, allocated, cpuMs, cycles);
            _stages.Add(stage);
            Console.WriteLine($"{name}: CPU {stage.Core:F3}% of one core, WS {stage.WorkingMiB} MiB, private {stage.PrivateMiB} MiB, " +
                $"LCD {stage.Frames} frames ({stage.Repeats} repeats), sensors {stage.Reads}, previews {stage.Previews}, " +
                $"allocated {allocated} B, CPU {cpuMs:F3} ms, {cycles / (1000d * (end - sample)):F2} MCycles/s");
            Require(Ready() && session.SaveProblem == null && session.State.IsLit != dark, name + ": state changed");
            Require(stage.Frames >= seconds && stage.Frames <= (playback ? 9 : 3) * seconds + 2, name + ": LCD cadence");
            if (monitor) Require(stage.Reads > 0 && stage.Frames > stage.Repeats, name + ": stalled telemetry");
            if (playback) Require(stage.Frames - stage.Repeats >= seconds * 6, name + ": stalled video");
            if (watch) Require(stage.Previews >= seconds * 6 && stage.Frames == stage.Repeats &&
                stage.Frames <= seconds * 2 + 1, name + ": preview/blackout isolation");
            if (dark) Require(stage.Reads == 0 && stage.Frames == stage.Repeats, name + ": unexpected wake");
        }
        try
        {
            session.Start();
            await Hold("启动关灯", 4, true);
            var original = session.Settings;
            session.Downloading = true;
            Require(!session.CanRetire, "Busy session did not veto retirement");
            session.PauseDesktop(true);
            for (int i = 0; i < 200 && (session.Report.State != ConnectionState.Preview || _active != 0); i++)
                await Task.Delay(20);
            Require(_active == 0 && session.Report.Devices.Count == 0 && session.DesktopPaused,
                "Detached desktop still owns transports");
            int writes = _lcd.Count;
            session.Tick(true);
            await Task.Delay(1100);
            Require(_lcd.Count == writes && session.Report.Devices.Count == 0 && session.Settings == original,
                "A paused desktop resumed writes or changed saved settings");
            session.Downloading = false;
            session.PauseDesktop(false);
            await Hold("切回原桌面", 3, true);
            Require(session.CanRetire && _connections == 2 && session.Settings == original,
                "Desktop reconnect changed owner state");
            session.Set(prefs with { Power = true });
            await Hold("常亮与监控", 6, false, monitor: true);
            _idle = TimeSpan.FromMinutes(2);
            session.Tick();
            Require(session.State.Reason == Reason.Idle, "Expected idle");
            await Hold("模拟离席", 3, true);
            _idle = TimeSpan.Zero;
            session.UserActivity();
            Require(session.State.IsLit, "Activity did not restore lighting");
            await Hold("活动恢复", 3, false, monitor: true);
            var now = TimeOnly.FromDateTime(DateTime.Now);
            var off = new ScheduleRule(Guid.NewGuid(), "关灯", true, ScheduleRule.Daily,
                now.AddMinutes(-2), now.AddMinutes(2), null);
            session.Set(session.Settings with { Rules = [off] });
            Require(session.State.Reason == Reason.ScheduledOff, "Expected scheduled blackout");
            await Hold("定时关灯", 3, true);
            var breath = mint with { Effect = Effect.Breathe };
            session.Set(session.Settings with { Rules = [], Current = breath });
            await Hold("呼吸 · 速度 16", steady ? 45 : 18, false, breath: true, monitor: true);
            session.Set(session.Settings with { Current = breath with { Speed = 45 } });
            await Hold("呼吸 · 速度 45", steady ? 45 : 14, false, breath: true, monitor: true);
            session.Set(session.Settings with { Screen = options with { Face = ScreenFace.Motion, ClipHash = clip } });
            await Hold("呼吸与动画", steady ? 30 : 8, false, breath: true, playback: true);
            session.WatchScreen(true);
            session.Set(session.Settings with { Power = false });
            await Hold("熄屏时预览", 5, true, watch: true);
            session.WatchScreen(false);
            session.Set(session.Settings with { Power = true, Screen = options, Current = mint });
            session.ReconnectScreen();
            await Hold("屏幕重连", 4, false, monitor: true);
            session.Set(session.Settings with { SleepAt = DateTimeOffset.Now.AddSeconds(1) });
            await Task.Delay(2200);
            Require(!session.Settings.Power && session.Settings.SleepAt == null, "Sleep timer did not expire");
            await Hold("睡眠定时结束", 4, true);
        }
        finally { await session.DisposeAsync(); }
        Require(_active == 0 && _connections == 3 && _panelBlack == 1 &&
            _zones.All(z => z.Black == 1), "Unexpected reconnect or exit color");
    }

    // Decode the captured portrait wire format after measurement. In this
    // fixture angle is zero and the panel scans the image column by column.
    private string[] Images(out int[] lookup)
    {
        var images = new List<string>();
        var known = new Dictionary<string, int>();
        lookup = new int[_capture + 1];
        var pixels = new byte[TrccProtocol.PixelBytes];
        captures.Position = 0;
        for (int n = 0; n <= _capture; n++)
        {
            captures.ReadExactly(_last);
            if (n == 0) Require(_last.AsSpan(TrccProtocol.Header).IndexOfAnyExcept((byte)0) < 0,
                "The initial screen frame was not black");
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_last));
            if (known.TryGetValue(key, out int old)) { lookup[n] = old; continue; }
            lookup[n] = known[key] = images.Count;
            for (int y = 0; y < 240; y++)
            for (int x = 0; x < 320; x++)
            {
                int p = TrccProtocol.Header + 2 * (x * 240 + 239 - y);
                int word = _last[p] | _last[p + 1] << 8;
                int j = (y * 320 + x) * 4;
                pixels[j] = (byte)((word & 31) * 255 / 31);
                pixels[j + 1] = (byte)(((word >> 5) & 63) * 255 / 63);
                pixels[j + 2] = (byte)((word >> 11) * 255 / 31);
                pixels[j + 3] = 255;
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(320, 240, 96, 96,
                PixelFormats.Bgra32, null, pixels, 320 * 4)));
            using var output = new MemoryStream();
            encoder.Save(output);
            images.Add(Convert.ToBase64String(output.ToArray()));
        }
        return images.ToArray();
    }

    private void Save()
    {
        var gaps = new List<object>();
        foreach (var stage in _stages.Where(s => s.Breath))
        foreach (var zone in _zones)
        {
            var frames = zone.Trace.Where(t => t.At >= stage.Sample && t.At < stage.End).ToArray();
            var ramp = frames.Zip(frames.Skip(1)).Where(t => t.First.Color.G is >= 24 and <= 86 &&
                t.Second.Color.G is >= 24 and <= 86).ToArray();
            Require(ramp.Length >= 8 && frames.All(f => f.Color.G >= 8 && f.Color.G <= 102),
                "Incomplete or unexpected breathing ramp for " + zone.Device.Name);
            var ms = ramp.Select(t => t.Second.At - t.First.At).Order().ToArray();
            var p95 = ms[(95 * ms.Length - 1) / 100];
            var p99 = ms[(99 * ms.Length - 1) / 100];
            var step = ramp.Max(t => Math.Abs(t.Second.Color.G - t.First.Color.G));
            // All channels of this mint fixture are proportional to the same
            // envelope. A stale write cannot legitimately reverse direction
            // in the middle of a ramp, even if it arrives on time.
            int direction = 0, reversals = 0;
            for (int i = 1; i < frames.Length; ++i)
            {
                var a = frames[i - 1].Color;
                var b = frames[i].Color;
                if (a.G is < 24 or > 86 || b.G is < 24 or > 86) { direction = 0; continue; }
                int dr = b.R - a.R, dg = b.G - a.G, db = b.B - a.B;
                int next = Math.Sign(dr + dg + db);
                if (next == 0 || direction * next < 0 || dr * next < 0 || dg * next < 0 || db * next < 0)
                    reversals++;
                direction = next;
            }
            Require(reversals == 0, $"{stage.Name} {zone.Device.Name}: stale color inside ramp");
            gaps.Add(new { stage = stage.Name, zone = zone.Device.Name, p95, p99, max = ms[^1],
                longGaps = ms.Count(t => t >= 100), count = ms.Length, step, reversals });
            if (zone == _zones[3] || zone == _zones[4] || zone == _zones[6])
                Console.WriteLine($"{stage.Name} {zone.Device.Name} p95={p95} ms, p99={p99} ms, max={ms[^1]} ms, >=100 ms {ms.Count(t => t >= 100)}/{ms.Length}, step={step}, reversals={reversals}");
        }
        var images = Images(out int[] lookup);
        // Wait for the writers to finish before inspecting every transition.
        // A flash between the two endpoint assertions must also fail the run.
        foreach (var stage in _stages.Where(s => s.Dark))
        {
            foreach (var zone in _zones)
                Require(zone.Trace.Last(t => t.At <= stage.Sample).Color == Rgb.Black &&
                    zone.Trace.All(t => t.At < stage.Sample || t.At >= stage.End || t.Color == Rgb.Black),
                    stage.Name + ": unexpected non-black output for " + zone.Device.Name);
            Require(_lcd.Where(t => t.At >= stage.Sample && t.At < stage.End).All(t => lookup[t.Frame] == 0),
                stage.Name + ": unexpected non-black LCD frame");
        }
        var report = new
        {
            stages = _stages, gaps, images,
            zones = _zones.Select(z => new { name = z.Device.Name, leds = z.Device.LedCount,
                frames = z.Trace.Select(t => new[] { t.At, t.Color.R, t.Color.G, t.Color.B }) }),
            screen = _lcd.Select(t => new[] { t.At, lookup[t.Frame] }), boardDelay = BoardDelay, ramDelay = RamDelay
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "VirtualRig.html"));
        Require(template.Contains("/*RIG_DATA*/"), "Missing replay placeholder");
        string folder = Directory.CreateDirectory("artifacts/virtual-rig").FullName;
        File.WriteAllText(Path.Combine(folder, "replay.html"), template.Replace("/*RIG_DATA*/", json));
        File.WriteAllText(Path.Combine(folder, "trace.json"), json);
        Console.WriteLine($"PASS  virtual rig, 7 zones, {_stages.Count} stages, {_lcd.Count} LCD writes, {images.Length} unique screens. All off.");
    }

    internal static void Run(bool steady = false)
    {
        var folder = Directory.CreateTempSubdirectory("LumaVirtual-");
        try
        {
            using var captures = new FileStream(Path.Combine(folder.FullName, "frames.bin"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            var rig = new VirtualRig(captures);
            var loop = new DispatcherFrame();
            var task = Dispatcher.CurrentDispatcher.InvokeAsync(() => rig.Exercise(folder.FullName, steady)).Task.Unwrap();
            _ = task.ContinueWith(_ => loop.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(loop);
            task.GetAwaiter().GetResult();
            rig.Save();
        }
        finally { folder.Delete(true); }
    }
}
