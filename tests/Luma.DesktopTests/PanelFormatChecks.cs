using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using D = System.Drawing;

namespace Luma.DesktopTests;

// New geometries run only against in-memory, format-checking transports.
internal static class PanelFormatChecks
{
    private static readonly DateTime Now = new(2026, 12, 20, 22, 36, 0);
    private static readonly MonitorSample Sample = new(55, 26, 103, 91, null, false);

    internal static void Run(Action<bool, string> check, bool save = false)
    {
        var reply = TrccProtocol.InfoRequest()[..36];
        reply[16] = 16;
        reply[5] = 36;
        check(TrccPanel.Identify(reply).Format == PanelFormat.Square, "PM36 SUB0 selects the square RGB565 encoder");
        reply[4] = 1;
        reply[5] = 128;
        check(TrccPanel.Identify(reply).Format == PanelFormat.Wide, "PM128 SUB1 selects the wide JPEG encoder");
        foreach (var (pm, sub) in new[] { (36, 1), (37, 0), (54, 0), (128, 0), (128, 2), (0, 0) })
        {
            reply[4] = (byte)sub;
            reply[5] = (byte)pm;
            try { TrccPanel.Identify(reply); throw new Exception("unexpected PM/SUB accepted"); }
            catch (InvalidDataException) { }
        }
        check(!CoolerHid.SupportsWindow(36, 0) && !CoolerHid.SupportsWindow(128, 1),
            "unknown panel variants stay closed and neither new format inherits grouped transfers");
        using var packets = new ScreenPackets();
        using var background = new ScreenRenderer.Background();
        var example = new ScreenSettings { Face = ScreenFace.Monitor };
        foreach (var format in new[] { PanelFormat.Square, PanelFormat.Wide })
        {
            foreach (int angle in new[] { 0, 90, 180, 270 })
            {
                var settings = example with { Angle = angle };
                var (w, h) = TrccPanel.Canvas(format, angle);
                byte[] pixels = new byte[TrccPanel.PixelBytes(format)];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int offset = 4 * (y * w + x);
                        int index = (y < h / 2 ? 0 : 2) + (x < w / 2 ? 0 : 1);
                        if (index == 3) pixels.AsSpan(offset, 3).Fill(255);
                        else pixels[offset + index] = 255;
                        pixels[offset + 3] = 255;
                    }
                var before = SHA256.HashData(pixels);
                byte[] data = packets.Encode(format, null, pixels, angle, 50);
                int high = angle switch { 0 => 0, 90 => 1, 180 => 3, _ => 2 };
                bool correct;
                if (format == PanelFormat.Square)
                {
                    ushort value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(20));
                    correct = data.Length == 226 * 512 && value == new ushort[] { 16, 1024, 32768, 0x8410 }[high];
                }
                else
                {
                    using var image = Jpeg(data);
                    var color = image.GetPixel(30, 30);
                    correct = image.Width == 1280 && image.Height == 480 &&
                        Math.Abs(color.R - (high is 2 or 3 ? 128 : 0)) < 5 &&
                        Math.Abs(color.G - (high is 1 or 3 ? 128 : 0)) < 5 &&
                        Math.Abs(color.B - (high is 0 or 3 ? 128 : 0)) < 5;
                }
                check(correct && before.SequenceEqual(SHA256.HashData(pixels)) && TrccPanel.Valid(format, data) &&
                    !TrccPanel.Valid(PanelFormat.Classic, data) && !TrccPanel.Valid(format, data.AsSpan(0, data.Length - 1)),
                    $"{format} {angle}° rotates and dims a copy, preserves preview pixels and rejects bad frame lengths");
                using var art = ScreenRenderer.Draw(settings, Sample, Now, null, background: background, format: format);
                if (save && angle < 180)
                {
                    var dir = Directory.CreateDirectory("artifacts/virtual-panels");
                    art.Save(Path.Combine(dir.FullName, $"{format}-{angle}.png"), ImageFormat.Png);
                }
                ScreenRenderer.Pixels(art, pixels);
                var preview = ScreenPreview.Adapt(null, format, angle, pixels);
                var copy = new byte[TrccProtocol.PixelBytes];
                preview.CopyTo(copy);
                var size = TrccProtocol.Canvas(angle);
                check((preview.PixelWidth, preview.PixelHeight) == size && copy.AsSpan(0, 4).IndexOfAnyExcept((byte)0) < 0 &&
                    copy.AsSpan((size.Width * size.Height / 2 + size.Width / 2) * 4, 3).IndexOfAnyExcept((byte)0) >= 0,
                    $"{format} {angle}° uses the original bounded preview pipe without aspect distortion");
                data = packets.Encode(format, data, null, angle, 0);
                check(TrccPanel.Valid(format, data) && Black(format, data), $"{format} {angle}° clears every active pixel");
                data[8] ^= 1;
                check(!TrccPanel.Valid(format, data), $"{format} {angle}° rejects modified wire geometry");
            }
        }
        byte[] noisy = new byte[TrccPanel.PixelBytes(PanelFormat.Wide)];
        new Random(313).NextBytes(noisy);
        var noisyFrame = packets.Encode(PanelFormat.Wide, null, noisy, 0, 100);
        check(TrccPanel.Valid(PanelFormat.Wide, noisyFrame) &&
            BinaryPrimitives.ReadInt32LittleEndian(noisyFrame.AsSpan(16)) < 450000,
            "high-entropy wide media respects the JPEG ceiling and block padding");
        int sof = noisyFrame.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0, 0, 17, 8, 1, 224, 5, 0]);
        if (sof < 20) throw new InvalidDataException("Missing 1280×480 baseline JPEG header");
        noisyFrame[sof + 8] ^= 1;
        check(!TrccPanel.Valid(PanelFormat.Wide, noisyFrame),
            "a false inner JPEG size is blocked even with the right USB header");
        noisyFrame[sof + 8] ^= 1;
        noisyFrame[sof + 3] = 0;
        check(!TrccPanel.Valid(PanelFormat.Wide, noisyFrame),
            "a zero-length JPEG segment cannot hang the transport check");
        byte[]? scratch = null;
        int large = packets.EncodeInto(PanelFormat.Wide, ref scratch, noisy, 0, 100);
        var buffer = scratch;
        var previous = new ScreenTransfer(128, 1, 1).Transferred(large);
        Array.Clear(noisy);
        int small = packets.EncodeInto(PanelFormat.Wide, ref scratch, noisy, 0, 100);
        var current = previous.Transferred(small);
        check(small < large && ReferenceEquals(scratch, buffer) &&
            TrccPanel.Valid(PanelFormat.Wide, scratch.AsSpan(0, small)) && !TrccPanel.Valid(PanelFormat.Wide, scratch),
            "live JPEG reuses a bounded buffer but only the current aligned slice can be sent");
        check(previous == current && previous.Blocks == small / 512 &&
            previous != new ScreenTransfer(128, 1, 1).Transferred(small),
            "variable JPEG transfer length updates diagnostics without a tray wake or stale reconnect");
        var clip = new ScreenSettings { Face = ScreenFace.Motion, Loop = true };
        check(ScreenRuntime.LoopPackets.Eligible(clip, 9, PanelFormat.Wide) &&
            !ScreenRuntime.LoopPackets.Eligible(clip, 10, PanelFormat.Wide),
            "the largest possible cached wide loop fits the same 4 MiB budget");
        Task.Run(Replay).GetAwaiter().GetResult();
        check(true, "square, wide and classic simulated panels swap without stale data, then close dark");
    }

    private static D.Bitmap Jpeg(byte[] frame)
    {
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(16));
        using var stream = new MemoryStream(frame, 20, bytes, false);
        using var image = D.Image.FromStream(stream);
        return new D.Bitmap(image);
    }

    private static bool Black(PanelFormat format, byte[] frame)
    {
        if (format != PanelFormat.Wide) return frame.AsSpan(20).IndexOfAnyExcept((byte)0) < 0;
        using var image = Jpeg(frame);
        byte[] pixels = new byte[image.Width * image.Height * 4];
        ScreenRenderer.Pixels(image, pixels);
        for (int i = 0; i < pixels.Length; i += 4)
            if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0) return false;
        return true;
    }

    private sealed class Bus : IScreenBus
    {
        internal volatile PanelFormat Current;
        internal volatile bool Invalid, Dark;
        internal int Frames, Active;
        public bool Busy() => false;
        public bool Present() => true;
        public MonitorSample ReadSensors(bool directCpu) => Sample;
        public IScreenPanel Connect(CancellationToken token)
        {
            if (Interlocked.Increment(ref Active) != 1) Invalid = true;
            return new Panel(this, Current);
        }

        private sealed class Panel(Bus bus, PanelFormat format) : IScreenPanel
        {
            public PanelFormat Format => format;
            public byte Model => format switch { PanelFormat.Square => 36, PanelFormat.Wide => 128, _ => 51 };
            public ScreenTransfer? LastTransfer { get; private set; }
            public void Display(ReadOnlySpan<byte> frame, CancellationToken cancellation)
            {
                if (!TrccPanel.Valid(format, frame)) { bus.Invalid = true; return; }
                LastTransfer = (LastTransfer ?? new ScreenTransfer(Model, Model == 128 ? (byte)1 : (byte)0, 1))
                    .Transferred(frame.Length);
                bus.Dark = Black(format, frame.ToArray());
                Interlocked.Increment(ref bus.Frames);
            }
            public void Dispose() => Interlocked.Decrement(ref bus.Active);
        }
    }

    private static async Task Replay()
    {
        var bus = new Bus();
        ScreenReport latest = ScreenReport.Initial;
        await using var worker = new ScreenRuntime(r => Volatile.Write(ref latest, r), bus);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dir = Directory.CreateTempSubdirectory("LumaVirtualFormat");
        try
        {
            string file = Path.Combine(dir.FullName, "screen.lmc");
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("LUMALCD\u0001"u8);
                writer.Write(2);
                writer.Write(500);
                writer.Write(1);
                using var image = new D.Bitmap(240, 240);
                using var g = D.Graphics.FromImage(image);
                for (int i = 0; i < 2; i++)
                {
                    using var stream = new MemoryStream();
                    g.Clear(i == 0 ? D.Color.SkyBlue : D.Color.Coral);
                    image.Save(stream, ImageFormat.Png);
                    writer.Write(i * 250);
                    writer.Write((int)stream.Length);
                    writer.Write(stream.ToArray());
                }
            }
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            int generation = 0;
            foreach (var format in new[] { PanelFormat.Square, PanelFormat.Wide, PanelFormat.Classic })
            {
                bus.Current = format;
                var opt = new ScreenSettings { Enabled = true, Face = ScreenFace.Motion, ClipHash = hash };
                var request = new ScreenRequest(opt, dir.FullName, true, true, false, false, 0, 0, ++generation);
                int before = bus.Frames;
                worker.Update(request);
                while (bus.Frames < before + 3 || bus.Dark) await Task.Delay(10, deadline.Token);
                worker.Update(request with { Options = opt with { Overlay = true, Angle = 90 }, Observe = true });
                while (Volatile.Read(ref latest).Preview?.PixelWidth != 240) await Task.Delay(10, deadline.Token);
                worker.Update(request with { LightsOn = false });
                while (!bus.Dark) await Task.Delay(10, deadline.Token);
            }
            await worker.CloseAsync(true);
            if (bus.Invalid || !bus.Dark || bus.Active != 0) throw new Exception("Display handoff failed");
        }
        finally { dir.Delete(true); }
    }
}
