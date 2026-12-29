using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Controls;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

/// <summary>Opt-in tray profile. Uses the production dispatch loop with a memory sink, never hardware.</summary>
internal sealed class Performance : IOutputFactory, ILightOutput
{
    private int _writes;
    private long _lastColor;
    internal int Writes => Volatile.Read(ref _writes);
    private AutoResetEvent? _written;
    private TaskCompletionSource<ILightOutput>? _pending;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IReadOnlyList<LightDevice> Devices { get; } = [new("simulated", "Simulated LED strip", "In memory", 120)];
    public string Description => "Memory sink";
    public bool IsAvailable => true;
    public string? Conflict(OutputKind kind) => null;
    public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation)
    {
        _started.TrySetResult();
        return _pending?.Task.WaitAsync(cancellation) ?? Task.FromResult<ILightOutput>(this);
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        Interlocked.Increment(ref _writes);
        Interlocked.Exchange(ref _lastColor, color.R | color.G << 8 | color.B << 16);
        _written?.Set();
        return ValueTask.CompletedTask;
    }

    public void Dispose() { }

    // Explicit, metadata-only comparison. No RGB transport, device name or path output.
    internal static void ComparePolling()
    {
        var port = AuraHid.Enumerate().FirstOrDefault(d => d.Compatible);
        if (port == null) throw new IOException("No compatible Aura motherboard interface.");
        bool All() => AuraHid.Enumerate().Any(d => d.Compatible && d.Path == port.Path);
        bool One() => port.StillPresent(AuraHid.Shape);
        void Measure(string label, Func<bool> probe)
        {
            const int count = 32;
            var elapsed = new long[count];
            if (!probe()) throw new IOException("Interface unavailable.");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; ++i)
            {
                long start = Stopwatch.GetTimestamp();
                if (!probe()) throw new IOException("Device changed during measurement.");
                elapsed[i] = Stopwatch.GetTimestamp() - start;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Array.Sort(elapsed);
            Console.WriteLine($"{label} ({count} checks): median {elapsed[15] * 1e6 / Stopwatch.Frequency:F1} us, " +
                $"p95 {elapsed[30] * 1e6 / Stopwatch.Frequency:F1} us, {bytes / count} B/check");
        }
        Measure("Full scan", All);
        Measure("Connected interface", One);
        Measure("Connected interface", One);
        Measure("Full scan", All);
    }

    internal static void TrayAnimation(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("luma-clock-");
        using var signal = new AutoResetEvent(false);
        var sink = new Performance { _written = signal };
        var settings = new Preferences
        {
            Current = Scene.Default with { Effect = Effect.Spectrum, Brightness = 40, Speed = 16 },
            OffOnExit = true, IdleEnabled = false
        };
        var session = new Session(settings, new SettingsStore(folder.FullName), sink);
        var loop = new DispatcherFrame();
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) => loop.Continue = false;
        session.DevicesChanged += () =>
        {
            if (session.Report.State == ConnectionState.Ready) loop.Continue = false;
        };
        bool WaitForColors(int count, bool lit)
        {
            var elapsed = Stopwatch.StartNew();
            long last = -1;
            while (count > 0 && elapsed.ElapsedMilliseconds < 3000)
            {
                if (!signal.WaitOne(500)) continue;
                long current = Interlocked.Read(ref sink._lastColor);
                if (last != current && (current != 0) == lit) { count--; last = current; }
            }
            return count == 0;
        }
        try
        {
            session.Start();
            timeout.Start();
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            // Deliberately do not pump the dispatcher again. Color changes must
            // survive UI stalls, but a manual blackout must cancel future ticks.
            check(session.Report.State == ConnectionState.Ready && WaitForColors(5, true),
                "hidden animation continues during a blocked tray dispatcher");
            session.SetPreviewVisible(true);
            check(WaitForColors(6, true), "visible preview cannot stall the hardware clock on a blocked dispatcher");
            var log = session.LocalLog();
            check(session.Report.Sources.Single().Activity is { Writes: >= 9 } && log.Contains("间隔 P95") &&
                log.Contains("写入耗时 P95") && log.Split("已写入").Length <= 3,
                "live timing summaries update without adding a journal event for every color");
            session.SetPreviewVisible(false);
            session.TogglePower();
            check(WaitForColors(1, false) && !signal.WaitOne(300) && Interlocked.Read(ref sink._lastColor) == 0,
                "a manual blackout supersedes all pending animation ticks");
            session.SetPreviewVisible(true);
            session.TogglePower();
            session.SetPreviewVisible(false);
            check(WaitForColors(4, true), "closing the preview hands animation back to the tray");
        }
        finally
        {
            timeout.Stop();
            session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            folder.Delete(true);
        }
        signal.Reset();
        check(Interlocked.Read(ref sink._lastColor) == 0 && !signal.WaitOne(200),
            "animated exit sends a final blackout with no subsequent writes");
    }

    internal static void ExitDuringConnection(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("luma-exit-");
        try
        {
            var settings = new Preferences { IdleEnabled = false, OffOnExit = true };
            var sink = new Performance { _pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var session = new Session(settings, new SettingsStore(folder.FullName), sink);
            session.Start();
            sink._started.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            session.Edit(Scene.Default with { Brightness = 45 });
            var closing = session.DisposeAsync().AsTask();
            sink._pending.SetResult(sink);
            closing.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            check(sink._writes == 1 && sink._lastColor == 0, "exit during connection sends only black when requested");
            var reloaded = new SettingsStore(folder.FullName).Load();
            check(reloaded.Notice == null && reloaded.Settings.Current.Brightness == 45 && reloaded.Settings.Power,
                "exit flushes a pending edit and keeps the next startup scene");
        }
        finally
        {
            foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
            folder.Delete();
        }
    }

    // Isolate CPU-side vector recording. This excludes the compositor, GPU and actual display.
    internal static void Draw()
    {
        var preview = new RigPreview();
        var visual = new System.Windows.Media.DrawingVisual();
        void Frame(int n)
        {
            preview.Color = Rgb.FromHsv(n * 1.5, .8, .75);
            using var dc = visual.RenderOpen();
            preview.Paint(dc, 847, 205);
        }

        for (int i = 0; i < 32; i++) Frame(i);
        var watch = Stopwatch.StartNew();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        const int frames = 240;
        for (int i = 0; i < frames; i++) Frame(i);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        watch.Stop();
        Console.WriteLine($"Recorded {frames} color frames, {watch.Elapsed.TotalMilliseconds / frames:F3} ms/frame, " +
            $"{bytes / 1024d / frames:F1} KiB/frame on the UI thread.");
        allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        for (int i = 0; i < frames; i++) preview.Color = Rgb.FromHsv(i * 1.5, .8, .75);
        watch.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Console.WriteLine($"Recolored {frames} retained frames, {watch.Elapsed.TotalMilliseconds / frames:F3} ms/frame, " +
            $"{bytes / 1024d / frames:F1} KiB/frame on the UI thread.");
        GC.KeepAlive(visual);
        MeasureBreath(847, 205);
        MeasureBreath(1694, 410);

        // Exercise the wire encoder separately from rendering, decoding and USB.
        var pixels = new byte[TrccProtocol.PixelBytes];
        new Random(51).NextBytes(pixels);
        var packet = new byte[TrccProtocol.FrameBytes];
        for (int i = 0; i < 32; i++) TrccProtocol.Encode(pixels, packet, 0, 88);
        allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        for (int i = 0; i < frames; i++) TrccProtocol.Encode(pixels, packet, i % 4 * 90, i % 100 + 1);
        watch.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Console.WriteLine($"Packed {frames} RGB565 frames, {watch.Elapsed.TotalMilliseconds / frames:F3} ms/frame, " +
            $"{bytes} managed bytes total, no USB.");
        // Separate the first batch (which may still be tiering) from sustained
        // playback. Repeat each rotation, then the same interleaved workload.
        for (int i = 0; i < 1920; i++) TrccProtocol.Encode(pixels, packet, i % 4 * 90, i % 100 + 1);
        const int batch = 640;
        var times = new double[9];
        foreach (int angle in new[] { 0, 90, 180, 270, -1 })
        {
            allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int run = 0; run < times.Length; run++)
            {
                watch.Restart();
                for (int i = 0; i < batch; i++)
                    TrccProtocol.Encode(pixels, packet, angle < 0 ? i % 4 * 90 : angle, i % 100 + 1);
                watch.Stop();
                times[run] = watch.Elapsed.TotalMicroseconds / batch;
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Array.Sort(times);
            string rotation = angle < 0 ? "mixed" : $"{angle} deg";
            Console.WriteLine($"RGB565 {rotation} (AVX2={System.Runtime.Intrinsics.X86.Avx2.IsSupported}): " +
                $"median {times[4]:F2} us/frame over 9 x {batch}, {bytes} managed bytes total, no USB.");
        }
    }

    private static void MeasureBreath(int width, int height)
    {
        var preview = new RigPreview();
        preview.Measure(new System.Windows.Size(width, height));
        preview.Arrange(new System.Windows.Rect(0, 0, width, height));
        var scene = Scene.Default with { Effect = Effect.Breathe, Color = new Rgb(137, 255, 202) };
        var state = new LightingState(scene, 40, Reason.Manual, null);
        var colors = Enumerable.Range(0, 160).Select(i =>
            scene.Color.Scale((9 + Math.Abs(i - 80)) / 255d)).ToArray();
        foreach (var color in colors) preview.Display(color, state, false);
        if (!preview.UsingLayers) throw new Exception("Breathing artwork did not warm up.");
        var times = new double[9];
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            foreach (var color in colors) preview.Display(color, state, false);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / colors.Length;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        Array.Sort(times);
        Console.WriteLine($"Breathing {width}x{height}: median {times[4]:F2} us/frame over 9 x {colors.Length}, " +
            $"{bytes / (double)(times.Length * colors.Length):F1} B/frame, UI thread only.");
        // Compare full output between implementations on the same machine,
        // including the rounded corners and the last partial strip.
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        byte[] frame = new byte[width * height * 4];
        var target = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var visual = new System.Windows.Media.DrawingVisual();
        foreach (var color in colors.Take(81))
        {
            preview.Display(color, state, false);
            using (var dc = visual.RenderOpen()) preview.Paint(dc, width, height);
            target.Clear();
            target.Render(visual);
            target.CopyPixels(frame, width * 4, 0);
            hash.AppendData(frame);
        }
        Console.WriteLine($"Breathing {width}x{height} pixels (81 frames): {Convert.ToHexString(hash.GetHashAndReset())}");
    }

    // Explicit opt-in only. Exercise the actual Explorer notification area with a bounded
    // lifetime and an isolated session. Never open hardware, load user settings or start a child.
    internal static void TrayCheck()
    {
        var session = new Session(new Preferences { Output = OutputKind.Preview });
        var loop = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var clock = Stopwatch.StartNew();
        int clicks = 0, tick = 0;
        void Open() => Console.WriteLine($"Activation {++clicks} after {clock.Elapsed.TotalSeconds:F1} s");
        using var tray = new Tray(session, Open, () => loop.Continue = false);
        timer.Tick += (_, _) =>
        {
            if (++tick == 3) session.TogglePower();
            if (tick is 1 or 4 or 10 or 20 or 30 or 40)
                Console.WriteLine($"Shell {tick}s, registered={tray.Registered}, located={tray.Located}, error={tray.LastError}");
            if (tick == 10 && !tray.Registered) loop.Continue = false;
            if (tick >= 45) loop.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(loop);
        timer.Stop();
        if (!tray.Registered) throw new InvalidOperationException("Explorer did not accept the icon.");
        tray.Dispose();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"Tray removed, located={tray.Located}, activations={clicks}.");
    }

    internal static void Run()
    {
        Theme.Apply(Appearance.Dark);
        var folder = Directory.CreateTempSubdirectory("luma-profile-");
        var sink = new Performance();
        var settings = new Preferences { IdleEnabled = false, OffOnExit = true, Theme = Appearance.Dark };
        var session = new Session(settings, new SettingsStore(folder.FullName), sink);
        using var tray = new Tray(session, () => { }, () => { }, visible: false);
        using var process = Process.GetCurrentProcess();
        var frame = new DispatcherFrame();
        int stage = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        TimeSpan cpu = default;
        long allocated = 0;
        var watch = new Stopwatch();
        int writes = 0;
        void Begin()
        {
            process.Refresh();
            cpu = process.TotalProcessorTime;
            allocated = GC.GetTotalAllocatedBytes();
            writes = sink._writes;
            watch.Restart();
        }
        void Log(string state)
        {
            process.Refresh();
            var total = watch.Elapsed.TotalSeconds;
            var duty = (process.TotalProcessorTime - cpu).TotalSeconds / total;
            var memory = process.PrivateMemorySize64 / 1048576d;
            Console.WriteLine($"{state}: {total:F1} s, CPU {duty:P2} of one core, private {memory:F1} MiB, " +
                $"allocation {(GC.GetTotalAllocatedBytes() - allocated) / total / 1024:F1} KiB/s, writes {sink._writes - writes}.");
        }
        timer.Tick += (_, _) =>
        {
            switch (stage++)
            {
                case 0:
                    Console.WriteLine($"First connection: {sink._writes} write(s)");
                    Begin();
                    timer.Interval = TimeSpan.FromSeconds(15);
                    break;
                case 1:
                    Log("Static");
                    Begin();
                    session.Edit(settings.Presets[1].Scene);
                    break;
                case 2:
                    Log("Fade");
                    Begin();
                    session.TogglePower();
                    timer.Interval = TimeSpan.FromSeconds(5);
                    break;
                case 3:
                    Log("Off");
                    timer.Stop();
                    frame.Continue = false;
                    break;
            }
        };
        session.Start();
        timer.Start();
        Dispatcher.PushFrame(frame);
        var closing = Stopwatch.StartNew();
        session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Console.WriteLine($"Shutdown finished in {closing.ElapsedMilliseconds} ms.");
        if (sink._lastColor != 0 || sink._writes < 30 || new SettingsStore(folder.FullName).Load().Settings.Power)
            throw new InvalidOperationException("The simulated output did not finish in the expected state.");
        foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
        folder.Delete();
    }
}
