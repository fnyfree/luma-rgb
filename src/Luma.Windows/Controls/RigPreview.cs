namespace Luma.Windows.Controls;

/// <summary>Entirely vector-drawn. No external images, network or device-specific artwork.</summary>
public sealed partial class RigPreview : FrameworkElement
{
    private Rgb _color = Scene.Default.Color;
    public Rgb Color
    {
        get => _color;
        set
        {
            DropLayers();
            if (_color == value) return;
            _color = value;
            // WPF keeps the brushes referenced by the recorded drawing. Changes to
            // them update the composition without invalidating layout on every tick.
            if (_painted.HasValue) Recolor(value);
            else InvalidateVisual();
        }
    }

    private static readonly Rgb Ink = new(9, 13, 23);
    private static readonly Rgb Metal = new(50, 58, 76);
    private static readonly Rgb Steel = new(100, 114, 146);
    private static readonly Rgb White = Rgb.White;
    private static readonly Rgb Black = Rgb.Black;
    private readonly LightRibbon _halo = new(-84, 9, 720, 177, .28, 27, 22);
    private readonly LightRibbon _ambient = new(-125, 44, 755, 143, .07, 20, 32);
    private readonly LightRibbon _sky = new(-67, -36, 296, 176, .08, 54, 178);
    private readonly LightRibbon _wave = new(-64, 5, 283, 114, .16, 38, 183);
    private readonly LightRibbon _edge = new(-64, 22, 291, 89, -.06, 33, 167);

    // The desk is the same size in logical coordinates for every layout. Keep one
    // drawing per control and recolor only its lights. No cache keyed by RGB value.
    private readonly record struct Lighting(Rgb Primary, Rgb Accent, Rgb Shine, Rgb Base, double Level);
    private readonly List<Action<Lighting>> _tints = [];
    private readonly DrawingGroup _desk = new(), _fan = new(), _screenLines = new();
    private readonly LinearGradientBrush _backdrop, _fade;
    private readonly RadialGradientBrush _right, _top, _left;
    private RectangleGeometry? _clip;
    private Rgb? _painted;

    public RigPreview()
    {
        // Navigation retains the Home page. Release its animation buffers
        // until the preview is actually shown again.
        Unloaded += (_, _) => DropLayers();
        _backdrop = Blend(p => p.Base, _ => new Rgb(11, 16, 30), 5);
        _right = Glow(Primary, 90);
        _top = Glow(Accent, 51);
        _left = Glow(Accent, 46);
        _fade = new LinearGradientBrush(Colors.Black, Colors.Transparent, 0);
        _fade.GradientStops.Insert(1, new GradientStop(Colors.Black, .4));

        using (var lines = _screenLines.Open())
        {
            _sky.Draw(lines, Black);
            _wave.Draw(lines, Black);
            _edge.Draw(lines, Black);
        }
        using (var fan = _fan.Open()) DrawFan(new Artwork(fan));
        using var desk = _desk.Open();
        DrawDesk(new Artwork(desk));
    }

    private static Rgb Primary(Lighting p) => p.Primary;
    private static Rgb Accent(Lighting p) => p.Accent;

    // Register brush updates once, when recording geometry. Several shapes can use
    // the same brush (for example, all the key legends or all five fan rings).
    private SolidColorBrush Solid(Func<Lighting, Color> color)
    {
        var brush = new SolidColorBrush();
        _tints.Add(p =>
        {
            var next = color(p);
            if (brush.Color != next) brush.Color = next;
        });
        return brush;
    }

    private static void SetStop(GradientStop stop, Color color)
    {
        if (stop.Color != color) stop.Color = color;
    }

    private LinearGradientBrush Blend(Func<Lighting, Rgb> start, Func<Lighting, Rgb> end, double angle = 90)
    {
        var brush = Artwork.Blend(Black, Black, angle);
        var stops = brush.GradientStops;
        _tints.Add(p =>
        {
            SetStop(stops[0], start(p).ToColor());
            SetStop(stops[1], end(p).ToColor());
        });
        return brush;
    }

    private RadialGradientBrush Glow(Func<Lighting, Rgb> source, byte opacity)
    {
        var brush = Artwork.Glow(Black, opacity);
        var stops = brush.GradientStops;
        _tints.Add(p =>
        {
            var color = source(p);
            SetStop(stops[0], color.ToColor(opacity));
            SetStop(stops[1], color.ToColor((byte)(opacity * .35)));
            SetStop(stops[2], color.ToColor(0));
        });
        return brush;
    }

