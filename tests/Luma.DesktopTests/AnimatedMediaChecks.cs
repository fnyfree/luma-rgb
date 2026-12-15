using System.IO;
using Luma.Core;
using Luma.Windows.Services;
using Color = System.Drawing.Color;

namespace Luma.DesktopTests;

// A tiny self-contained GIF89a. The moving rectangles have different delays,
// transparent pixels, and both restore-previous and clear-to-background disposal.
internal static class AnimatedMediaChecks
{
    private static void MakeGif(string path, byte baseColor)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("GIF89a"u8);
        writer.Write((ushort)16);
        writer.Write((ushort)12);
        writer.Write(new byte[] { 0xf1, 0, 0, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 });

        void Frame(int x, int y, int w, int h, int delay, int disposal, Func<int, int> index)
        {
            writer.Write(new byte[] { 0x21, 0xf9, 4, (byte)((disposal << 2) | 1) });
            writer.Write((ushort)delay);
            writer.Write(new byte[] { 0, 0, 0x2c });
            writer.Write((ushort)x);
            writer.Write((ushort)y);
            writer.Write((ushort)w);
            writer.Write((ushort)h);
            writer.Write(new byte[] { 0, 2 });
            // Emit a clear code before each literal to keep every LZW code 3 bits wide.
            int offset = 0;
            var block = new byte[(w * h * 6 + 3 + 7) / 8];
            void Code(int value)
            {
                for (int i = 0; i < 3; i++, offset++)
                    block[offset / 8] |= (byte)(((value >> i) & 1) << (offset % 8));
            }
            for (int i = 0; i < w * h; i++)
            {
                Code(4);
                Code(index(i));
            }
            Code(5);
            writer.Write((byte)block.Length);
            writer.Write(block);
            writer.Write((byte)0);
        }

        Frame(0, 0, 16, 12, 20, 1, _ => baseColor);
        Frame(0, 0, 8, 12, 30, 3, i => i < 48 ? 2 : 0);
        Frame(8, 0, 8, 6, 10, 2, _ => 3);
        Frame(8, 6, 8, 6, 40, 1, _ => 2);
        writer.Write((byte)0x3b);
    }

    private sealed class CancelAtHalf(CancellationTokenSource cancel) : IProgress<int>
    {
        public void Report(int value) { if (value >= 50) cancel.Cancel(); }
    }

    public static void Run(string folder, Action<bool, string> verify)
    {
        var source = Path.Combine(folder, "半透明.gif");
        MakeGif(source, 1);
        var first = ScreenClip.Import(source, folder, default);
        using var playing = new ScreenClip(folder, first.Hash);
        verify(first is { Count: 4, Duration: 1000, IsGif: true } &&
            playing.Index(199) == 0 && playing.Index(200) == 1 && playing.Index(499) == 1 &&
            playing.Index(500) == 2 && playing.Index(600) == 3, "GIF preserves variable frame delays");
        Color At(ScreenClip clip, int index, int x, int y)
        {
            var settings = new ScreenSettings { Face = ScreenFace.Motion, ClipHash = clip.Info.Hash };
            using var bitmap = ScreenRenderer.Draw(settings, default, DateTime.Today, folder, clip, index);
            return bitmap.GetPixel(x, y);
        }
        static bool Red(Color c) => c is { R: > 245, G: < 10, B: < 10 };
        static bool Green(Color c) => c is { G: > 245, B: < 10, R: < 10 };
        static bool Blue(Color c) => c is { B: > 245, R: < 10, G: < 10 };
        verify(Green(At(playing, 1, 80, 60)) && Red(At(playing, 1, 80, 180)),
            "GIF transparent pixels retain the canvas");
        verify(Red(At(playing, 2, 80, 60)) && Blue(At(playing, 2, 240, 60)),
            "GIF restore-previous and offset rectangles");
        verify(At(playing, 3, 240, 60) is { R: < 10, G: < 10, B: < 10 } && Green(At(playing, 3, 240, 180)),
            "GIF disposal clears only the previous frame rectangle");

        MakeGif(source, 3);
        using var cancel = new CancellationTokenSource();
        try
        {
            ScreenClip.Import(source, folder, cancel.Token, new CancelAtHalf(cancel));
            throw new Exception("Mid-stream cancellation ignored.");
        }
        catch (OperationCanceledException)
        {
            using var previous = new ScreenClip(folder, first.Hash);
            verify(Red(At(previous, 0, 80, 60)) && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
                "mid-stream cancellation leaves the active cache intact");
        }

        var second = ScreenClip.Import(source, folder, default);
        using var replacement = new ScreenClip(folder, second.Hash);
        verify(first.Hash != second.Hash && Red(At(playing, 0, 80, 60)) && Blue(At(replacement, 0, 80, 60)),
            "atomic replacement while the previous clip is still playing");
        File.WriteAllBytes(source, "GIF89a"u8.ToArray());
        try
        {
            ScreenClip.Import(source, folder, default);
            throw new Exception("Truncated media accepted.");
        }
        catch (InvalidDataException)
        {
            using var previous = new ScreenClip(folder, second.Hash);
            verify(Blue(At(previous, 0, 80, 60)), "invalid media never replaces the playing clip");
        }
    }
}
