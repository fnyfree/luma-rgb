using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Luma.Core;
using Luma.Windows.Controls;

namespace Luma.DesktopTests;

internal static class RigPreviewChecks
{
    internal static void Run()
    {
        var preview = new RigPreview();
        byte[] Frame(Rgb color, int width = 760, int height = 210)
        {
            preview.Color = color;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) preview.Paint(dc, width, height);
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            byte[] pixels = new byte[width * height * 4];
            target.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        var off = Frame(Rgb.Black);
        var red = Frame(new Rgb(255, 0, 0));
        var blue = Frame(new Rgb(0, 0, 255));
        // At the native drawing size the front fan rings occupy this rectangle.
        // Check the actual lit parts rather than just the background gradient.
        int changed = 0;
        for (int y = 30; y < 168; y++)
        for (int x = 662; x < 709; x++)
        {
            int i = (y * 760 + x) * 4;
            if (red[i + 2] - red[i] > 60 && blue[i] - blue[i + 2] > 60) changed++;
        }
        if (changed < 150) throw new InvalidOperationException("Fan rings did not follow the preview color.");
        var wide = Frame(Rgb.White, 923, 176);
        if (wide[(88 * 923 + 919) * 4 + 3] != 255 || wide[3] != 0)
            throw new InvalidOperationException("The rounded preview clip did not follow the new bounds.");
        if (!off.AsSpan().SequenceEqual(Frame(Rgb.Black)) ||
            !red.AsSpan().SequenceEqual(Frame(new Rgb(255, 0, 0))))
            throw new InvalidOperationException("The preview retained a previous color or size.");
        // Keep the original drawing open on the compositor. A color tick should
        // update even when no layout or OnRender pass follows the setter.
        var retained = new DrawingVisual();
        using (var dc = retained.RenderOpen()) preview.Paint(dc, 760, 210);
        foreach (var (color, expected) in new[]
            { (new Rgb(0, 0, 255), blue), (Rgb.Black, off), (new Rgb(255, 0, 0), red) })
        {
            preview.Color = color;
            var target = new RenderTargetBitmap(760, 210, 96, 96, PixelFormats.Pbgra32);
            target.Render(retained);
            var pixels = new byte[expected.Length];
            target.CopyPixels(pixels, 760 * 4, 0);
            if (!expected.AsSpan().SequenceEqual(pixels))
                throw new InvalidOperationException("The retained preview differed from a full redraw.");
        }
        Console.WriteLine("PASS  live preview recolors the fans and restores lights after resize and blackout");
        CheckBreathLayers();
    }

    private static void CheckBreathLayers()
    {
        // Odd lengths exercise the scalar tail on every supported vector width.
        byte[] first = new byte[513], last = new byte[513], result = new byte[513];
        var random = new Random(113);
        random.NextBytes(first);
        random.NextBytes(last);
        first[0] = last[0] = 255;
        for (int mix = 0; mix <= 256; mix++)
        {
            RigPreview.MixPixels(first, last, result, mix);
            for (int i = 0; i < result.Length; ++i)
                if (result[i] != ((first[i] * (256 - mix) + last[i] * mix + 128) >> 8))
                    throw new Exception("Vector and scalar preview interpolation disagree.");
        }
        const int width = 760, height = 210;
        var preview = new RigPreview();
        preview.Measure(new Size(width, height));
        preview.Arrange(new Rect(0, 0, width, height));
        byte[] Pixels(RigPreview source)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) source.Paint(dc, width, height);
            var pix = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            pix.Render(visual);
            byte[] bytes = new byte[width * height * 4];
            pix.CopyPixels(bytes, width * 4, 0);
            return bytes;
        }
        var vector = new RigPreview();
        double worstMean = 0;
        foreach (var (tint, level) in new (Rgb, int)[] { (new(137, 255, 202), 40), (new(86, 183, 255), 75),
                     (Rgb.White, 100), (new(255, 28, 10), 58) })
        {
            var scene = Scene.Default with { Effect = Effect.Breathe, Color = tint };
            var state = new LightingState(scene, level, Reason.Manual, null);
            for (int i = 0; i < 9; i++)
                preview.Display(state.ColorAt(i * .12), state, false);
            if (!preview.UsingLayers) throw new Exception("Stable breathing did not cache its artwork.");
            foreach (double scale in new[] { .08, .21, .48, .82, 1 })
            {
                vector.Color = tint.Scale(scale * level / 100d);
                preview.Display(vector.Color, state, false);
                var a = Pixels(vector);
                var b = Pixels(preview);
                long total = 0;
                for (int i = 0; i < a.Length; i++) total += Math.Abs(a[i] - b[i]);
                worstMean = Math.Max(worstMean, (double)total / a.Length);
                if (b[3] != 0 || b[(width * 80 + 5) * 4 + 3] != 255 || worstMean > 1.5)
                    throw new Exception($"Breath preview drifted from the original vectors ({worstMean:F3}).");
            }
            preview.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            if (preview.UsingLayers || !Pixels(preview).AsSpan().SequenceEqual(Pixels(vector)))
                throw new Exception("Leaving Home retained breathing layers or lost the current tint.");
            for (int i = 0; i < 9; ++i)
                preview.Display(state.ColorAt(i * .12), state, false);
            if (!preview.UsingLayers) throw new Exception("Returning to Home did not rebuild breathing layers.");
            preview.Display(vector.Color, state, true);
            if (preview.UsingLayers) throw new Exception("Reduced motion kept the animation layers.");
        }
        preview.Color = Rgb.Black;
        vector.Color = Rgb.Black;
        if (!Pixels(preview).AsSpan().SequenceEqual(Pixels(vector))) throw new Exception("Stale breathing after blackout.");
        Console.WriteLine($"PASS  bounded breathing artwork, max mean channel error {worstMean:F3} / 255");
    }
}