    private void Recolor(Rgb color)
    {
        var (hue, saturation, value) = color.ToHsv();
        var accent = Rgb.FromHsv(hue + (hue < 65 ? -43 : 44), Math.Min(1, saturation * 1.12), value);
        var shine = color.Mix(White, .78 * value);
        var baseTone = new Rgb(20, 29, 49).Mix(color, .115);
        var lighting = new Lighting(color, accent, shine, baseTone, value);
        foreach (var tint in _tints) tint(lighting);
        SetStop(_fade.GradientStops[0], baseTone.ToColor());
        SetStop(_fade.GradientStops[1], baseTone.ToColor(237));
        SetStop(_fade.GradientStops[2], baseTone.ToColor(0));
        _halo.Recolor(accent);
        _ambient.Recolor(color);
        if (_painted == null || (_painted == Black) != (color == Black))
            _screenLines.Opacity = value > 0 ? 1 : 0;
        if (value > 0)
        {
            _sky.Recolor(accent);
            _wave.Recolor(color);
            _edge.Recolor(shine);
        }
        _painted = color;
    }

    protected override void OnRender(DrawingContext dc) => Paint(dc, ActualWidth, ActualHeight);

    internal void Paint(DrawingContext dc, double width, double height)
    {
        if (width < 1 || height < 1) return;
        var bounds = new Rect(0, 0, width, height);
        if (_clip == null || _clip.Rect != bounds)
        {
            _clip = new RectangleGeometry(bounds, 13, 13);
            _clip.Freeze();
        }
        if (_layers is { Ready: true } layers && layers.Matches(bounds.Size, VisualTreeHelper.GetDpi(this)))
            layers.Draw(dc, bounds);
        else
        {
            dc.PushClip(_clip);
            if (_painted != _color) Recolor(_color);
            DrawVector(dc, width, height);
            dc.Pop();
        }
    }

    private void DrawVector(DrawingContext dc, double width, double height)
    {
        var a = new Artwork(dc);
        a.Rect(_backdrop, 0, 0, width, height);
        a.Oval(_right, width * .74, height * .49, width * .55, height * .96);
        a.Oval(_top, width * .52, height * .1, width * .43, height);
        a.Oval(_left, width * .1, height * 1.3, width * .65, height);
        double scale = Math.Min(width / 760, height / 210);
        a.Plane(scale, 0, 0, scale, width - 556 * scale, (height - 210 * scale) * .5);
        dc.DrawDrawing(_desk);
        dc.Pop();
        a.Rect(_fade, 0, 0, width * .57, height);
    }

    private void DrawDesk(Artwork a)
    {
        var dc = a.DC;
        a.Oval(Glow(Primary, 117), 365, 149, 259, 147);
        a.Oval(Glow(Accent, 98), 472, 64, 136, 105);
        _halo.Draw(dc, Black);
        _ambient.Draw(dc, Black);
        var floorMask = new LinearGradientBrush(Colors.Transparent, Colors.White, 0);
        floorMask.GradientStops.Add(new GradientStop(Colors.White, .33));
        dc.PushOpacityMask(floorMask);
        a.Rect(Blend(p => new Rgb(20, 28, 43).Mix(p.Primary, .12), _ => Ink), -120, 154, 725, 130);
        a.Line(White.Brush(15), .75, -120, 154, 605, 154);
        dc.Pop();
        a.Oval(Glow(Primary, 105), 369, 174, 222, 39);
        a.Oval(Glow(Accent, 70), 222, 180, 181, 32);
        a.Shine(Black, 215, 301, 183, 203, 22);
        DrawDisplay(a);
        DrawTower(a);
        DrawKeyboard(a);
    }

