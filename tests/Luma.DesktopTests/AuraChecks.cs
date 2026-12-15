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
}
