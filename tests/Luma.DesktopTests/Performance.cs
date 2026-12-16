using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Controls;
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
