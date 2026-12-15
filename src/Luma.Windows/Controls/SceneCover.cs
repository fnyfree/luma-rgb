namespace Luma.Windows.Controls;

/// <summary>Small, deterministic landscapes derived from a scene's palette.</summary>
internal sealed class SceneCover(Scene scene) : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 1 || h < 1) return;
        var canvas = new Artwork(dc);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 9, 9));
        canvas.Plane(w / 256, 0, 0, h / 100, 0, 0);
        var primary = scene.Color;
        var hsv = primary.ToHsv();
        var secondary = scene.Effect == Core.Effect.Fade ? scene.Secondary :
            Rgb.FromHsv(hsv.Hue + 33, Math.Min(1, hsv.Saturation + .2), Math.Max(.36, hsv.Value));
        var shade = new Rgb(14, 20, 43);
        var sky = Artwork.Blend(shade.Mix(secondary, .52), primary.Mix(Rgb.White, .54));
        sky.GradientStops.Add(new GradientStop(primary.ToColor(), .57));
        canvas.Rect(sky, 0, 0, 256, 100);
        int variant = (int)(hsv.Hue / 30) + (int)scene.Effect;
        double sunX = variant % 2 == 0 ? 172 : 83, sunY = 37 + (variant % 4) * 4;
        var sun = primary.Mix(Rgb.White, .87);
        canvas.Shine(sun, 215, sunX, sunY, 72, 57);
        canvas.Oval(sun.Brush(238), sunX, sunY, 16, 16);
        for (var i = 0; i < 24; i++)
        {
            var x = (i * 67 + variant * 11) % 256;
            var y = (i * i * 3 + variant * 7) % 38;
            canvas.Oval(Rgb.White.Brush(130), x, y, i % 3 == 0 ? .76 : .46, .48);
        }
        if (scene.Effect == Core.Effect.Spectrum)
            new LightRibbon(-16, -13, 311, 85, .21, 22, 165).Draw(dc, secondary);
        for (int layer = 0; layer < 4; layer++)
        {
            var shape = new StreamGeometry();
            using (var p = shape.Open())
            {
                p.BeginFigure(new(-5, 105), true, true);
                for (int j = 0; j <= 28; j++)
                {
                    var x = j * 9.5;
                    var y = 55 + layer * 11 + Math.Sin(x * .028 + variant + layer * 1.57) * 12
                        + Math.Sin(x * .092 + layer + variant) * 3 + Math.Cos(x * .37 + layer) * 1.7;
                    p.LineTo(new(x, y), false, false);
                }
                p.LineTo(new(267, 105), false, false);
            }
            var top = primary.Mix(secondary, .3 + layer * .2).Mix(shade, .16 + layer * .24);
            dc.DrawGeometry(Artwork.Blend(top, top.Mix(shade, .63)), null, shape);
        }
        dc.Pop();
        dc.Pop();
    }
}
