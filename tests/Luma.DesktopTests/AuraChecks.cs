using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

/// <summary>Replay HID reports through the real Windows output. No device handles or driver calls.</summary>
internal static class AuraChecks
{
    private sealed class Replay(params byte[][] responses) : MemoryStream
    {
        private readonly Queue<byte[]> _pending = new(responses);
        public List<byte[]> Writes { get; } = [];

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_pending.TryDequeue(out var data)) return ValueTask.FromResult(0);
            data.CopyTo(buffer);
            return ValueTask.FromResult(data.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] Report(byte response)
    {
        var report = new byte[65];
        report[0] = 0xec;
        report[1] = response;
        return report;
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var device = new AuraInterface("simulation", 0x19AF, 0xFF72, 0x00A1, 65, 65, 0);
        check(device.Compatible && !(device with { Usage = 1 }).Compatible &&
            !(device with { OutputSize = 64 }).Compatible && !(device with { Error = 5 }).Compatible,
            "Aura rejects unrelated usage, wrong report length and inaccessible interfaces");
        var shape = new HidShape(device.UsagePage, device.Usage, device.InputSize, device.OutputSize);
        int reads = 0;
        HidShape Probe(string path)
        {
            if (path != device.Path) throw new Exception("Unexpected HID collection");
            reads++;
            return shape;
        }
        check(device.StillPresent(Probe) && (device with { Product = 0x1867 }).StillPresent(Probe) &&
            !(device with { Product = 0xFFFF }).StillPresent(Probe) && reads == 2,
            "Aura and addressable health checks only query the original compatible path");
        check(!device.StillPresent(_ => new(Error: 2)) && !device.StillPresent(_ => shape with { Error = 32 }) &&
            !device.StillPresent(_ => shape with { Output = 64 }) &&
            !device.StillPresent(_ => shape with { Page = 0x01 }) && device.StillPresent(Probe),
            "Aura rechecks unplugged, busy and changed descriptors without caching a fault");
        var firmware = Report(0x02);
        "AULA3-AR32-0309"u8.CopyTo(firmware.AsSpan(2));
        var config = Report(0x30);
        config[6] = 3;
        config[31] = 3;
        var settings = new Preferences { HeaderLeds = 120, Order = ColorOrder.GRB };
        using var stream = new Replay(Report(0x11), firmware, config);
        var ct = CancellationToken.None;
        using (var output = await AuraOutput.HandshakeAsync(device, "Test", stream, settings, ct))
        {
            var packets = stream.Writes;
            check(packets.Count == 2 && packets[0][1] == 0x82 && packets[1][1] == 0xb0 &&
                output.Devices.Count == 4 && output.Description.Contains("AULA3-AR32-0309") &&
                output.Devices.Select(d => d.LedCount).SequenceEqual([3, 120, 120, 120]),
                "Aura handshake tolerates one unrelated report and discovers all four zones");

            var color = new Rgb(13, 96, 32);
            string[] off = [output.Devices[2].Id];
            await output.ApplyAsync(color, off, ct);
            check(packets.Count == 26 && packets[2].Length == 65 &&
                packets[2].AsSpan(0, 5).SequenceEqual(new byte[] { 0xEC, 0x52, 0x53, 0, 1 }) &&
                packets[2].Skip(5).All(b => b == 0),
                "verified 19AF AULA3-AR32 headers initialize the Gen1 stream just before the first write");
            check(packets.All(p => p.Length == 65 && p[0] == 0xec) &&
                packets.Where(p => p[1] == 0x35).Select(p => (int)p[2]).SequenceEqual([3, 0, 1, 2]) &&
                packets.Skip(3).All(p => p[1] == 0x35 || p[1] == 0x40),
                "Aura enters direct mode once per zone, without a flash or shutdown command");
            check(packets[4].AsSpan(2, 6).SequenceEqual(new byte[] { 0x84, 0, 3, 13, 96, 32 }) &&
                packets[6].AsSpan(2, 6).SequenceEqual(new byte[] { 0, 0, 20, 96, 13, 32 }) &&
                packets[11][2] == 0x80 && packets[11][3] == 100 &&
                packets.Skip(13).Take(6).All(p => p.Skip(5).All(b => b == 0)) &&
                packets[25][2] == 0x82 && packets[25][3] == 100,
                "Aura RGB board, GRB strips, excluded zone off and final-packet markers");
            packets.Clear();
            await output.ApplyAsync(color, off, ct);
            check(packets.Count == 0, "unchanged color skips every HID write");
            await output.ApplyAsync(color, [], ct);
            check(packets.Count == 6 && packets.All(p => p[1] == 0x40 && (p[2] & 0x7f) == 1 && p[5] == 96),
                "reenabling one header updates only that header");
            packets.Clear();
            await output.ApplyAsync(color, [], HeaderPhase.Colors, ct);
            check(packets.Count == 18 && packets.All(p => p[1] == 0x40 && (p[2] & 0x7f) < 3) &&
                packets[0].AsSpan(5, 3).SequenceEqual(new byte[] { 0, 112, 0 }) &&
                packets[6].AsSpan(5, 3).SequenceEqual(new byte[] { 112, 0, 0 }) &&
                packets[12].AsSpan(5, 3).SequenceEqual(new byte[] { 0, 0, 112 }),
                "fan identification changes only the three headers and honors GRB");
            packets.Clear();
            await output.ApplyAsync(color, off, HeaderPhase.Colors, ct);
            check(packets.Count == 6 && packets.All(p => (p[2] & 0x7f) == 1 && p.Skip(5).All(x => x == 0)),
                "fan identification never overrides a disabled zone");
            packets.Clear();
            await output.ApplyAsync(color, [], HeaderPhase.Dark, ct);
            check(packets.Count == 12 && packets.All(p => p.Skip(5).All(x => x == 0)),
                "dark phase clears the remaining headers and leaves the board alone");
            packets.Clear();
            await output.ApplyAsync(color, [], ct);
            check(packets.Count == 18 && packets.All(p => p[5] == 96 && p[6] == 13 && p[7] == 32),
                "leaving identification restores a static scene without reconnecting");
            packets.Clear();
            await output.ApplyAsync(Rgb.Black, [], ct);
            check(packets.Count == 19 && packets.All(p => p[1] == 0x40 && p.Skip(5).All(x => x == 0)),
                "master off clears all 363 simulated LEDs");
        }
        check(!stream.CanWrite, "disposal closes the HID transport");
        await Addressable(device, settings, firmware, config, check);
        var layout = AuraProtocol.Parse(firmware, config, 120);
        check(AuraProtocol.HeaderInitialization(0x1AA6, layout) == null &&
            AuraProtocol.HeaderInitialization(0x19AF, layout with { Firmware = "AULA3-AR32-9999" }) == null &&
            AuraProtocol.HeaderInitialization(0x19AF, layout with { Zones = layout.Zones[1..] }) == null,
            "do not issue header initialization on a different PID, firmware or layout");
        check(Session.TestPhase(TimeSpan.Zero) == HeaderPhase.Colors &&
            Session.TestPhase(TimeSpan.FromMilliseconds(29999)) == HeaderPhase.Colors &&
            Session.TestPhase(TimeSpan.FromSeconds(30)) == HeaderPhase.Dark &&
            Session.TestPhase(TimeSpan.FromSeconds(40)) == HeaderPhase.None &&
            Session.TestPhase(TimeSpan.FromHours(24)) == HeaderPhase.None,
            "fan test holds steady colors for 30 seconds and darkness for 10 with no repeat");

        foreach (var input in new[] { new Replay(firmware), new Replay(firmware, Report(0x30)),
            new Replay(Report(9), Report(8), Report(7), Report(6), firmware, config) })
        {
            try
            {
                using var invalid = await AuraOutput.HandshakeAsync(device, "Test", input, settings, ct);
                throw new InvalidOperationException("Invalid reports accepted.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
            check(!input.CanWrite && input.Writes.All(p => p[1] is 0x82 or 0xb0),
                "invalid or incomplete reports cannot trigger lighting writes");
        }

        var canceled = new Replay(firmware, config);
        try
        {
            using var invalid = await AuraOutput.HandshakeAsync(device, "Test", canceled, settings, new(true));
            throw new InvalidOperationException("Cancellation was ignored.");
        }
        catch (OperationCanceledException) { }
        check(!canceled.CanWrite && canceled.Writes.Count == 0, "cancelled handshake closes without issuing queries");
    }

    private static async Task Addressable(AuraInterface main, Preferences settings, byte[] firmware, byte[] board,
        Action<bool, string> check)
    {
        var mode = settings with { Output = OutputKind.AuraAddressable, HeaderLeds = 21 };
        var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
        OutputKind[] Route(OutputFactory.EnvironmentState apps, bool primary = false) =>
            OutputFactory.Automatic(apps, primary, false, false, addressable: true).Kinds;
        check(!settings.DirectAddressable && Route(state).SequenceEqual([OutputKind.AuraAddressable]) &&
            Route(state, true).SequenceEqual([OutputKind.Aura]) &&
            Route(state with { OpenRgb = true }).SequenceEqual([OutputKind.OpenRgb]) &&
            Route(state with { Lighting = true }).SequenceEqual([OutputKind.AuraSdk]),
            "experimental addressable output is independent and yields to existing motherboard and SDK owners");
        var header = Report(0x30);
        header[6] = 2;
        foreach (ushort product in new ushort[] { 0x1867, 0x1872, 0x18A3, 0x18A5 })
        {
            string path = $@"\\?\HID#VID_0b05&PID_{product:X4}&MI_02#private";
            var machine = new Inventory("Test", [], [], false).WithUsb([path], []);
            check(machine.HasAddressable && !machine.Aura && LampOutput.Claimed(path, UsbOwner.Addressable) &&
                !LampOutput.Claimed(path, UsbOwner.Aura | UsbOwner.Steel) && !AuraProtocol.Supported(product),
                $"separate ASUS {product:X4} USB collection is filtered only for its own native route");
            var device = main with { Product = product };
            using var stream = new Replay(firmware, header);
            using var output = await AuraOutput.HandshakeAsync(device, "Test", stream, mode, default);
            string[] excluded = [output.Devices[1].Id];
            await output.ApplyAsync(new(5, 6, 7), excluded, default);
            await output.ApplyAsync(new(5, 6, 7), excluded, default);
            var packets = stream.Writes;
            check(output.Devices.Count == 2 && output.Devices.All(d => d.Category == DeviceClass.Strip) &&
                output.Devices[1].ArgbPort == 2 && packets.Count == 8 &&
                packets[2].AsSpan(0, 6).SequenceEqual(new byte[] { 0xec, 0x3b, 0, 0, 0xff, 0 }) &&
                packets[3].AsSpan(1, 7).SequenceEqual(new byte[] { 0x40, 0, 0, 20, 6, 5, 7 }) &&
                packets[4][2] == 0x80 && packets[4][4] == 1 && packets[5][2] == 1 &&
                packets[7][2] == 0x81 && packets.Skip(6).All(p => p.Skip(5).All(b => b == 0)),
                $"ASUS {product:X4} addressable report mode, GRB ordering, excluded port and unchanged-frame suppression");
            await output.ApplyAsync(Rgb.Black, excluded, default);
            check(packets.Count == 10 && packets.Skip(8).All(p => p[1] == 0x40 && p.Skip(5).All(b => b == 0)) &&
                packets.All(p => p[1] is not (0x35 or 0x52)), "addressable blackout skips all mainboard-only commands");
        }
        var legacy = main with { Product = 0x1867 };
        foreach (var (device, preference, reads) in new[] { (main, mode, 0), (legacy, settings, 0),
            (legacy with { Product = 0x1889 }, mode, 0), (legacy with { Usage = 0 }, mode, 0), (legacy, mode, 2) })
        {
            using var invalid = new Replay(firmware, board);
            try
            {
                using var output = await AuraOutput.HandshakeAsync(device, "Test", invalid, preference, default);
                throw new InvalidOperationException("Accepted mismatched addressable descriptor or layout");
            }
            catch (InvalidDataException) { }
            check(!invalid.CanWrite && invalid.Writes.Count == reads && invalid.Writes.All(p => p[1] is 0x82 or 0xb0),
                "controller family, usage, identity and layout must be validated before mode selection");
        }
    }
}
