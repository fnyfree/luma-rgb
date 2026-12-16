using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// Opt-in measurement. Exercise the real clock, route and queue without touching hardware.
internal sealed class BreathProfile : IOutputFactory, ILightOutput
{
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

    internal static void Run(bool mixed = false, bool board = false)
    {
        var cases = board ? new[] { (40, 45, false), (52, 38, false), (55, 80, false) } :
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
            timer.Tick += (_, _) =>
            {
                process.Refresh();
                if (start == 0)
                {
                    timer.Interval = TimeSpan.FromSeconds(12);
                    cpu = process.TotalProcessorTime;
                    allocations = GC.GetTotalAllocatedBytes();
                    start = Stopwatch.GetTimestamp();
                    return;
                }
                end = Stopwatch.GetTimestamp();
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
            }
            else if (peer != null) Console.WriteLine($"SDK 6 loopback {level}% static {Summary(peer.Modes)}");
            Console.WriteLine($"Breathe {level}% speed {speed} visible={visible}, {Summary(sink._frames)}, " +
                $"CPU {load:P2} of one core, {allocations / elapsed / 1024:F1} KiB/s.");
        }
    }
}
