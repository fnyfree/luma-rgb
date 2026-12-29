using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

// Block a real protocol's synchronous call, never a device handle. A cancelled
// driver may still be using the report until that call physically returns.
internal static class FeatureChecks
{
    private const string Board = "MPG B850 EDGE TI WIFI (MS-7E62)";

    private sealed class Port : ChromaOutput.IPort, MysticOutput.IPort, IFusionHid, WootingOutput.IPort
    {
        private readonly ChromaChecks.Port _pad = new(0x0C04);
        private readonly ControllerChecks.MysticPort _msi = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Resume = new();
        internal int Cancelled, Extra, Disposals;
        internal bool Cooperative;
        private void Block()
        {
            if (!Entered.TrySetResult()) Interlocked.Increment(ref Extra);
            if (!Resume.Wait(10000)) throw new TimeoutException("Fixture was not released");
        }

        public void CancelFeature()
        {
            Interlocked.Increment(ref Cancelled);
            if (Cooperative) Resume.Set();
        }

        HidShape ChromaOutput.IPort.Shape => _pad.Shape;
        public void Send(byte[] data) => _pad.Send(data);
        public void Read(byte[] data) { Block(); _pad.Read(data); }
        HidShape MysticOutput.IPort.Shape => _msi.Shape;
        public void ReadLayout(byte[] data) => _msi.ReadLayout(data);
        public void SendPixels(byte[] data) { Block(); _msi.SendPixels(data); }
        public void Set(byte[] data) { if (Entered.Task.IsCompleted) Extra++; }
        public void Get(byte[] data) => Block();
        public void SendFeature(byte[] data) => Block();
        public ValueTask<int> Read(byte[] data, CancellationToken token) => throw new Exception("Unexpected read");
        public ValueTask Write(byte[] data, CancellationToken token) => throw new Exception("Unexpected write");
        public void Dispose() { Interlocked.Increment(ref Disposals); Closed.TrySetResult(); }
    }

    private sealed class Factory(OutputKind kind) : IOutputFactory, IOutputPlanner
    {
        internal readonly Preferences Automatic = new()
        {
            DirectFusion = kind == OutputKind.Fusion,
            DirectUsb = kind switch
            {
                OutputKind.Mystic => UsbLighting.Mystic,
                OutputKind.Chroma => UsbLighting.Chroma,
                OutputKind.Wooting => UsbLighting.Wooting,
                _ => UsbLighting.None
            }
        };
        internal readonly Port First = new();
        internal int Opens, Overlap;
        internal readonly TaskCompletionSource Other = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<Rgb> Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Conflict(OutputKind output) => null;
        public OutputPlan Plan(Preferences settings, bool refresh)
        {
            var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
            return settings.Output == OutputKind.Auto
                ? OutputFactory.Automatic(state, board: false, gpu: true, lamps: false,
                    fusion: settings.DirectFusion, extensions: LightingPort.Requested(settings, Board))
                : OutputFactory.Manual(state, settings.Output, false);
        }

        public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            if (settings.Output == OutputKind.Colorful)
                return new Light(c => { if (c == Rgb.Black) Other.TrySetResult(); });
            if (Interlocked.Increment(ref Opens) != 1)
            {
                if (!First.Closed.Task.IsCompleted) Interlocked.Increment(ref Overlap);
                return new Light(c => { if (settings.Output == kind) Next.TrySetResult(c); });
            }
            return settings.Output switch
            {
                OutputKind.Mystic => MysticOutput.Handshake(Board, First, token),
                OutputKind.Chroma => await ChromaOutput.HandshakeAsync(
                    [@"\\?\HID#VID_1532&PID_0C04&MI_00#pad"], _ => new(1, 2, 9, 0, 91), (_, _) => First, token),
                OutputKind.Fusion => FusionOutput.Handshake(0x5702, First, token),
                OutputKind.Wooting => await WootingOutput.OpenAsync(0x1400, First, token),
                _ => throw new Exception("Unexpected transport")
            };
        }

