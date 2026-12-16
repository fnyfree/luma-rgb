namespace Luma.Windows.Controls;

/// <summary>Drawing primitives for the live desk and the scene library. Dimensions are logical pixels.</summary>
internal readonly struct Artwork(DrawingContext context)
{
    public DrawingContext DC { get; } = context;
    public static LinearGradientBrush Blend(Rgb a, Rgb b, double angle = 90) => new(a.ToColor(), b.ToColor(), angle);

    public void Rect(Brush brush, double x, double y, double w, double h, double r = 0) =>
        DC.DrawRoundedRectangle(brush, null, new Rect(x, y, w, h), r, r);

    public void Line(Brush brush, double thickness, double x, double y, double xx, double yy) =>
        DC.DrawLine(new Pen(brush, thickness), new(x, y), new(xx, yy));

    public void Oval(Brush brush, double x, double y, double rx, double ry) =>
        DC.DrawEllipse(brush, null, new(x, y), rx, ry);

    public void Shine(Rgb color, int opacity, double x, double y, double w, double h)
    {
        Oval(Glow(color, (byte)opacity), x, y, w, h);
    }

    public static RadialGradientBrush Glow(Rgb color, byte opacity)
    {
        var gradient = new RadialGradientBrush(color.ToColor(opacity), color.ToColor(0));
        gradient.GradientStops.Insert(1, new GradientStop(color.ToColor((byte)(opacity * .35)), .5));
        return gradient;
    }

    public void Ring(Brush brush, double x, double y, double radius, double line) =>
        DC.DrawEllipse(null, new Pen(brush, line), new(x, y), radius, radius);

    public void Polygon(Brush brush, params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (var pen = geometry.Open())
        {
            pen.BeginFigure(points[0], true, true);
            for (var i = 1; i < points.Length; i++) pen.LineTo(points[i], false, false);
        }
        geometry.Freeze();
        DC.DrawGeometry(brush, null, geometry);
    }

    public void Plane(double m11, double m12, double m21, double m22, double dx, double dy) =>
        DC.PushTransform(new MatrixTransform(m11, m12, m21, m22, dx, dy));
}

/// <summary>The curves stay fixed as the light changes. Only the brush colors need updating.</summary>
internal sealed class LightRibbon
{
    private readonly DrawingGroup _curves = new();
    private readonly (SolidColorBrush Brush, double Mix, byte Opacity)[] _strokes;
    private Rgb? _last;

    internal LightRibbon(double x, double y, double w, double h, double phase, int lines, int opacity)
    {
        var strokes = new List<(SolidColorBrush Brush, double Mix, byte Opacity)>(lines);
        Pen? pen = null;
        using var drawing = _curves.Open();
        for (int i = 0; i < lines; i++)
        {
            double t = i / (double)lines;
            var path = new StreamGeometry();
            using (var shape = path.Open())
            {
                shape.BeginFigure(new(x, y + h * (.65 + .32 * t)), false, false);
                shape.BezierTo(new(x + .22 * w, y + h * (1.08 - .45 * t)),
                    new(x + .28 * w, y + h * (-.28 + phase + 1.18 * t)),
                    new(x + .55 * w, y + h * (.4 + .25 * t)), true, true);
                shape.BezierTo(new(x + w * .8, y + h * (.85 - .65 * t)),
                    new(x + w * .84, y + h * (phase + .12 - .45 * t)),
                    new(x + w, y + h * (.15 + .5 * t)), true, true);
            }
            path.Freeze();
            double mix = .62 * Math.Pow(1 - t, 4);
            byte alpha = (byte)(opacity * (.08 + .92 * Math.Pow(1 - t, 3)));
            // At the end of the ribbon even a black channel mixed with white
            // rounds back to itself. Share identical pens without merging paths.
            if (mix * 255 < .5) mix = 0;
            if (pen == null || mix != 0 || strokes[^1].Mix != 0 || strokes[^1].Opacity != alpha)
            {
                var brush = new SolidColorBrush();
                strokes.Add((brush, mix, alpha));
                pen = new Pen(brush, i == 0 ? 1.35 : 1);
            }
            drawing.DrawGeometry(null, pen, path);
        }
        _strokes = strokes.ToArray();
    }

    internal void Draw(DrawingContext context, Rgb color)
    {
        Recolor(color);
        context.DrawDrawing(_curves);
    }

    internal void Recolor(Rgb color)
    {
        if (_last == color) return;
        foreach (var (brush, mix, opacity) in _strokes)
        {
            var next = color.Mix(Rgb.White, mix).ToColor(opacity);
            if (brush.Color != next) brush.Color = next;
        }
        _last = color;
    }
}
