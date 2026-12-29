using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using Pipe = Luma.DesktopTests.ControllerChecks.Pipe;

namespace Luma.DesktopTests;

internal static class KeychronChecks
{
    private static byte[] Reply(byte[] command, int version = 12, int mode = 1)
    {
        if (command.Length != 33 || command[0] != 0) throw new Exception("Unexpected VIA report");
        byte[] answer = (byte[])command.Clone();
        switch (command[1], command[2], command[3])
        {
            case (1, 0, 0): answer[3] = (byte)version; break;
            case (8, 3, 2): answer[4] = (byte)mode; break;
            case (8, 3, 1): answer[4] = 190; break;
            case (8, 3, 4): answer[4] = 60; answer[5] = 195; break;
            case (7, 3, 1) or (7, 3, 4): break;
            default: throw new Exception("Unexpected VIA function");
        }
        return answer;
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var shape = new HidShape(0xFF60, 0x61, 33, 33);
        check(HidProfile.Keychron.Matches(shape) && !HidProfile.Keychron.Matches(shape with { Output = 32 }) &&
            !HidProfile.Keychron.Matches(shape with { Page = 1, Usage = 6 }) &&
            !HidProfile.Keychron.Matches(shape with { Feature = 33 }) &&
            !KeychronProtocol.Supported(0x0341) && !KeychronProtocol.Supported(0x0373) &&
            !KeychronProtocol.Supported(0x03A0) && !KeychronProtocol.Supported(0xFFFF) &&
            !KeychronProtocol.Supported(0x0171) && !KeychronProtocol.Supported(0x0130) &&
            Enumerable.Range(0, 65536).Count(n => KeychronProtocol.Supported((ushort)n)) == 67,
            "Keychron accepts only explicitly listed wired RGB revisions and zero-ID raw HID");
        foreach (int version in new[] { 12, 13 })
        {
            var pipe = new Pipe(c => Reply(c, version));
            using (var keyboard = await KeychronOutput.HandshakeAsync(version == 12 ? (ushort)0x0310 : (ushort)0x0107, pipe, default))
            {
                var light = keyboard.Devices.Single();
                check(pipe.Sent.Count == 6 && pipe.Sent.All(b => b[1] is 1 or 8) &&
                    light.Category == DeviceClass.Keyboard && OutputHistory.ExclusionKind(light.Id) == OutputKind.Keychron,
                    $"VIA {version} reads matrix mode and confirms even sentinel-valued hue and saturation before control");
                await keyboard.ApplyAsync(new Rgb(0, 80, 0), [], default);
                await keyboard.ApplyAsync(new Rgb(0, 80, 0), [], default);
                await keyboard.ApplyAsync(new Rgb(0, 110, 0), [], default);
                await keyboard.ApplyAsync(Rgb.White, [light.Id], default);
                await keyboard.ApplyAsync(new Rgb(0, 0, 215), [], default);
                byte[][] changes = pipe.Sent.Skip(6).ToArray();
                check(changes.Length == 6 && changes.All(c => c[1] == 7 && c[2] == 3 && c[3] is 1 or 4 &&
                    c.AsSpan(c[3] == 1 ? 5 : 6).IndexOfAnyExcept((byte)0) < 0) &&
                    changes.Select(c => (int)c[3]).SequenceEqual([1, 4, 1, 1, 4, 1]) &&
                    changes.Select(c => (int)c[4]).SequenceEqual([80, 85, 110, 0, 171, 215]) &&
                    changes[1][5] == 255 && changes[4][5] == 255,
                    "VIA dims before hue, skips steady color, stages hue before brightening and never saves a profile");
                pipe.ShortAt = pipe.Sent.Count + 1;
                try { await keyboard.ApplyAsync(Rgb.Black, [], default); throw new Exception("Short response accepted"); }
                catch (OutputIOException) { }
                await keyboard.ApplyAsync(Rgb.Black, [], default);
                check(pipe.Sent.Count == 14 && pipe.Sent[^1].SequenceEqual(pipe.Sent[^2]),
                    "an incomplete VIA blackout is retried and cannot advance the color cache");
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                try { await keyboard.ApplyAsync(Rgb.White, [], cancelled.Token); throw new Exception("Not cancelled"); }
                catch (OperationCanceledException) { }
                check(pipe.Sent.Count == 14, "cancelled VIA writes cannot change the keyboard");
            }
            if (!pipe.Closed) throw new Exception("Keychron handle left open");
        }
        foreach (var test in new[] { "unknown", "old", "new", "off", "wave", "echo", "stale", "bad-id", "short" })
        {
            var port = new Pipe(c =>
            {
                byte[] r = Reply(c, test switch { "old" => 11, "new" => 14, _ => 12 },
                    test switch { "off" => 0, "wave" => 8, _ => 1 });
                if (test == "echo" && c[3] == 1) return c;
                if (test == "bad-id") r[0] = 2;
                if (test == "stale" && c[3] == 4) r[3] = 1;
                return r;
            }) { ShortAt = test == "short" ? 4 : -1 };
            try
            {
                using var failed = await KeychronOutput.HandshakeAsync(test == "unknown" ? (ushort)0x0343 : (ushort)0x0363,
                    port, default);
                throw new Exception("Invalid VIA connection");
            }
            catch (OutputIOException) { }
            if (!port.Closed || port.Sent.Any(c => c[1] is not (1 or 8)) || test == "unknown" && port.Sent.Count > 0)
                throw new Exception("Unsafe VIA fallback");
        }
        check(true, "unknown, animated, disabled, echoed, truncated and mismatched VIA replies never authorize output");
    }
}
