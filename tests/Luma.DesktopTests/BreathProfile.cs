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
    internal static ulong Cycles(Process process) => QueryProcessCycleTime(process.Handle, out ulong value)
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

    // Run real Session, OutputClock, router, output workers and cadence measurements.
    // Only the three device endpoints are simulated. Nothing opens a USB handle,
    // an SDK connection or the real screen. Task.Delay is a minimum, not a guarantee.
    private sealed class Independent(List<(long At, byte Value)> fast, int boardMs, int memoryMs)
        : IOutputFactory, IOutputPlanner
    {
        internal readonly List<(long At, byte Value)> Board = new(1024), Memory = new(1024);
        public OutputPlan Plan(Preferences settings, bool refresh) =>
            new([OutputKind.Aura, OutputKind.Ene, OutputKind.Colorful]);
        public string? Conflict(OutputKind kind) => null;
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
            Task.FromResult<ILightOutput>(settings.Output switch
            {
                OutputKind.Aura => new Target(Board, boardMs, DeviceClass.Motherboard),
                OutputKind.Ene => new Target(Memory, memoryMs, DeviceClass.Memory),
                OutputKind.Colorful => new Target(fast, 0, DeviceClass.Graphics),
                _ => throw new InvalidOperationException()
            });

        private sealed class Target(List<(long At, byte Value)> values, int delay, DeviceClass group) : ILightOutput
        {
            public IReadOnlyList<LightDevice> Devices { get; } =
                [new(group.ToString(), "simulation", "", 1, group)
                    { Cadence = new(board: group == DeviceClass.Motherboard) }];
            public string Description => "Simulated writer";
            public bool ReuseWriteDeadline => true;
            public bool IsAvailable => true;
            public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
            {
                if (delay > 0) await Task.Delay(delay, token).ConfigureAwait(false);
                values.Add((Stopwatch.GetTimestamp(), color.G));
            }
            public void Dispose() { }
        }
    }

    internal static void Run(bool mixed = false, bool board = false, bool native = false)
    {
        var cases = native ? new[] { (40, 45, false), (40, 45, false), (40, 45, false) } :
            board ? [(40, 45, false), (52, 38, false), (40, 16, false), (55, 80, false)] :
            [(33, 45, false), (52, 38, true), (100, 90, false)];
        int scenario = 0;
        foreach (var (level, speed, visible) in cases)
        {
            int boardMs = scenario == 1 ? 70 : 0, memoryMs = scenario == 2 ? 70 : 0;
            scenario++;
            var settings = new Preferences
            {
                Current = Scene.Default with { Effect = Effect.Breathe, Brightness = level, Speed = speed,
                    Color = board || native ? new Rgb(137, 255, 202) : Scene.Default.Color },
                IdleEnabled = false, Output = mixed || board ? OutputKind.OpenRgb : OutputKind.Auto
            };
            var sink = new BreathProfile();
            var independent = native ? new Independent(sink._frames, boardMs, memoryMs) : null;
            using var peer = mixed || board ? new BreathPeer(sink._frames, board) : null;
            var folder = Directory.CreateTempSubdirectory("luma-breath-");
            var session = new Session(settings, new SettingsStore(folder.FullName), independent ?? (IOutputFactory?)peer ?? sink);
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
            if (independent != null)
            {
                Console.WriteLine($"Native simulation (board {boardMs} ms, memory {memoryMs} ms, GPU 0 ms minimum)");
                Console.WriteLine($"Board {Summary(independent.Board)}");
                Console.WriteLine($"RAM {Summary(independent.Memory)}");
                Console.Write("GPU ");
            }
            else if (board)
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
