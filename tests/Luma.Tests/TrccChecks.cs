namespace Luma.Tests;

internal static class TrccChecks
{
    internal static void Register(Action<string, Action> check)
    {
        check("TRCC info command and 0416:5302 PM 51 SUB 0 validate exactly", () =>
        {
            var command = TrccProtocol.InfoRequest();
            Equal(512, command.Length);
            True(command.AsSpan(0, 4).SequenceEqual(new byte[] { 218, 219, 220, 221 }));
            Equal(1, (int)command[12]);
            Equal(5, command.Count(c => c != 0));
            var info = command[..36];
            info[5] = 51;
            info[16] = 16;
            Equal(((byte)51, (byte)0), TrccProtocol.Identify(info));
            foreach (int position in new[] { 0,1,2,3,5,12,16 })
            {
                var invalid = info.ToArray();
                invalid[position] = 0;
                Throws<InvalidDataException>(() => TrccProtocol.Identify(invalid));
                Throws<InvalidDataException>(() => TrccPanel.Identify(invalid));
            }
            Throws<InvalidDataException>(() => TrccProtocol.Identify(info[..35]));
            Throws<InvalidDataException>(() => TrccPanel.Identify(info[..35]));
            Throws<InvalidDataException>(() => TrccPanel.Identify([.. info, 0]));
            info[5] = 54; // a different 360×360/JPEG panel sharing the same USB ID
            Throws<InvalidDataException>(() => TrccProtocol.Identify(info));
        });

        check("BA120 Vision PM52 accepts only the known HID RGB565 variant and no adjacent format", () =>
        {
            var reply = new byte[36];
            Convert.FromHexString("DADBDCDD00340000000000000100000010000000").CopyTo(reply, 0);
            Equal(((byte)52, (byte)0), TrccProtocol.Identify(reply));
            for (int variant = 1; variant <= 255; variant++)
            {
                reply[4] = (byte)variant;
                Throws<InvalidDataException>(() => TrccProtocol.Identify(reply));
                Throws<InvalidDataException>(() => TrccPanel.Identify(reply));
            }
            reply[4] = 0;
            for (int pm = 0; pm <= 255; pm++)
            {
                reply[5] = (byte)pm;
                if (pm is 51 or 52 or 53 or 58) Equal(((byte)pm, (byte)0), TrccProtocol.Identify(reply));
                else Throws<InvalidDataException>(() => TrccProtocol.Identify(reply));
            }
        });

        check("PM52 SUB0 rejects a declared 272-byte payload in a 36-byte info reply", () =>
        {
            var reply = TrccProtocol.InfoRequest()[..36];
            reply[5] = 52;
            reply[16] = 16;
            Equal(((byte)52, (byte)0, PanelFormat.Classic), TrccPanel.Identify(reply));
            reply[17] = 1;
            Throws<InvalidDataException>(() => TrccPanel.Identify(reply));
            Throws<InvalidDataException>(() => TrccProtocol.Identify(reply));
        });

        check("TRCC validates all four bytes of the command and payload size before format selection", () =>
        {
            foreach (var (pm, sub, format) in new[]
            {
                (51, 0, PanelFormat.Classic), (52, 0, PanelFormat.Classic),
                (53, 0, PanelFormat.Classic), (58, 0, PanelFormat.Classic),
                (36, 0, PanelFormat.Square), (128, 1, PanelFormat.Wide)
            })
            {
                var reply = TrccProtocol.InfoRequest()[..36];
                reply[4] = (byte)sub;
                reply[5] = (byte)pm;
                reply[16] = 16;
                Equal(((byte)pm, (byte)sub, format), TrccPanel.Identify(reply));
                if (format == PanelFormat.Classic) Equal(((byte)pm, (byte)sub), TrccProtocol.Identify(reply));
                else Throws<InvalidDataException>(() => TrccProtocol.Identify(reply));
                for (int offset = 12; offset < 20; offset++)
                {
                    var invalid = reply.ToArray();
                    invalid[offset] ^= 1;
                    Throws<InvalidDataException>(() => TrccProtocol.Identify(invalid));
                    Throws<InvalidDataException>(() => TrccPanel.Identify(invalid));
                }
            }
        });

        check("TRCC RGB565 uses 301 zero-padded blocks with exact 240x320 wire geometry", () =>
        {
            var bgra = new byte[TrccProtocol.PixelBytes];
            var frame = Enumerable.Repeat((byte)0x77, TrccProtocol.FrameBytes).ToArray();
            TrccProtocol.Encode(bgra, frame, 0, 100);
            Equal(301 * 512, frame.Length);
            True(frame[..20].SequenceEqual(new byte[] {
                218,219,220,221,2,0,1,0,240,0,64,1,2,0,0,0,0,88,2,0 }));
            True(frame.AsSpan(20).IndexOfAnyExcept((byte)0) == -1);
            Array.Fill(bgra, (byte)255);
            TrccProtocol.Encode(bgra, frame, 0, 100);
            True(frame.AsSpan(20, 153600).IndexOfAnyExcept((byte)255) == -1);
            TrccProtocol.Encode(bgra, frame, 0, 0);
            True(frame.AsSpan(20).IndexOfAnyExcept((byte)0) == -1);
            Throws<ArgumentException>(() => TrccProtocol.Encode(bgra, frame[..^1], 0, 100));
        });

        check("The display starts dark without a BGRA canvas and overwrites a previously bright packet", () =>
        {
            var pixels = new byte[TrccProtocol.PixelBytes];
            new Random(41).NextBytes(pixels);
            var reference = new byte[TrccProtocol.FrameBytes];
            TrccProtocol.Encode(pixels, reference, 270, 0);
            var black = Enumerable.Repeat((byte)0xff, TrccProtocol.FrameBytes).ToArray();
            TrccProtocol.EncodeBlack(black);
            True(reference.AsSpan().SequenceEqual(black));
            Throws<ArgumentException>(() => TrccProtocol.EncodeBlack(black[..^1]));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int n = 0; n < 100; n++) TrccProtocol.EncodeBlack(black);
            Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        });

