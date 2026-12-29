using System.Diagnostics;
using Luma.Core;
using Luma.Core.Hardware;

namespace Luma.DesktopTests;

// Drive the real router faster than wall time. Acknowledge every new target
// so a faster result cannot be obtained by overwriting unsent frames. No USB,
// network, discovery, clocks on the GUI thread or real controller handles.
internal sealed class VirtualDelivery : IOutputFactory, IOutputPlanner
{
    private sealed class Writer(bool board) : ILightOutput
    {
        internal readonly AutoResetEvent Sent = new(false);
        internal int Rechecks, Writes;
        private Rgb _last;
        public string Description => "Simulation";
        public bool IsAvailable => true;
        public bool ReuseWriteDeadline => true;
        public bool NeedsWrite { get { Rechecks++; return false; } }
        public IReadOnlyList<LightDevice> Devices { get; } =
        [
            new LightDevice(board ? "board" : "fast", "Simulation", "", 1,
                board ? DeviceClass.Motherboard : DeviceClass.Graphics) { Cadence = new(board) }
        ];

        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _last = color;
            Writes++;
            Sent.Set();
            return ValueTask.CompletedTask;
        }

        public void Expect(Rgb color)
        {
            if (!Sent.WaitOne(3000) || _last != color) throw new InvalidOperationException("Missed virtual target");
        }

        public void Dispose() { }
    }

    private readonly Writer _board = new(true), _fast = new(false);
    public OutputPlan Plan(Preferences settings, bool refresh) => new([OutputKind.Aura, OutputKind.Colorful]);
    public string? Conflict(OutputKind kind) => null;
    public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
        Task.FromResult<ILightOutput>(settings.Output switch
        {
            OutputKind.Aura => _board,
            OutputKind.Colorful => _fast,
            _ => throw new InvalidOperationException("Unexpected transport")
        });

    internal static void Measure()
    {
        var bus = new VirtualDelivery();
        using var first = bus._board.Sent;
        using var second = bus._fast.Sent;
        var router = new OutputRouter(bus, _ => { });
        var settings = new Preferences { Output = OutputKind.Auto };
        void Run(int windows)
        {
            for (int i = 0; i < windows; ++i)
            {
                byte g = (byte)(24 + i % 63);
                var board = new Rgb(20, g, 31);
                for (int k = 0; k < 3; ++k)
                {
                    var fast = new Rgb(20, (byte)(g + k), 31);
                    router.Send(settings, fast, animation: new AnimationSample(Effect.Breathe, board));
                    if (k == 0) bus._board.Expect(board);
                    bus._fast.Expect(fast);
                }
            }
        }
        try
        {
            Run(512);
            const int windows = 8192;
            using var process = Process.GetCurrentProcess();
            int rechecks = bus._board.Rechecks, slow = bus._board.Writes, fast = bus._fast.Writes;
            var cpu = process.TotalProcessorTime;
            long bytes = GC.GetTotalAllocatedBytes(true);
            var at = Stopwatch.GetTimestamp();
            Run(windows);
            var elapsed = Stopwatch.GetElapsedTime(at);
            long delta = GC.GetTotalAllocatedBytes(true) - bytes;
            var used = process.TotalProcessorTime - cpu;
            if (bus._board.Writes - slow != windows || bus._fast.Writes - fast != windows * 3)
                throw new InvalidOperationException("Unexpected output count");
            Console.WriteLine(FormattableString.Invariant(
                $"mixed-delivery n={windows} ns/op={elapsed.TotalNanoseconds / windows:F2} B/op={(double)delta / windows:F2} cpu-ms={used.TotalMilliseconds:F2} board={windows} fast={windows * 3} duplicate-checks={bus._board.Rechecks - rechecks}"));
            router.Send(settings, Rgb.Black);
            bus._board.Expect(Rgb.Black);
            bus._fast.Expect(Rgb.Black);
        }
        finally { router.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}
