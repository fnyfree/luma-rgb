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
        internal bool Asleep, Disconnected;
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
            else buffer.Span[1] = 0x61;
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
            .All(pid => !SteelSeriesUsb.Direct(pid)), "Rival, wired, Aerox 9, Apex and unknown devices stay on their own routes");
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
}
