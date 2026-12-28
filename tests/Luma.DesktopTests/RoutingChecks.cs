using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using static Luma.Core.OutputKind;

namespace Luma.DesktopTests;

// Exercise the real router and output pumps, without inventory, SDK, USB or driver calls.
internal static class RoutingChecks
{
    private sealed class Clock : TimeProvider
    {
        internal int Tick;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Volatile.Read(ref Tick));
    }

    private sealed class Rig : IOutputFactory, IOutputPlanner
    {
        private readonly object _sync = new();
        private readonly Dictionary<OutputKind, Rgb?> _lights = [];
        private readonly Dictionary<OutputKind, int> _opens = [];
        internal int Plans, Forced;
        internal volatile bool ReserveChroma;
        internal bool Overlap;
        private UsbOwner _filter;

        public string? Conflict(OutputKind kind) => null;

        public OutputPlan Plan(Preferences s, bool refresh)
        {
            Interlocked.Increment(ref Plans);
            if (refresh) Interlocked.Increment(ref Forced);
            var ext = LightingPort.Requested(s, "MPG B850 EDGE TI WIFI (MS-7E62)");
            var state = new OutputFactory.EnvironmentState(false, false, false, false, false)
            {
                OtherUsb = ReserveChroma ? UsbOwner.Chroma : UsbOwner.None
            };
            return OutputFactory.Automatic(state, !s.MysticEnabled, true, true, memory: s.DirectMemory != false,
                steel: s.DirectSteelSeries, extensions: ext, wled: s.WledAddress != null);
        }

        public void Activate(OutputPlan plan)
        {
            lock (_sync)
            {
                var changing = plan.LampOwners ^ _filter;
                if (changing != UsbOwner.None && _lights.ContainsKey(OutputKind.Windows) ||
                    (changing & (UsbOwner.Steel | UsbOwner.SteelExtra)) != 0 && _lights.ContainsKey(SteelSeries))
                    Overlap = true;
                _filter = plan.LampOwners;
            }
        }

        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation)
        {
            var kind = settings.Output;
            lock (_sync)
            {
                if (!_lights.TryAdd(kind, null)) Overlap = true;
                _opens[kind] = _opens.GetValueOrDefault(kind) + 1;
            }
            return Task.FromResult<ILightOutput>(new Port(this, kind));
        }

        internal int Opens(OutputKind kind) { lock (_sync) return _opens.GetValueOrDefault(kind); }

        internal bool All(Rgb color, int count)
        {
            lock (_sync) return count == _lights.Count && _lights.Values.All(c => c == color);
        }

        private sealed class Port(Rig rig, OutputKind kind) : ILightOutput
        {
            public IReadOnlyList<LightDevice> Devices { get; } = [new(kind.ToString(), "Virtual", "", 1)];
            public string Description => "Mock";
            public bool IsAvailable => true;
            public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
            {
                lock (rig._sync) rig._lights[kind] = color;
                return ValueTask.CompletedTask;
            }
            public void Dispose() { lock (rig._sync) rig._lights.Remove(kind); }
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var factory = new Rig();
        var settings = new Preferences { DirectSteelSeries = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var router = new OutputRouter(factory, _ => { }, clock);
        byte n = 0;
        async Task Paint(int count, bool refresh = false)
        {
            var color = new Rgb(++n, 4, 7);
            router.Send(settings, color, refresh);
            while (!factory.All(color, count))
            {
                if (deadline.IsCancellationRequested) throw new Exception($"Partial routing step {n} timed out");
                await Task.Delay(5);
            }
        }

        await Paint(5);
        settings = settings with { DirectUsb = UsbLighting.Nzxt | UsbLighting.Corsair };
        await Paint(7);
        check(factory.Plans == 2 && factory.Forced == 1 && factory.Opens(OutputKind.Windows) == 2 &&
            factory.Opens(SteelSeries) == 1 && factory.Opens(Ene) == 1 && factory.Opens(Colorful) == 1 &&
            factory.Opens(Aura) == 1, "adding USB brands immediately replans and renews only LampArray");
        settings = settings with { CorsairLeds = 112 };
        await Paint(7);
        check(factory.Plans == 2 && factory.Opens(Corsair) == 2 && factory.Opens(Nzxt) == 1 &&
            factory.Opens(OutputKind.Windows) == 2, "a Corsair strip length edit reconnects only its controller");
        settings = settings with { HeaderLeds = 67, Order = ColorOrder.GRB };
        await Paint(7);
        check(factory.Plans == 2 && factory.Opens(Aura) == 2 && factory.Opens(Ene) == 1 &&
            factory.Opens(Colorful) == 1 && factory.Opens(OutputKind.Windows) == 2, "ARGB order and length affect only the Aura stream");
        settings = settings with { DirectSteelSeries = false, DirectUsb = settings.DirectUsb | UsbLighting.SteelExtra };
        await Paint(7);
        check(!factory.Overlap && factory.Opens(OutputKind.Windows) == 3 && factory.Opens(SteelSeries) == 2 &&
            factory.Opens(Ene) == 1 && factory.Opens(Colorful) == 1, "drain both mouse leases before Windows changes ownership");
        factory.ReserveChroma = true;
        Volatile.Write(ref clock.Tick, 4);
        await Paint(7);
        check(factory.Opens(OutputKind.Windows) == 4 && factory.Opens(SteelSeries) == 2 && !factory.Overlap,
            "a new vendor reservation renews LampArray even with an identical list of writers");
        settings = settings with { DirectMemory = false };
        await Paint(6);
        settings = settings with { DirectMemory = true };
        await Paint(7);
        check(factory.Opens(Ene) == 2 && factory.Opens(OutputKind.Windows) == 4 && factory.Opens(Colorful) == 1 &&
            factory.Opens(Aura) == 2, "direct memory can leave and rejoin without disturbing other devices");
        settings = settings with { SdkPort = 6743 };
        await Paint(7);
        check(factory.Opens(OutputKind.Windows) == 4 && factory.Opens(Ene) == 2 && factory.Opens(Aura) == 2 &&
            factory.Opens(Corsair) == 2 && factory.Opens(Colorful) == 1 && factory.Forced == 2,
            "a changed SDK port rechecks the plan without interrupting unrelated direct devices");
        await Paint(7, true);
        check(factory.Opens(OutputKind.Windows) == 5 && factory.Opens(Ene) == 3 && factory.Opens(Aura) == 3 &&
            factory.Opens(Nzxt) == 2 && factory.Opens(Corsair) == 3 && factory.Opens(Colorful) == 2 &&
            factory.Opens(SteelSeries) == 3 && !factory.Overlap, "an explicit reconnect still refreshes all seven writers");
        var extra = Enum.GetValues<UsbLighting>().Aggregate(UsbLighting.None, (mask, flag) => mask | flag);
        factory.ReserveChroma = false;
        settings = (settings with { DirectUsb = extra, UniFans = new(0, 0, 3, 0), WledAddress = "10.0.0.9" }).Validate();
        await Paint(15);
        check(factory.Opens(Mystic) == 1 && factory.Opens(Wled) == 1 && factory.Opens(Kraken) == 1 &&
            factory.Opens(Nzxt) == 2 && factory.Opens(Chroma) == 1 && factory.Opens(SteelSeries) == 3 &&
            factory.Opens(Ene) == 3 && factory.Opens(Colorful) == 2 && !factory.Overlap,
            "fifteen simulated outputs share one intent including every USB extension and LAN");
        int lamps = factory.Opens(OutputKind.Windows);
        settings = settings with { WledAddress = "10.0.0.10" };
        await Paint(15);
        settings = settings with { WledAddress = null };
        await Paint(14);
        check(factory.Opens(Wled) == 2 && factory.Opens(UniHub) == 1 && factory.Opens(OutputKind.Windows) == lamps &&
            factory.Opens(Mystic) == 1 && factory.Opens(Ene) == 3 && !factory.Overlap,
            "changing or deleting a WLED endpoint immediately affects only that sender");
        settings = settings with { UniFans = new(1, 0, 2, 0) };
        await Paint(14);
        check(factory.Opens(UniHub) == 2 && factory.Opens(Kraken) == 1 && factory.Opens(OutputKind.Windows) == lamps &&
            factory.Opens(Corsair) == 3, "a hub port-count edit reconnects only that hub");
        for (int i = 0; i < 10000; i++) router.Send(settings, new Rgb(1, 20, (byte)(i & 255)));
        router.Send(settings, Rgb.Black);
        while (!factory.All(Rgb.Black, 14)) await Task.Delay(5, deadline.Token);
        check(!factory.Overlap && factory.Opens(Ene) == 3 && factory.Opens(Kraken) == 1,
            "after 10000 rapid changes all fourteen remaining writers land on the final blackout");
        router.Send(settings with { Output = Preview }, Rgb.Black);
        while (!factory.All(Rgb.Black, 0)) await Task.Delay(5, deadline.Token);
        check(!factory.Overlap, "preview drains every transport with no duplicate connection");
    }
}