        private sealed class Light(Action<Rgb> write) : ILightOutput
        {
            public IReadOnlyList<LightDevice> Devices { get; } = [new("light", "Mock", "", 1)];
            public bool IsAvailable => true;
            public string Description => "Virtual";
            public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
            {
                write(color);
                return ValueTask.CompletedTask;
            }
            public void Dispose() { }
        }
    }

    internal static async Task Switch(Action<bool, string> check, OutputKind kind)
    {
        var factory = new Factory(kind);
        var port = factory.First;
        port.Cooperative = kind == OutputKind.Fusion;
        DeviceReport last = DeviceReport.Searching;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        await using var router = new OutputRouter(factory, report => Volatile.Write(ref last, report));
        var prefs = factory.Automatic;
        try
        {
            router.Send(prefs, new(4, 5, 6));
            await port.Entered.Task.WaitAsync(limit.Token);
            router.Send(prefs with { Output = OutputKind.Colorful }, Rgb.Black);
            await factory.Other.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check(port.Cancelled == 1 && port.Closed.Task.IsCompleted == port.Cooperative,
                $"{kind} cancels once without closing a busy handle or delaying an independent output");
            if (!port.Cooperative)
            {
                foreach (var target in new[] { kind, OutputKind.Windows, OutputKind.OpenRgb })
                {
                    router.Send(target == kind ? prefs : prefs with { Output = target }, Rgb.Black);
                    SourceStatus? current;
                    while ((current = Volatile.Read(ref last).Sources.FirstOrDefault(s => s.Kind == target &&
                        s.State is ConnectionState.Paused or ConnectionState.Ready)) == null)
                        await Task.Delay(5, limit.Token);
                    check(factory.Opens == 1 && current.State == ConnectionState.Paused,
                        $"{kind} still owns its collection during a switch to {target}");
                }
                try
                {
                    using var pause = await router.PauseAsync("fixture", limit.Token);
                    throw new Exception("An external scan was allowed during pending IO");
                }
                catch (DeviceBusyException) { }
                router.Send(prefs with { Output = OutputKind.Preview }, Rgb.Black);
                while (Volatile.Read(ref last).State != ConnectionState.Preview) await Task.Delay(5, limit.Token);
            }
        }
        finally { port.Resume.Set(); }
        await port.Closed.Task.WaitAsync(limit.Token);
        while (true)
        {
            try { using var hold = await router.PauseAsync("fixture", limit.Token); break; }
            catch (DeviceBusyException) { await Task.Delay(5, limit.Token); }
        }
        router.Send(prefs, Rgb.Black, refresh: true);
        check(await factory.Next.Task.WaitAsync(limit.Token) == Rgb.Black && factory.Opens == 2 && factory.Overlap == 0 &&
            port.Disposals == 1 && port.Extra == 0, $"{kind} releases once and the replacement uses the latest intent");
    }

    internal static async Task Exit(Action<bool, string> check)
    {
        var factory = new Factory(OutputKind.Mystic);
        var port = factory.First;
        var router = new OutputRouter(factory, _ => { });
        var prefs = factory.Automatic;
        router.Send(prefs, new(4, 5, 6));
        await port.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        router.Send(prefs, Rgb.Black);
        Task stop = router.DisposeAsync().AsTask();
        try
        {
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            check(port.Cancelled == 1 && port.Disposals == 0, "shutdown is bounded while the driver owns the buffer");
        }
        finally { port.Resume.Set(); }
        await port.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check(port.Disposals == 1 && port.Extra == 0 && factory.Opens == 1,
            "a late feature completion cannot revive a queued frame after exit");
    }

    internal static async Task Deadline(Action<bool, string> check, OutputKind kind)
    {
        var factory = new Factory(kind);
        var port = factory.First;
        port.Cooperative = true;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        DeviceReport last = DeviceReport.Searching;
        await using var router = new OutputRouter(factory, report => Volatile.Write(ref last, report));
        try
        {
            router.Send(factory.Automatic, new(3, 6, 9));
            await port.Entered.Task.WaitAsync(limit.Token);
            // No switch or shutdown. The live transfer's own deadline must fire.
            await port.Closed.Task.WaitAsync(limit.Token);
            while (!Volatile.Read(ref last).Sources.Any(s => s.Kind == kind && s.State == ConnectionState.Unavailable))
                await Task.Delay(5, limit.Token);
            check(port.Cancelled == 1 && port.Disposals == 1 && port.Extra == 0 && factory.Opens == 1,
                $"{kind} native transfer observes its own deadline without an exit request");
            router.Send(factory.Automatic, Rgb.Black, refresh: true);
            check(await factory.Next.Task.WaitAsync(limit.Token) == Rgb.Black && factory.Overlap == 0,
                $"{kind} reconnects after a cancelled transfer without replaying stale data");
        }
        finally { port.Resume.Set(); }
    }
}
