using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// Opt-in measurement. Exercise the real clock, route and queue without touching hardware.
internal sealed class BreathProfile : IOutputFactory, ILightOutput
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryProcessCycleTime(nint process, out ulong cycles);

    // Short, low-load measurements can span very few processor-time ticks.
    // Compare cycles on one machine and include the loopback server's work.
    private static ulong Cycles(Process process) => QueryProcessCycleTime(process.Handle, out ulong value)
        ? value : throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

    private readonly List<(long At, byte Value)> _frames = new(1024);
    public IReadOnlyList<LightDevice> Devices { get; } = [new("sink", "Sink", "", 1)];
    public string Description => "Memory sink";
    public bool IsAvailable => true;
    public string? Conflict(OutputKind kind) => null;
    public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
        Task.FromResult<ILightOutput>(this);
    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
    {
        _frames.Add((Stopwatch.GetTimestamp(), color.B));
        return ValueTask.CompletedTask;
    }
    public void Dispose() { }

    // Compare the transfer curves independently of Windows scheduling and USB latency.
    // Normalize the Effects Plugin's sin³ shape to Luma's 8% floor and full period.
    // Both references and the measured Aura layout are linked in docs/HARDWARE.md.
    private static void CompareCurves(Scene scene, int level)
    {
        const int samples = 4096;
        const double window = .083;
        double period = 16 * Math.Pow(.1, (scene.Speed - 1) / 99d);
        int MaximumStep(Func<double, int> at)
        {
            int max = 0;
            for (int i = 0; i < samples; i++)
            {
                double t = period * i / samples;
                max = Math.Max(max, Math.Abs(at(t + window) - at(t)));
            }
            return max;
        }
        int Channel(double value) => scene.Color.Scale(level / 100d * (.08 + .92 * value)).G;
        int cosine = MaximumStep(t => Channel(.5 - .5 * Math.Cos(Math.Tau * t / period)));
        int plugin = MaximumStep(t => Channel(Math.Pow(Math.Abs(Math.Sin(Math.PI * t / period)), 3)));
        int current = MaximumStep(t => Effects.Sample(scene, level, t).G);
        Console.WriteLine($"83 ms max green step ({samples} phases) cosine={cosine}, sin^3={plugin}, current={current}");
    }

    internal static void Run(bool mixed = false, bool board = false)
    {
        var cases = board ? new[] { (40, 45, false), (52, 38, false), (40, 16, false), (55, 80, false) } :
            [(33, 45, false), (52, 38, true), (100, 90, false)];
        foreach (var (level, speed, visible) in cases)
        {
            var settings = new Preferences
            {
                Current = Scene.Default with { Effect = Effect.Breathe, Brightness = level, Speed = speed,
                    Color = board ? new Rgb(137, 255, 202) : Scene.Default.Color },
                IdleEnabled = false, Output = mixed || board ? OutputKind.OpenRgb : OutputKind.Auto
            };
            var sink = new BreathProfile();
            using var peer = mixed || board ? new BreathPeer(sink._frames, board) : null;
            var folder = Directory.CreateTempSubdirectory("luma-breath-");
            var session = new Session(settings, new SettingsStore(folder.FullName), (IOutputFactory?)peer ?? sink);
            var loop = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = default;
            long start = 0, end = 0;
            long allocations = 0;
            ulong cycles = 0;
            timer.Tick += (_, _) =>
            {
                process.Refresh();
                if (start == 0)
                {
                    timer.Interval = TimeSpan.FromSeconds(12);
                    cpu = process.TotalProcessorTime;
                    allocations = GC.GetTotalAllocatedBytes();
                    cycles = Cycles(process);
                    start = Stopwatch.GetTimestamp();
                    return;
                }
                end = Stopwatch.GetTimestamp();
                cycles = Cycles(process) - cycles;
                allocations = GC.GetTotalAllocatedBytes() - allocations;
                cpu = process.TotalProcessorTime - cpu;
                loop.Continue = false;
            };
            try
            {
                session.SetPreviewVisible(visible);
                session.Start();
                timer.Start();
                Dispatcher.PushFrame(loop);
                if (mixed && level == 33)
                {
                    Directory.CreateDirectory("artifacts");
                    File.WriteAllText("artifacts/diagnostic-mixed.log", session.LocalLog(), new System.Text.UTF8Encoding(true));
                }
            }
            finally
            {
                timer.Stop();
                session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
                folder.Delete(true);
            }
            peer?.Finish();
            double elapsed = Stopwatch.GetElapsedTime(start, end).TotalSeconds;
            double load = cpu.TotalSeconds / elapsed;
            string Summary(List<(long At, byte Value)> samples)
            {
                var frames = samples.Where(f => f.At >= start && f.At < end).ToArray();
                // Ignore quantized plateaus at either end of the wave when measuring spacing.
                var ramp = frames.Zip(frames.Skip(1)).Where(pair =>
                    pair.First.Value > 255 * level * .002 && pair.First.Value < 255 * level * .009).ToArray();
                if (ramp.Length < 8) throw new InvalidOperationException("Too few rising/falling samples.");
                var gaps = ramp.Select(pair => Stopwatch.GetElapsedTime(pair.First.At, pair.Second.At).TotalMilliseconds)
                    .Order().ToArray();
                int jump = ramp.Max(pair => Math.Abs(pair.Second.Value - pair.First.Value));
                return $"{frames.Length / elapsed:F1} changes/s, ramp median {gaps[gaps.Length / 2]:F1} ms, " +
                    $"p95 {gaps[(gaps.Length * 95 - 1) / 100]:F1} ms, max {gaps[^1]:F1} ms, " +
                    $">=100 ms {gaps.Count(gap => gap >= 100)}/{gaps.Length}, max step {jump}";
            }
            if (board)
            {
                Console.WriteLine($"SDK 6 loopback {level}% speed {speed} header 3 {Summary(peer!.Board)}");
                Console.WriteLine($"RAM 2 {Summary(peer.SecondRam)}");
                Console.WriteLine($"GPU {Summary(peer.Gpu)}");
                CompareCurves(settings.Current, level);
            }
            else if (peer != null) Console.WriteLine($"SDK 6 loopback {level}% static {Summary(peer.Modes)}");
            Console.WriteLine($"Breathe {level}% speed {speed} visible={visible}, {Summary(sink._frames)}, " +
                $"CPU {load:P2} of one core, {cycles / elapsed / 1e6:F2} MCycles/s, {allocations / elapsed / 1024:F1} KiB/s.");
        }
    }
}
