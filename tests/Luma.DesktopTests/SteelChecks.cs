using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class SteelChecks
{
    private sealed class Port : MemoryStream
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