    private void DrawDisplay(Artwork a)
    {
        a.Oval(Black.Brush(116), 250, 171, 58, 5);
        a.Rect(Artwork.Blend(Ink, Metal, 0), 243, 119, 13, 49);
        a.Line(Steel.Brush(190), 1, 244, 140, 244, 165);
        a.Polygon(Black.Brush(), new(241, 163), new(259, 163), new(294, 171), new(204, 172));
        a.Polygon(Artwork.Blend(Metal, Ink), new(241, 163), new(259, 163), new(293, 169), new(206, 170));
        a.Line(Steel.Brush(112), .8, 206, 170, 293, 169);
        a.Plane(1, -.013, 0, 1, 143, 34);
        a.Rect(Black.Brush(), 0, 0, 211, 122, 4.4);
        a.Rect(Blend(p => Steel.Mix(p.Primary, .23), _ => Metal, 16), 0, 0, 210, 121, 4);
        a.Rect(Ink.Brush(), .7, .95, 209, 120, 3.6);
        a.DC.PushClip(new RectangleGeometry(new Rect(4, 4, 202, 111), 1, 1));
        a.Rect(Blend(_ => Ink, p => Ink.Mix(p.Accent, .47), 71), 4, 4, 202, 111);
        a.Oval(Glow(Primary, 208), 112, 88, 148, 58);
        a.Oval(Glow(Accent, 208), 192, 61, 96, 95);
        a.Oval(Glow(Primary, 143), 51, 46, 78, 87);
        a.DC.DrawDrawing(_screenLines);
        a.Polygon(White.Brush(10), new(3, 3), new(145, 3), new(88, 116), new(3, 116));
        a.DC.Pop();
        a.Line(Metal.Brush(), 1, 4, 116, 206, 116);
        a.Line(Steel.Brush(156), 1.6, 100, 118, 110, 118);
        a.Oval(Solid(p => p.Shine.ToColor()), 201, 118, .7, .7);
        a.DC.Pop();
    }

    private void DrawTower(Artwork a)
    {
        var dark = Ink.Brush();
        var rim = Solid(p => Steel.Mix(p.Primary, .34).ToColor(179));
        var light = Solid(p => p.Shine.ToColor());
        var glow = Solid(p => p.Primary.ToColor());
        a.Shine(Black, 255, 442, 179, 106, 14);
        a.Oval(Glow(Primary, 91), 460, 183, 93, 16);
        a.Rect(Black.Brush(), 382, 164, 19, 13, 2);
        a.Rect(Black.Brush(), 444, 171, 16, 13, 2);
        a.Rect(Black.Brush(), 490, 166, 12, 12, 2);
        a.Polygon(Artwork.Blend(Metal, Ink, 105), new(372, 27), new(429, 15), new(510, 22), new(454, 35));
        for (int i = 0; i < 18; i++)
            a.Line(Black.Brush(176), 1.25, 386 + i * 3.4, 27 + i * .31, 429 + i * 3.4, 17 + i * .31);
        a.Line(rim, .9, 372, 27, 429, 15);
        a.Line(rim, .8, 429, 15, 510, 22);

        // Tinted glass panel, cooler, memory and graphics card.
        a.Plane(1, .088, 0, 1, 372, 27);
        a.Rect(dark, 0, 0, 83, 146);
        a.Rect(Blend(p => Ink.Mix(p.Primary, .18), _ => Ink, 42), 4, 5, 75, 135, 1);
        a.Rect(Black.Brush(124), 14, 20, 52, 78, 2);
        a.Oval(Glow(Primary, 119), 37, 46, 58, 61);
        for (int i = 0; i < 14; i++)
            a.Line(Metal.Brush(181), .7, 18, 18 + i * 4.5, 65, 18 + i * 4.5);
        Fan(a, 16, 31, 13.5);
        a.Line(dark, 3, 41, 40, 53, 11);
        a.Line(dark, 3, 45, 40, 60, 11);
        Fan(a, 40, 43, 11);
        for (int i = 0; i < 2; i++)
        {
            a.Rect(dark, 55 + i * 6, 24, 5, 39, 1);
            a.Rect(glow, 56 + i * 6, 25, 3.5, 35, 1.2);
            a.Rect(light, 56.5 + i * 6, 26, 1.8, 33, .7);
        }
        a.Rect(Artwork.Blend(Metal, Black), 6, 72, 62, 17, 1);
        for (int i = 0; i < 15; i++) a.Line(Steel.Brush(99), .6, 9 + i * 2, 76, 9 + i * 2, 82);
        a.Rect(glow, 38, 75, 29, 2.2, .8);
        a.Line(light, .8, 40, 76, 65, 76);
        a.Oval(Glow(Primary, 97), 42, 90, 51, 31);
        a.Rect(Blend(p => Metal.Mix(p.Primary, .06), _ => Ink, 118), 4, 109, 75, 31);
        a.Line(glow, 1.5, 5, 109, 77, 109);
        a.Line(rim, .5, 4, 139, 78, 139);
        for (int i = 0; i < 20; i++) a.Line(Black.Brush(148), .9, 32 + i * 2, 116, 29 + i * 2, 131);
        a.Polygon(White.Brush(12), new(4, 5), new(64, 5), new(13, 139), new(4, 139));
        a.Line(rim, .9, 0, 0, 82, 0);
        a.Line(rim, .9, 0, 0, 0, 144);
        foreach (var x in new[] { 3, 79 })
        foreach (var y in new[] { 4, 142 }) a.Oval(Steel.Brush(190), x, y, .88, .88);
        a.DC.Pop();

        // Mesh front with lit fan rings.
        a.Plane(1, -.21, 0, 1, 454, 34);
        a.Rect(Artwork.Blend(Ink, Metal, 10), 0, 0, 56, 146, 1.4);
        a.Rect(Black.Brush(), 2, 2, 51, 142, 1);
        a.Rect(Blend(p => Metal.Mix(p.Primary, .1), _ => Ink), 4, 4, 47, 138);
        for (int i = 0; i < 3; i++) Fan(a, 27.5, 28.2 + i * 45, 21.8);
        a.Line(rim, 1, 0, 0, 55, 0);
        a.Line(rim, 1, 55, 0, 55, 144);
        a.Line(rim, .9, 0, 0, 0, 145);
        a.Line(glow, 1, 2.8, 8, 2.8, 137);
        a.DC.Pop();
    }

