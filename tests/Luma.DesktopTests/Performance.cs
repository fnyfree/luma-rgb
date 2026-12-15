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
        return ValueTask.CompletedTask;
    }

    public void Dispose() { }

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
