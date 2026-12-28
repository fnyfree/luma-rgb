using System.Buffers.Binary;
using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using Command = Luma.Core.Hardware.WootingProtocol.Command;

namespace Luma.DesktopTests;

internal static class MatrixChecks
{
    private sealed class Board : WootingOutput.IPort
    {
        internal readonly List<byte[]> Features = [], Colors = [];
        internal bool Disposed, BadInit, Busy;

        public void CancelFeature() { }
        public void SendFeature(byte[] data)
        {
            if (Disposed) throw new Exception();
            Features.Add(data.ToArray());
        }
        public ValueTask<int> Read(byte[] reply, CancellationToken token)
        {
            if (Disposed) throw new Exception();
            token.ThrowIfCancellationRequested();
            var command = (Command)Features[^1][3];
            reply[0] = 1;
            reply[1] = 0xD1;
            reply[2] = 0xDA;
            reply[3] = (byte)command;
            reply[4] = (byte)(Busy || BadInit && command == Command.StartRgb ? 0x66 : 0x88);
            reply[5] = (byte)(command == Command.Inspect ? 7 : 0);
            return ValueTask.FromResult(reply.Length);
        }

        public ValueTask Write(byte[] matrix, CancellationToken token)
        {
            if (Disposed) throw new Exception();
            token.ThrowIfCancellationRequested();
            Colors.Add(matrix.ToArray());
            return ValueTask.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class Bank : MemoryStream
    {
        internal int FailAt;
        internal readonly List<byte[]> Writes = [];
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (FailAt == Writes.Count + 1) throw new IOException();
            Writes.Add(data.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var rgb = new Rgb(0xF9, 0xA7, 0x13);
        var shape = new HidShape(0xFF55, 1, 2047, 2047, 8);
        check(HidProfile.Wooting.Matches(shape) && !HidProfile.Wooting.Matches(shape with { Page = 1 }) &&
            !HidProfile.Wooting.Matches(shape with { Page = 0x1337 }) &&
            !HidProfile.Wooting.Matches(shape with { Output = 255 }) &&
            !HidProfile.Wooting.Matches(shape with { Feature = 0 }) &&
            !WootingProtocol.Supported(0x1500) && !WootingProtocol.Supported(0x1403) &&
            !WootingProtocol.Supported(0xFF01), "Wooting requires the large vendor collection and an RGB model");
        var board = new Board();
        using (var output = await WootingOutput.OpenAsync(0x1400, board, default))
        {
            check(board.Features.Count == 1 && board.Features[0].SequenceEqual(new byte[] { 1, 209, 218, 19, 0, 0, 0, 0 }) &&
                board.Colors.Count == 0, "Wooting connection reads configuration without setting a color");
            await output.ApplyAsync(rgb, [], default);
            await output.ApplyAsync(new Rgb(0xF8, 0xA4, 0x10), [], default);
            byte[] packet = board.Colors.Single();
            check(board.Features.Count == 2 && board.Features[1].SequenceEqual(new byte[] { 1, 209, 218, 33, 0, 0, 0, 0 }) &&
                packet.Length == 2047 && packet.AsSpan(0, 4).SequenceEqual(new byte[] { 5, 209, 218, 11 }) &&
                Enumerable.Range(0, 126).All(i => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4 + 2 * i)) == 0xFD22) &&
                packet.AsSpan(256).IndexOfAnyExcept((byte)0) < 0, "one 6 × 21 RGB565 matrix and no resend for identical quantized colors");
            await output.ApplyAsync(rgb, [output.Devices[0].Id], default);
            check(board.Colors.Count == 2 && board.Colors[1].AsSpan(4).IndexOfAnyExcept((byte)0) < 0 &&
                board.Features.Count == 2, "muted Wooting zone sends a zero matrix without writing profiles");
        }
        check(board.Disposed && board.Colors.Count == 2 && board.Features.Count == 2,
            "keyboard release sends no commands that could relight a black device");
        var invalid = new Board { Busy = true };
        try { using var fail = await WootingOutput.OpenAsync(0x1320, invalid, default); throw new Exception(); }
        catch (OutputIOException) { }
        var busy = new Board { BadInit = true };
        using (var keyboard = await WootingOutput.OpenAsync(0x1320, busy, default))
        {
            try { await keyboard.ApplyAsync(rgb, [], default); throw new Exception(); }
            catch (OutputIOException) { }
        }
        check(invalid.Disposed && invalid.Colors.Count == 0 && busy.Disposed && busy.Colors.Count == 0 &&
            !WootingProtocol.Matches([1, 209, 218, 19, 136, 7, 0], Command.Inspect) &&
            !WootingProtocol.Matches([1, 209, 218, 19, 136, 0, 0], Command.StartRgb) &&
            !WootingProtocol.Matches([1, 209, 218, 33, 136, 0, 1], Command.StartRgb),
            "busy, stale, malformed or truncated Wooting handshakes never reach the matrix");

        const string path = @"\\?\hid#vid_0CF2&pid_A105&mi_01#private-device";
        var profile = new HidShape(0xFF72, 0xA1, 65, 353);
        check(LightingPort.Present([path], UsbOwner.UniHub) == UsbOwner.UniHub &&
            LightingPort.Present([path.Replace("mi_01", "mi_00")], UsbOwner.UniHub) == 0 &&
            HidProfile.UniHub.Matches(profile) && !HidProfile.UniHub.Matches(profile with { Output = 65 }) &&
            !HidProfile.UniHub.Matches(profile with { Usage = 0 }) && !UniHubProtocol.Supported(0xA102) &&
            !UniHubProtocol.Supported(0xA104), "SL V2 excludes Infinity, AL, incorrect interface and short descriptors");
        var settings = new Preferences { DirectUsb = UsbLighting.UniHub };
        try { settings.Validate(); throw new Exception("empty hub was allowed"); }
        catch (InvalidDataException) { }
        try { (settings with { UniFans = new(7, 0, 0, 0) }).Validate(); throw new Exception("oversize chain was allowed"); }
        catch (InvalidDataException) { }
        var layout = new UniFanLayout(0, 1, 0, 6);
        var merged = PanelHost.Merge(new Preferences { Power = false }, new(), settings with { UniFans = layout });
        check(!merged.Validate().Power && merged.UniFans == layout && merged.DirectUsb == UsbLighting.UniHub,
            "fan layout survives a concurrent tray power edit and empty or oversize hubs are rejected");
        var bank = new Bank();
        using (var hub = UniHubOutput.Open(0xA105, layout, bank))
        {
            check(hub.Devices.Count == 2 && hub.Devices[0].LedCount == 16 && hub.Devices[1].LedCount == 96 &&
                bank.Writes.Count == 0, "only the two explicitly populated ports appear before any I/O");
            await hub.ApplyAsync(rgb, [], default);
            await hub.ApplyAsync(rgb, [], default);
            var sent = bank.Writes;
            check(sent.Count == 6 && sent.All(p => p.Length == 353 && p[0] == 0xE0) &&
                sent[0].AsSpan(1, 3).SequenceEqual(new byte[] { 16, 96, 17 }) &&
                sent[3].AsSpan(1, 3).SequenceEqual(new byte[] { 16, 96, 54 }) &&
                sent[1][1] == 0x31 && sent[4][1] == 0x33 && sent[2][1] == 0x11 && sent[5][1] == 0x13 &&
                sent[1].AsSpan(2, 3).SequenceEqual(new byte[] { 0xF9, 0x13, 0xA7 }) &&
                sent[1].AsSpan(50).IndexOfAnyExcept((byte)0) < 0 && sent[4].AsSpan(290).IndexOfAnyExcept((byte)0) < 0 &&
                sent[2][2] == 1 && sent[2].AsSpan(3).IndexOfAnyExcept((byte)0) < 0,
                "SL V2 emits start, RBG and static commits only, with no repeated frames or PWM commands");
            await hub.ApplyAsync(rgb, [hub.Devices[1].Id], default);
            check(sent.Count == 9 && sent[7][1] == 0x33 && sent[7].AsSpan(2).IndexOfAnyExcept((byte)0) < 0,
                "muting a six-fan port leaves the other chain untouched");
            bank.FailAt = 11;
            try { await hub.ApplyAsync(Rgb.Black, [], default); throw new Exception(); }
            catch (IOException) { }
            bank.FailAt = -1;
            await hub.ApplyAsync(Rgb.Black, [], default);
            check(sent.Count == 13 && sent[10][1] == 0x10 && sent[11][1] == 0x31 &&
                sent[11].AsSpan(2).IndexOfAnyExcept((byte)0) < 0, "failed LED upload never marks an incomplete port as dark");
        }
        check(!bank.CanWrite, "SL V2 release closes the simulated USB handle");
        using var delay = new UsbPause();
        using var stop = new CancellationTokenSource();
        var pending = delay.Wait(5, stop.Token);
        stop.Cancel();
        try { await pending; throw new Exception("cancelled packet gap kept writing"); }
        catch (OperationCanceledException) { }
        for (int i = 0; i < 30; i++) await delay.Wait(1, default);
        check(true, "reusable USB delay survives a cancelled gap and repeated rearming");
    }
}
