using System.Diagnostics;
using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// The timed loops never open Windows devices. Time here is cost per operation,
// not a prediction of process CPU usage or of USB latency. Run --virtual-rig
// separately for wall-clock playback, transfer timing and working set.
internal static class VirtualPerformance
{
    internal static void Run()
    {
        var start = new DateTime(2026, 12, 21, 12, 30, 0);
        // Same synthetic inventory every run. Never enumerate the host.
        string[] processes = Enumerable.Range(0, 512).Select(i => (i % 71) switch
        {
            0 => "OpenRGB.exe", 1 => "iCUE.exe", 2 => "LEDKeeper2.exe", 3 => "Razer Synapse.exe",
            4 => "lghub_agent.exe", 5 => "steelseriesgg.exe", 6 => "NZXT CAM.exe",
            _ => (char)('a' + i % 26) + "task-" + (i % 2 == 0 ? "helper-" : "") + i + ".exe"
        }).ToArray();
        Measure("conflicts-512", 8192, _ =>
        {
            var match = new ControllerSnapshot.Matches();
            for (int i = 0; i < processes.Length; i++) match.Add(processes[i], i + 1);
            var found = match.Apps;
            if (!found.OpenRgb || !found.SteelSeries || !found.MysticLight || !found.OtherMemory)
                throw new InvalidOperationException("Missing synthetic owner");
            return (int)found.OtherUsb;
        });
        var prefs = new Preferences { Power = false, Screen = new() { Enabled = true, FollowPower = true } };
        var rules = Enumerable.Range(0, Preferences.MaxRules).Select(i =>
            new ScheduleRule(new Guid(i + 1, 0, 0, new byte[8]), "slot", true,
                i % 2 == 0 ? ScheduleRule.Weekdays : ScheduleRule.Daily,
                new(i * 7 % 24, i * 3 % 60), new((i * 7 + 4) % 24, i * 5 % 60),
                prefs.Presets[i % prefs.Presets.Length].Id)).ToArray();
        var times = Enumerable.Range(0, 256).Select(i => start.AddMinutes(i * 41)).ToArray();
        foreach (var count in new[] { 2, 12, Preferences.MaxRules })
        {
            var settings = prefs with { Rules = rules[..count] };
            settings.Validate();
            Measure($"schedule-{count}", 8192, i => Automation.NextChange(settings, times[i & 255])?.Ticks ?? 0);
        }
        var full = prefs with { Rules = rules, Power = true };
        Measure("evaluate-48", 500000, i =>
            Automation.Evaluate(full, times[i & 255], TimeSpan.Zero, false).Level);
        var scene = Scene.Default with { Effect = Effect.Breathe, Speed = 16, Brightness = 40 };
        var min = Effects.Interval(scene, scene.Brightness);
        Measure("breath-window", 500000, i =>
        {
            double phase = i * .045;
            var color = Effects.Sample(scene, 40, phase);
            var board = Effects.Sample(scene, 40, phase + .043);
            return color.G + board.G + Effects.BreathSlices(scene, 40, phase, min, 86);
        });
        VirtualDelivery.Measure();

        var folder = Directory.CreateTempSubdirectory("Luma-Perf-");
        try
        {
            MeasureMonitor(folder.FullName, PanelFormat.Classic, 512);
            MeasureMonitor(folder.FullName, PanelFormat.Wide, 96);
            MeasureCache(folder.FullName, VirtualRig.HeldFrames(folder.FullName));
            var session = new Session(prefs, new SettingsStore(folder.FullName),
                new VirtualRig(Stream.Null), () => TimeSpan.Zero);
            try
            {
                if (session.Engine != null || session.DataFolder != folder.FullName)
                    throw new InvalidOperationException("Unexpected environment.");
                session.Start();
                Measure("dark-tick", 100000, _ =>
                {
                    session.Tick();
                    return (int)session.State.Reason;
                });
                if (session.State.IsLit) throw new InvalidOperationException("Expected dark virtual tray.");
            }
            finally { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        finally { folder.Delete(true); }

        // No UI, elevation or real tray. The requester and responder use a
        // random namespace in the same process. Measure coordination overhead
        // alone, excluding any hardware teardown and owner startup.
        HandoffTimes(false).GetAwaiter().GetResult();
        HandoffTimes(true).GetAwaiter().GetResult();
    }

    private static void MeasureCache(string folder, ScreenSettings options)
    {
        using var clip = new ScreenClip(folder, options.ClipHash!);
        using var background = new ScreenRenderer.Background();
        using var encoder = new ScreenPackets();
        var pixels = new byte[TrccProtocol.PixelBytes];
        var loop = new ScreenRuntime.LoopPackets(options, clip.Info.Count);
        var references = new byte[clip.Info.Count][];
        for (int i = 0; i < references.Length; ++i)
        {
            ScreenRenderer.RenderPixels(options, default, default, folder, clip, i, background, pixels);
            var data = encoder.Encode(PanelFormat.Classic, loop.TakeBuffer(), pixels, 0, options.Brightness);
            references[i] = data.ToArray();
            loop.Store(i, data, PanelFormat.Classic);
        }
        for (int i = references.Length - 1; i >= 0; --i)
            if (!references[i].AsSpan().SequenceEqual(loop.Get(i))) throw new Exception("GIF cache changed a wire byte");
        const int count = 4096;
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        int check = 0;
        for (int i = 0; i < count; ++i) check += loop.Get(i % references.Length)![i % TrccProtocol.FrameBytes];
        var elapsed = Stopwatch.GetElapsedTime(start);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        int original = references.Length * TrccProtocol.FrameBytes;
        if (!loop.Complete || loop.RetainedBytes >= original || allocated != 0) throw new Exception("Ineffective GIF cache");
        Console.WriteLine(FormattableString.Invariant(
            $"loop-cache n={count} raw={original} retained={loop.RetainedBytes} ns/op={elapsed.TotalNanoseconds / count:F2} allocated={allocated} check={check}"));
    }

    private static void MeasureMonitor(string folder, PanelFormat format, int count)
    {
        var options = new ScreenSettings { Face = ScreenFace.Monitor };
        var stamp = new DateTime(2026, 12, 21, 10, 23, 0);
        using var background = new ScreenRenderer.Background();
        var pixels = new byte[TrccPanel.PixelBytes(format)];
        Measure($"monitor-{format}", count, i =>
        {
            var reading = new MonitorSample(45 + i % 60, i % 101, 46 + i % 50, (i * 3) % 101, null, false);
            ScreenRenderer.RenderPixels(options, reading, stamp.AddSeconds(i * 2), folder,
                null, -1, background, pixels, format);
            return pixels[(i * 451 % (pixels.Length / 4)) * 4];
        });
    }

    private static void Measure(string name, int n, Func<int, long> operation)
    {
        for (int i = 0; i < Math.Min(n, 2048); i++) operation(i);
        using var process = Process.GetCurrentProcess();
        long result = 0;
        var cpu = process.TotalProcessorTime;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long t = Stopwatch.GetTimestamp();
        for (int i = 0; i < n; i++) result = unchecked(result + operation(i));
        var elapsed = Stopwatch.GetElapsedTime(t);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var used = process.TotalProcessorTime - cpu;
        Console.WriteLine(FormattableString.Invariant(
            $"{name} n={n} ns/op={elapsed.TotalNanoseconds / n:F2} B/op={(double)bytes / n:F2} cpu-ms={used.TotalMilliseconds:F2} check={result}"));
    }

    private static async Task HandoffTimes(bool busy)
    {
        double[] samples = new double[21];
        for (int i = -1; i < samples.Length; i++)
        {
            string name = $@"Local\Luma-Perf-{Guid.NewGuid():N}";
            using var owner = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
            if (!first) throw new InvalidOperationException("Already owned");
            using var gate = UpdateGate.Listen(name, () =>
            {
                if (!busy) owner.Dispose();
                return Task.FromResult(!busy);
            }) ?? throw new InvalidOperationException("Missing listener");
            long t = Stopwatch.GetTimestamp();
            var outcome = await UpdateGate.PrepareAsync(name, 2000);
            double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (outcome != (busy ? Handoff.Busy : Handoff.Ready)) throw new Exception(outcome.ToString());
            if (i >= 0) samples[i] = ms;
        }
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"handoff-{(busy ? "busy" : "ready")} n={samples.Length} median-ms={samples[10]:F3} p95-ms={samples[19]:F3}"));
    }
}