    private void Fan(Artwork a, double x, double y, double r)
    {
        a.Plane(r / 20, 0, 0, r / 20, x, y);
        a.DC.DrawDrawing(_fan);
        a.DC.Pop();
    }

    private void DrawFan(Artwork a)
    {
        a.Oval(Ink.Brush(), 0, 0, 20, 20);
        a.Oval(Glow(Primary, 164), 0, 0, 28, 28);
        var blade = Blend(p => Ink.Mix(p.Primary, .48), _ => Ink, 76);
        var bladeShape = Geometry.Parse("M2,1 Q-1,-10 8,-13 A15,15 0 0 0 -2,-15 Q-7,-4 2,1 Z");
        bladeShape.Freeze();
        for (var i = 0; i < 9; i++)
        {
            a.DC.PushTransform(new RotateTransform(i * 40));
            a.DC.DrawGeometry(blade, null, bladeShape);
            a.DC.Pop();
        }
        a.Ring(Solid(p => p.Primary.ToColor(150)), 0, 0, 16, 5.3);
        a.Ring(Blend(Primary, p => p.Shine, 45), 0, 0, 16.7, 2.9);
        a.Ring(Solid(p => p.Shine.ToColor((byte)(p.Level * 255))), 0, 0, 17, .78);
        a.Oval(Ink.Brush(), 0, 0, 5.4, 5.4);
        a.Ring(Solid(p => p.Primary.ToColor(190)), 0, 0, 5.4, .8);
        a.Oval(Solid(p => Metal.Mix(p.Primary, .29).ToColor()), 0, 0, 3.4, 3.4);
    }

    private void DrawKeyboard(Artwork a)
    {
        a.Oval(Glow(Primary, 81), 260, 191, 135, 15);
        a.Plane(1, -.018, -.48, .43, 181, 178);
        a.Rect(Black.Brush(), 0, 5, 158, 44, 4);
        a.Rect(Solid(p => p.Primary.ToColor(177)), 0, 4, 158, 42, 3);
        a.Rect(Artwork.Blend(Metal, Ink), 0, 0, 158, 43, 3);
        var key = new Rgb(31, 39, 55).Brush();
        var gap = Solid(p => p.Primary.ToColor(199));
        var letter = Solid(p => p.Shine.ToColor((byte)(230 * p.Level)));
        for (int y = 0; y < 5; y++)
        for (int x = 0; x < 16; x++)
        {
            if (y == 4 && x is >= 5 and <= 9) continue;
            var w = y == 4 && x == 4 ? 56.2 : 8.2;
            var left = 3 + x * 9.55;
            var top = 2 + y * 8.1;
            a.Rect(gap, left - .42, top + .45, w + .87, 7.2, 1);
            a.Rect(key, left, top, w, 6.4, .88);
            a.Rect(letter, left + w * .33, top + 2.2, w * .34, 1.2);
        }
        a.DC.Pop();
        a.Oval(Glow(Primary, 92), 369, 194, 34, 9);
        a.Plane(1, 0, -.25, 1, 370, 186);
        a.Oval(Black.Brush(), 0, 3, 13, 7.8);
        a.Oval(Solid(p => p.Primary.ToColor()), 0, 1.8, 13, 7.9);
        a.Oval(Artwork.Blend(Metal, Ink, 52), 0, .3, 13, 8.1);
        a.Line(Black.Brush(), .8, 0, -7.6, 0, -.5);
        a.Rect(Solid(p => p.Shine.ToColor()), -.9, -6.5, 1.8, 3, .75);
        a.DC.Pop();
    }
}
