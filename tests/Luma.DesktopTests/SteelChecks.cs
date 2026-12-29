using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class SteelChecks
{
    internal sealed class Port : MemoryStream
    {
        internal readonly List<byte[]> Sent = [];
        internal int Reads;
        internal bool Asleep, Disconnected, WrongAck;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Sent.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Disconnected) return ValueTask.FromResult(0);
            buffer.Span.Clear();
            Reads++;
            if (Asleep || Reads % 2 == 1)
            {
                buffer.Span[1] = 0x40;
                buffer.Span[2] = 0xFF;
            }
            else buffer.Span[1] = WrongAck ? (byte)0x61 : Sent[^1][1];
            return ValueTask.FromResult(buffer.Length);
        }
    }

    // Both receivers are present. Use the production selection and report
    // paths, replacing only HID enumeration, metadata and open with memory.
    private sealed class Mice : IOutputFactory, IOutputPlanner
    {
        private static readonly string[] Paths =
            [@"\\?\HID#VID_1038&PID_1838&MI_03#original", @"\\?\HID#VID_1038&PID_1830&MI_03#extra"];
        internal readonly Port Original = new(), Extra = new();
        internal int Opens;
        private UsbOwner _owners;
        public string? Conflict(OutputKind kind) => null;
        public void Activate(OutputPlan plan) => _owners = plan.LampOwners;
        public OutputPlan Plan(Preferences settings, bool refresh) =>
            OutputFactory.Manual(new(false, false, false, false, false), settings.Output, false);

        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            Opens++;
            if (settings.Output != OutputKind.SteelSeries) throw new Exception("Unexpected route");
            var shape = new HidShape(0xFFC0, 1, 65, 65);
            var (_, product) = SteelOutput.SelectInterface(settings, _owners, Paths, _ => shape, token);
            return Task.FromResult<ILightOutput>(new SteelOutput(product, shape, product == 0x1838 ? Original : Extra));
        }
    }

    internal static void Assignments(Action<bool, string> verify)
    {
        const UsbOwner both = UsbOwner.Steel | UsbOwner.SteelExtra;
        UsbOwner[] choices = [UsbOwner.Steel, UsbOwner.SteelExtra, both];
        UsbOwner[] allocations = [UsbOwner.None, .. choices];
        var shape = new HidShape(0xFFC0, 1, 65, 65);
        int cases = 0, accepted = 0;
        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            ushort id = (ushort)i;
            if (!SteelSeriesUsb.Native(id)) continue;
            var family = SteelSeriesUsb.Direct(id) ? UsbOwner.Steel : UsbOwner.SteelExtra;
            string path = $@"\\?\HID#VID_1038&PID_{id:X4}&MI_03#mouse";
            foreach (var choice in choices)
            foreach (var assigned in allocations)
            {
                var prefs = new Preferences { Output = OutputKind.SteelSeries, DirectSteelSeries = choice.HasFlag(UsbOwner.Steel),
                    DirectUsb = choice.HasFlag(UsbOwner.SteelExtra) ? UsbLighting.SteelExtra : UsbLighting.None };
                bool allowed = (family & choice & assigned) != 0;
                int probes = 0;
                ushort? selected = null;
                try
                {
                    selected = SteelOutput.SelectInterface(prefs, assigned, [path], _ => { probes++; return shape; }, default).Product;
                }
                catch (OutputIOException e) when (e.Problem == OutputProblem.NoDevices) { }
                if (probes != (allowed ? 1 : 0) || selected != (allowed ? id : (ushort?)null))
                    throw new Exception($"Steel assignment mismatch for {id:X4}, choice={choice}, plan={assigned}");
                cases++;
                if (selected != null) accepted++;
            }
        }
        verify(cases == 192 && accepted == 64, "Steel lease requires opt-in and assignment across 16 models and 192 combinations");

        const string a = @"\\?\HID#VID_1038&PID_1838&MI_03#original";
        const string b = @"\\?\HID#VID_1038&PID_1830&MI_03#extra";
        var enabled = new Preferences { Output = OutputKind.SteelSeries, DirectSteelSeries = true, DirectUsb = UsbLighting.SteelExtra };
        int rejected = 0;
        foreach (var assigned in choices)
        foreach (var paths in new[] { new[] { a, b }, new[] { b, a } })
        {
            try
            {
                SteelOutput.SelectInterface(enabled, assigned, paths, p => LampOutput.Claimed(p, assigned)
                    ? shape : throw new Exception("Unassigned mouse probed"), default);
                throw new Exception("Ambiguous receiver selected");
            }
            catch (OutputIOException e) when (e.Problem == (assigned == both ? OutputProblem.Protocol : OutputProblem.NoDevices))
            {
                rejected++;
            }
        }
        verify(rejected == 6, "Steel lease rejects two enabled receivers in either order before opening one");
    }

    internal static async Task Recovery(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("Luma-Mice-");
        var configured = new Preferences { Output = OutputKind.SteelSeries, DirectUsb = UsbLighting.SteelExtra };
        async Task Replay(Preferences settings, ushort? expected, string title)
        {
            var mice = new Mice();
            var ready = new TaskCompletionSource<ConnectionState>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var router = new OutputRouter(mice, r =>
            {
                if (r.State != ConnectionState.Searching) ready.TrySetResult(r.State);
            }))
            {
                router.Send(settings, new(0x2A, 0x57, 0x99));
                var state = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                router.Send(settings, Rgb.Black);
                if (expected != null && state != ConnectionState.Ready) throw new Exception("No receiver connected");
            }
            bool Matches(ushort product, Port port)
            {
                if (expected != product) return port.Sent.Count == 0;
                int zones = SteelSeriesUsb.Zones(product);
                if (port.Sent.Count != zones * 2) return false;
                for (int i = 0; i < port.Sent.Count; i++)
                {
                    var packet = new byte[SteelSeriesUsb.ReportSize];
                    SteelSeriesUsb.ZoneColor(packet, product, i % zones, i < zones ? new(0x2A, 0x57, 0x99) : Rgb.Black);
                    if (!port.Sent[i].SequenceEqual(packet)) return false;
                }
                return true;
            }
            verify(mice.Opens == (expected == null ? 0 : 1) && Matches(0x1838, mice.Original) && Matches(0x1830, mice.Extra),
                $"{title} (opens={mice.Opens}, original packets={mice.Original.Sent.Count}, extra packets={mice.Extra.Sent.Count})");
        }

        try
        {
            var store = new SettingsStore(folder.FullName);
            store.Save(configured);
            await Replay(store.Load().Settings, 0x1830, "an intact extra-only profile colors and blacks out only the extra mouse");
            store.Save(configured with { Output = OutputKind.Preview, DirectUsb = UsbLighting.None });
            File.WriteAllText(store.FilePath, "{");
            var restored = new SettingsStore(folder.FullName);
            var recovered = restored.Load();
            await Replay(recovered.Settings, null, "restoring an extra-only backup cannot redirect any command to the original mouse");
            verify(recovered.Settings.Output == OutputKind.Preview && recovered.Settings.DirectUsb == UsbLighting.None &&
                recovered.Notice?.Contains("赛睿") == true, "recovery asks for mouse confirmation in preview");
            restored.Save(recovered.Settings);
            await Replay(new SettingsStore(folder.FullName).Load().Settings, null, "the next launch still opens neither receiver");
            await Replay(configured with { DirectUsb = UsbLighting.None }, 0x1838, "legacy manual selection still uses the original receiver");
            await Replay(configured, 0x1830, "explicit reselection re-enables only the extra receiver");
        }
        finally { folder.Delete(true); }
    }

    internal static void Run(Action<bool, string> verify)
    {
        var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
        verify(!new Preferences().DirectSteelSeries &&
            !OutputFactory.Automatic(state, true, true, true).Kinds.Contains(OutputKind.SteelSeries) &&
            OutputFactory.Automatic(state, true, false, true, steel: true).Kinds.SequenceEqual(
                new[] { OutputKind.Aura, OutputKind.Windows, OutputKind.SteelSeries }) &&
            !OutputFactory.Automatic(state with { OpenRgb = true }, true, false, true, steel: true)
                .Kinds.Contains(OutputKind.SteelSeries) &&
            !OutputFactory.Automatic(state with { Lighting = true }, true, false, true, steel: true)
                .Kinds.Contains(OutputKind.SteelSeries), "native receiver is off by default and yields to SDK owners");

        const string path = @"\\?\HID#VID_1038&PID_1838&MI_03&Col01#private";
        var shape = new HidShape(0xFFC0, 1, 65, 65);
        verify(SteelOutput.Suitable(shape) && SteelOutput.Candidate(path) && LampOutput.Claimed(path, UsbOwner.Steel) &&
            !LampOutput.Claimed(path.Replace("1838", "1830"), UsbOwner.Steel) &&
            !SteelOutput.Candidate(path.Replace("MI_03", "MI_02")) &&
            !SteelOutput.Candidate(path.Replace("MI_03", "MI_030")) &&
            !SteelOutput.Candidate(path.Replace("&MI_03", "").Replace("private", "&MI_03")) &&
            !SteelOutput.Candidate(path.Replace("1038", "9999")) &&
            !SteelOutput.Suitable(shape with { Input = 64 }) && !SteelOutput.Suitable(shape with { Output = 64 }) &&
            !SteelOutput.Suitable(shape with { Page = 1 }) && !SteelOutput.Suitable(shape with { Usage = 2 }) &&
            !SteelOutput.Suitable(shape with { Error = 5 }),
            "native Aerox requires exact interface, vendor page, usage and report sizes");
        verify(new ushort[] { 0x1830, 0x183A, 0x185A, 0x1858, 0x1644, 0x1632, 0xffff }
            .All(pid => !SteelSeriesUsb.Direct(pid)), "the original Aerox option cannot take ownership of other mouse layouts");
        verify(new ushort[] { 0x1824, 0x184C, 0x1644, 0x1632, 0xffff }
            .All(pid => !SteelSeriesUsb.Native(pid) && SteelSeriesUsb.Zones(pid) == 0),
            "wired Rival, Apex and unknown layouts never enter the direct mouse path");
        CheckOtherMice(verify, shape);
        foreach (var pid in new ushort[] { 0x1838, 0x1878, 0x1890, 0x1852, 0x185C, 0x1860 })
        {
            using var port = new Port();
            using var receiver = new SteelOutput(pid, shape, port);
            var device = receiver.Devices.Single();
            bool clean = port.Sent.Count == 0 && SteelSeriesUsb.CanResend(device);
            void Send(Rgb rgb, params string[] excluded) =>
                receiver.ApplyAsync(rgb, excluded, default).AsTask().GetAwaiter().GetResult();
            var blue = new Rgb(3, 17, 233);
            Send(blue);
            Send(blue);
            verify(clean && port.Sent.Count == 3 && port.Reads == 6 &&
                port.Sent.Select((packet, index) => packet.Length == 65 &&
                    packet.Take(7).SequenceEqual(new byte[] { 0, 0x61, 1, (byte)index, 3, 17, 233 }) &&
                    packet.Skip(7).All(x => x == 0)).All(x => x),
                $"1038:{pid:X4} simulated three-zone volatile RGB, status interleaving and deduplication");
            if (!receiver.RequestReceiverRefresh() || !((ILightOutput)receiver).NeedsWrite) throw new Exception();
            Send(blue);
            Send(blue, device.Id);
            receiver.RequestReceiverRefresh();
            Send(blue, device.Id);
            if (receiver.NeedsWrite || port.Sent.Count != 9 || port.Sent.Skip(6).Any(p => p.Skip(4).Any(v => v != 0)))
                throw new Exception("Muted receiver replayed a color.");
            port.Asleep = true;
            try { Send(blue); throw new Exception("Missing acknowledgement accepted."); }
            catch (OutputIOException error) when (error.Problem == OutputProblem.ReceiverAsleep) { }
            verify(device.Command!.Read() == new CommandValue(CommandKind.Color, Rgb.Black),
                "An unacknowledged transfer cannot replace the last accepted receiver command");
            if (port.Sent.Count != 10) throw new Exception("Sent remaining zones after a missing acknowledgement.");
            port.Asleep = false;
            Send(Rgb.Black);
            port.Disconnected = true;
            try { Send(blue); throw new Exception("Unplugged receiver accepted."); }
            catch (EndOfStreamException) { }
            receiver.Dispose();
            if (receiver.RequestReceiverRefresh() || port.CanWrite) throw new Exception("Stale receiver.");
        }
        verify(!SteelSeriesUsb.ColorAcknowledged(new byte[] { 0, 0x61 }) &&
            !SteelSeriesUsb.ColorAcknowledged(new byte[65]),
            "receiver rejects short echoes, unrelated input and missing acknowledgement");
    }

    private static void CheckOtherMice(Action<bool, string> verify, HidShape shape)
    {
        var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
        var optedIn = new Preferences().SetUsb(UsbLighting.SteelExtra, true);
        var mask = LightingPort.Requested(optedIn, "");
        var plan = OutputFactory.Automatic(state, false, false, true, extensions: mask);
        verify(mask == UsbOwner.SteelExtra && plan.LampOwners == mask &&
            plan.Kinds.SequenceEqual([OutputKind.Windows, OutputKind.SteelSeries]) &&
            OutputFactory.Automatic(state, false, false, true, steel: true, extensions: mask)
                .Kinds.Count(k => k == OutputKind.SteelSeries) == 1,
            "both mouse opt-ins share one connection and reserve only matching LampArray devices");
        var color = new Rgb(9, 73, 162);
        foreach (ushort pid in new ushort[] { 0x1830, 0x1858, 0x1836, 0x1850, 0x183A, 0x187A,
            0x1854, 0x185E, 0x1862, 0x185A })
        {
            string path = $@"\\?\hid#vid_1038&pid_{pid:X4}&mi_03#private";
            if (!LampOutput.Claimed(path, mask) || LampOutput.Claimed(path, UsbOwner.Steel) ||
                LightingPort.Present([path], mask) != mask ||
                LightingPort.Present([path.Replace("mi_03", "mi_02")], mask) != 0 ||
                SteelOutput.Candidate(path) || !SteelOutput.Candidate(path, false, true))
                throw new Exception("Mouse reservation mismatch");
            using var port = new Port();
            using var output = new SteelOutput(pid, shape, port);
            var device = output.Devices.Single();
            bool radio = pid is 0x1830 or 0x1858;
            int packets = pid switch { 0x1830 => 1, 0x1858 or 0x185A or 0x1850 => 4, _ => 3 };
            void Send(Rgb rgb) => output.ApplyAsync(rgb, [], default).AsTask().GetAwaiter().GetResult();
            Send(color);
            Send(color);
            verify(device.LedCount == packets && device.SteelSeriesProduct == pid && port.Sent.Count == packets &&
                port.Reads == (radio ? 2 * packets : 0) && SteelSeriesUsb.CanResend(device) == radio &&
                output.RequestReceiverRefresh() == radio, $"1038:{pid:X4} correct wired/radio transport and zone count");
            for (int i = 0; i < packets; i++)
            {
                var expected = new byte[65];
                int offset = 4;
                if (pid == 0x1830) { expected[1] = 0x53; expected[2] = 1; offset = 3; }
                else if (i == 3) { expected[1] = radio ? (byte)0x66 : (byte)0x26; expected[2] = 1; }
                else if (pid is 0x1836 or 0x1850)
                {
                    expected[1] = 0x21;
                    expected[2] = new byte[] { 1, 2, 4 }[i];
                    offset = new[] { 3, 6, 9 }[i];
                }
                else
                {
                    expected[1] = radio ? (byte)0x61 : (byte)0x21;
                    expected[2] = 1;
                    expected[3] = (byte)i;
                }
                expected[offset] = 9;
                expected[offset + 1] = 73;
                expected[offset + 2] = 162;
                if (!port.Sent[i].SequenceEqual(expected)) throw new Exception("Mouse RGB offset");
            }
            Send(Rgb.Black);
            if (port.Sent.Count != packets * 2 || port.Sent.Skip(packets).Any(p => p.AsSpan(4).IndexOfAnyExcept((byte)0) >= 0 ||
                pid is 0x1830 or 0x1850 or 0x1836 && p[3] != 0)) throw new Exception("Mouse blackout");
        }
        using var wrong = new Port { WrongAck = true };
        using var rival = new SteelOutput(0x1830, shape, wrong);
        try { rival.ApplyAsync(color, [], default).AsTask().GetAwaiter().GetResult(); throw new Exception("Wrong radio echo accepted"); }
        catch (OutputIOException error) when (error.Problem == OutputProblem.ReceiverAsleep) { }
        verify(wrong.Reads == 8 && wrong.Sent.Count == 1 && rival.Devices[0].Command?.Read().Kind == CommandKind.None,
            "Rival rejects an Aerox acknowledgement and cancels before success");
    }
}