        check("Repeated LCD encoding and direct RGBX fills allocate no managed frames", () =>
        {
            var pixels = new byte[TrccProtocol.PixelBytes];
            var packet = new byte[TrccProtocol.FrameBytes];
            var lights = new byte[6 + 4 * 363];
            new Random(51).NextBytes(pixels);
            void Update(int index)
            {
                TrccProtocol.Encode(pixels, packet, (index % 4) * 90, index % 100 + 1);
                SdkWrite.Fill(lights.AsSpan(6), new Rgb(63, (byte)index, 22));
            }
            for (int i = 0; i < 8; i++) Update(i);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) Update(i);
            Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            Equal((byte)99, lights[7]);
        });

        foreach (int angle in new[] { 0, 90, 180, 270 })
        {
            check($"TRCC {angle}° preserves every RGB565 pixel and brightness rounding", () =>
            {
                var (w, h) = TrccProtocol.Canvas(angle);
                var pixels = new byte[TrccProtocol.PixelBytes];
                new Random(5302 + angle).NextBytes(pixels);
                var frame = new byte[TrccProtocol.FrameBytes];
                var expected = new byte[TrccProtocol.PayloadBytes];
                for (int level = 0; level <= 100; level++)
                {
                    TrccProtocol.Encode(pixels, frame, angle, level);
                    for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int target = angle switch
                        {
                            0 => x * h + h - 1 - y,
                            90 => y * w + x,
                            180 => (w - 1 - x) * h + y,
                            _ => (h - 1 - y) * w + w - 1 - x
                        };
                        int src = 4 * (y * w + x);
                        int b = (pixels[src] * level + 50) / 100;
                        int g = (pixels[src + 1] * level + 50) / 100;
                        int r = (pixels[src + 2] * level + 50) / 100;
                        int word = ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);
                        expected[2 * target] = (byte)word;
                        expected[2 * target + 1] = (byte)(word >> 8);
                    }
                    True(frame.AsSpan(TrccProtocol.Header, expected.Length).SequenceEqual(expected));
                    True(frame.AsSpan(TrccProtocol.Header + expected.Length).IndexOfAnyExcept((byte)0) == -1);
                }
            });
            check($"TRCC {angle}° preserves all four corner colors and pixel order", () =>
            {
                var (w, h) = TrccProtocol.Canvas(angle);
                var pixels = new byte[w * h * 4];
                pixels[2] = 255;
                pixels[(w - 1) * 4 + 1] = 255;
                pixels[(w * h - 1) * 4] = 255;
                pixels[((h - 1) * w) * 4] = 255;
                pixels[((h - 1) * w) * 4 + 1] = 255;
                var f = new byte[TrccProtocol.FrameBytes];
                TrccProtocol.Encode(pixels, f, angle, 100);
                int[] corners = [0,239,76799,76560];
                int[] words = [0xf800,0x07e0,0x001f,0x07ff];
                for (int j = 0; j < 4; j++)
                    Equal(words[(j + 3 + angle / 90) % 4], (int)BitConverter.ToUInt16(f, 20 + 2 * corners[j]));
            });
        }
        check("Playback honors frame timestamps, skips missed frames, handles pause and seeks", () =>
        {
            var playback = new Playback();
            Throws<InvalidOperationException>(() => playback.Update(1, false, false, 100));
            Throws<ArgumentOutOfRangeException>(() => playback.Start(0, 0));
            playback.Start(500, 1250);
            Equal(0, playback.Update(500, false, true, 100));
            Equal(950, playback.Update(2700, true, true, 50));
            Equal(950, playback.Update(9000, true, true, 50));
            Equal(350, playback.Update(9010, false, true, 50, 350));
            Equal(375, playback.Update(9060, false, true, 150));
            Equal(825, playback.Update(9360, false, true, 150));
            Equal(0, playback.Update(9700, true, false, 200, -45));
            Equal(1249, playback.Update(9800, false, false, 200, 1250));
            Equal(1250, playback.Update(9801, false, false, 100));
            Equal(0, playback.Update(9990, false, true, 100, 0));
            Equal(10, playback.Update(10000, false, true, 100));
        });
        check("Playback end is held, looping restarts, uneven GIF timestamps choose the previous frame", () =>
        {
            var playback = new Playback();
            playback.Start(20, 950);
            playback.Update(20, false, false, 100);
            Equal(950, playback.Update(12000, false, false, 100));
            Equal(950, playback.Update(15000, false, false, 100));
            Equal(0, playback.Update(15000, false, true, 100));
            Equal(1, playback.Update(15951, false, true, 100));
            int[] starts = [0, 110, 750, 830, 870];
            Equal(0, Playback.Find(starts, -100));
            Equal(0, Playback.Find(starts, 109));
            Equal(1, Playback.Find(starts, 110));
            Equal(1, Playback.Find(starts, 749));
            Equal(2, Playback.Find(starts, 751));
            Equal(4, Playback.Find(starts, 950));
        });
        check("Screen is opt-in and ignores arbitrary source paths and unknown layout values", () =>
        {
            True(!new Preferences().Screen.Enabled && !new Preferences().StartHardwareEngine);
            foreach (var settings in new ScreenSettings[]
            {
                new() { Face = (ScreenFace)9 }, new() { Brightness = -1 }, new() { Angle = 360 },
                new() { ImageHash = @"C:\external\image.png" }, new() { Face = ScreenFace.Picture },
                new() { Face = ScreenFace.Motion }, new() { ClipHash = "movie.mp4" },
                new() { SpeedPercent = 0 }, new() { UpdateSeconds = 4 }
            })
                Throws<InvalidDataException>(() => (new Preferences { Screen = settings }).Validate());
        });
    }
}
