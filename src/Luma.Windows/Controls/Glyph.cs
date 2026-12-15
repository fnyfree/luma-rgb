using System.Windows.Documents;

namespace Luma.Windows.Controls;

/// <summary>Small scalable line icons, independent of the installed symbol font.</summary>
public sealed class Glyph : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(string),
        typeof(Glyph), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Glyph), new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    private static readonly Dictionary<string, Geometry> Icons = new();
    private static Geometry Outline(string name)
    {
        if (Icons.TryGetValue(name, out var icon)) return icon;
        var data = name switch
        {
            "Light" => "M8.5,16 C8.5,14 5.5,13 5.5,8.8 A6.5,6.5 0 1 1 18.5,8.8 C18.5,13 15.5,14 15.5,16 Z M9,19 H15 M10,22 H14 M12,16 V12 M10,10 L12,12 14,10",
            "Library" => "M4,4 Q2.5,4 2.5,5.5 V15.5 Q2.5,17 4,17 H16 Q17.5,17 17.5,15.5 V5.5 Q17.5,4 16,4 Z M6.5,20.5 H19 Q21.5,20.5 21.5,18 V7 M3,14 L7,10 10,13 13.5,9.5 17,13 M7.5,7 H7.51",
            "Clock" => "M21.5,12 A9.5,9.5 0 1 1 2.5,12 A9.5,9.5 0 1 1 21.5,12 M12,6 V12 L16,14.5",
            "Device" => "M4.5,3.5 H19.5 Q21.5,3.5 21.5,5.5 V14.5 Q21.5,16.5 19.5,16.5 H4.5 Q2.5,16.5 2.5,14.5 V5.5 Q2.5,3.5 4.5,3.5 Z M12,17 V21 M8,21 H16 M3,13 H21",
            "Chip" => "M6,5 H18 Q19,5 19,6 V18 Q19,19 18,19 H6 Q5,19 5,18 V6 Q5,5 6,5 M9,9 H15 V15 H9 Z M9,2 V5 M15,2 V5 M9,19 V22 M15,19 V22 M2,9 H5 M2,15 H5 M19,9 H22 M19,15 H22",
            "Settings" => "M9.5,2 L14.5,2 15,4.5 17.3,5.8 19.7,5 22,9 20,10.7 20,13.3 22,15 19.7,19 17.3,18.2 15,19.5 14.5,22 9.5,22 9,19.5 6.7,18.2 4.3,19 2,15 4,13.3 4,10.7 2,9 4.3,5 6.7,5.8 9,4.5 Z M15.5,12 A3.5,3.5 0 1 1 8.5,12 A3.5,3.5 0 1 1 15.5,12",
            "Bookmark" => "M6,21 V5 Q6,3 8,3 H16 Q18,3 18,5 V21 L12,17 Z M9.5,10 H14.5 M12,7.5 V12.5",
            "Power" => "M12,2 V11 M6.5,5.5 A9,9 0 1 0 17.5,5.5",
            "Plus" => "M12,5 V19 M5,12 H19",
            "Remove" => "M4,6 H20 M9,6 V3 H15 V6 M6,6 L7,21 H17 L18,6 M10,10 V17 M14,10 V17",
            "Check" => "M4,12 L9,17 20,6",
            "Edit" => "M4,15 L16.5,2.5 21.5,7.5 9,20 3,21 Z M14,5 L19,10",
            "Chevron" => "M9,5 L16,12 9,19",
            "Back" => "M10,5 L3,12 10,19 M4,12 H21",
            "Panel" => "M5,3 H19 Q22,3 22,6 V17 Q22,20 19,20 H5 Q2,20 2,17 V6 Q2,3 5,3 Z M5,13 H8 L10,8 13,16 15,11 16.5,13 H19",
            "Pause" => "M8,5 V19 M16,5 V19",
            "Down" => "M5,9 L12,16 19,9",
            "Up" => "M5,15 L12,8 19,15",
            "Refresh" => "M20.5,10 A8.6,8.6 0 1 0 20,16 M20.5,4 V10 H14.5",
            "Breathe" => "M2,12 C6,12 5,5 8,5 C11.5,5 11.5,19 15.5,19 C18.5,19 18,12 22,12",
            "Solid" => "M20.5,12 A8.5,8.5 0 1 1 3.5,12 A8.5,8.5 0 1 1 20.5,12 M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12",
            "Fade" => "M14.5,12 A6,6 0 1 1 2.5,12 A6,6 0 1 1 14.5,12 M21.5,12 A6,6 0 1 1 9.5,12 A6,6 0 1 1 21.5,12",
            "Spectrum" => "M2,17 A10,10 0 0 1 22,17 M5.5,17 A6.5,6.5 0 0 1 18.5,17 M9,17 A3,3 0 0 1 15,17",
            "Sun" => "M17,12 A5,5 0 1 1 7,12 A5,5 0 1 1 17,12 M12,2 V4 M12,20 V22 M2,12 H4 M20,12 H22 M5,5 L6.5,6.5 M17.5,17.5 L19,19 M5,19 L6.5,17.5 M17.5,6.5 L19,5",
            "Speed" => "M3.5,18 A9.5,9.5 0 1 1 20.5,18 H3.5 M12,14 L17,9 M6,11 L7,12 M12,6 V8",
            "Color" => "M12,2 C6,2 2,6 2,12 S7,22 12,22 C17,22 13,17 16,16 C19,15 22,17 22,11 C22,6 17,2 12,2 Z M7,10 H7.5 M10,7 H10.5 M14,7 H14.5 M17,10 H17.5",
            "Copy" => "M9,8 H19 Q21,8 21,10 V19 Q21,21 19,21 H9 Q7,21 7,19 V10 Q7,8 9,8 M4,16 Q3,16 3,14 V5 Q3,3 5,3 H14 Q16,3 16,5",
            "Paste" => "M8,5 H5 Q3,5 3,7 V19 Q3,21 5,21 H17 Q19,21 19,19 V7 Q19,5 17,5 H14 M8,3 H14 V7 H8 Z M7,12 H15 M7,16 H12",
            "Import" => "M12,2 V15 M6.5,9.5 L12,15 17.5,9.5 M3,15 V19 Q3,21 5,21 H19 Q21,21 21,19 V15",
            "Export" => "M12,15 V2 M6.5,7.5 L12,2 17.5,7.5 M3,15 V19 Q3,21 5,21 H19 Q21,21 21,19 V15",
            "Folder" => "M3,6 Q3,4 5,4 H10 L12,6 H19 Q21,6 21,8 V18 Q21,20 19,20 H5 Q3,20 3,18 Z M3,9 H21",
            "Open" => "M12,4 H5 Q3,4 3,6 V19 Q3,21 5,21 H18 Q20,21 20,19 V12 M15,3 H21 V9 M11,13 L21,3",
            "Lock" => "M6,10 H18 Q20,10 20,12 V19 Q20,21 18,21 H6 Q4,21 4,19 V12 Q4,10 6,10 M7.5,10 V7 A4.5,4.5 0 1 1 16.5,7 V10 M12,14 V17",
            "Moon" => "M10,3 A9.5,9.5 0 1 0 21,15 Q10,17 10,3 Z",
            "Start" => "M7,4 L21,12 7,20 Z",
            "Preview" => "M2,12 Q12,-3 22,12 Q12,27 2,12 Z M15.5,12 A3.5,3.5 0 1 1 8.5,12 A3.5,3.5 0 1 1 15.5,12",
            "Info" => "M21.5,12 A9.5,9.5 0 1 1 2.5,12 A9.5,9.5 0 1 1 21.5,12 M12,11 V16 M12,7 V7.6",
            "Warning" => "M10.6,4 Q12,1.6 13.4,4 L21.5,18 Q22.8,20.5 20,20.5 H4 Q1.2,20.5 2.5,18 Z M12,9 V13.5 M12,16.4 V16.9",
            "Dimm" => "M2,6 H22 V16 H2 Z M5,9 V12 M9,9 V12 M13,9 V12 M17,9 V12 M4,16 V18 M7,16 V18 M10,16 V18 M15,16 V18 M18,16 V18 M21,16 V18",
            "Gpu" => "M2,3 V21 M2,6 H21 V17 H2 M5,17 V19 H13 V17 M11,11.5 A2.5,2.5 0 1 1 6,11.5 A2.5,2.5 0 1 1 11,11.5 M18,11.5 A2.5,2.5 0 1 1 13,11.5 A2.5,2.5 0 1 1 18,11.5",
            "Strip" => "M2,8 H22 V16 H2 Z M6,11 V13 M12,11 V13 M18,11 V13",
            "Mouse" => "M5.5,9 A6.5,6.5 0 0 1 18.5,9 V15 A6.5,6.5 0 0 1 5.5,15 Z M12,6 V10 M6,12 H18",
            "Mousemat" => "M5,4 H19 Q22,4 22,7 V17 Q22,20 19,20 H5 Q2,20 2,17 V7 Q2,4 5,4 Z M14,9 A2,2 0 0 1 18,9 V13 A2,2 0 0 1 14,13 Z",
            "Headphones" => "M3,15 V11 A9,9 0 0 1 21,11 V15 M3,13 Q3,12 5,12 H8 V20 H6 Q3,20 3,17 Z M21,13 Q21,12 19,12 H16 V20 H18 Q21,20 21,17 Z",
            "Speaker" => "M7,2 H17 Q19,2 19,4 V20 Q19,22 17,22 H7 Q5,22 5,20 V4 Q5,2 7,2 Z M13,7 A1,1 0 1 1 11,7 A1,1 0 1 1 13,7 M16,15 A4,4 0 1 1 8,15 A4,4 0 1 1 16,15",
            "Mic" => "M8.5,6 A3.5,3.5 0 0 1 15.5,6 V11 A3.5,3.5 0 0 1 8.5,11 Z M5,10 V11 A7,7 0 0 0 19,11 V10 M12,18 V22 M9,22 H15",
            "Case" => "M6,2 H18 V22 H6 Z M9,6 H12 M15,6 H15.1 M15.5,15 A3.5,3.5 0 1 1 8.5,15 A3.5,3.5 0 1 1 15.5,15",
            "Fan" => "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 M14,12 A2,2 0 1 1 10,12 A2,2 0 1 1 14,12 M11,10 C7,4 15,3 15,6 Q12,7 13,10 M14,11 C20,7 21,15 18,15 Q17,12 14,13 M13,14 C17,20 9,21 9,18 Q12,17 11,14 M10,13 C4,17 3,9 6,9 Q7,12 10,11",
            "Gamepad" => "M9,6 H15 C19,3 21,7 22,16 Q22,22 16,16 H8 Q2,22 2,16 C3,7 5,3 9,6 Z M6,11 H10 M8,9 V13 M15,12 H15.1 M17.5,9.5 H17.6",
            "Laptop" => "M4,17 V5 H20 V17 M2,17 H22 L20,20 H4 Z M10,17 H14",
            "Drive" => "M2,13 L5.5,5 H18.5 L22,13 V19 H2 Z M2,13 H22 M15,16 H15.1 M18,16 H18.1",
            "Plug" => "M8,3 V9 M16,3 V9 M5,9 H19 V11 A7,7 0 0 1 5,11 Z M12,18 V22",
            "Virtual" => "M12,2 L21,7 V17 L12,22 3,17 V7 Z M3,7 L12,12 21,7 M12,12 V22",
            "Keyboard" => "M4,5 H20 Q22,5 22,7 V17 Q22,19 20,19 H4 Q2,19 2,17 V7 Q2,5 4,5 M6,9 H6.5 M10,9 H10.5 M14,9 H14.5 M18,9 H18.5 M6,12 H6.5 M10,12 H10.5 M14,12 H14.5 M18,12 H18.5 M8,15 H16",
            "Minimize" => "M4,12 H20",
            "Maximize" => "M5,5 H19 V19 H5 Z",
            "Restore" => "M4,8 H16 V20 H4 Z M8,8 V4 H20 V16 H16",
            "Close" => "M5,5 L19,19 M19,5 L5,19",
            _ => "M12,11 V13"
        };
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return Icons[name] = geometry;
    }

    protected override Size MeasureOverride(Size availableSize) => new(18, 18);

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        dc.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        dc.PushTransform(new ScaleTransform(size / 24, size / 24));
        var stroke = new Pen(Foreground, 1.7)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        dc.DrawGeometry(null, stroke, Outline(Kind));
        dc.Pop();
        dc.Pop();
    }
}

public sealed class BrandMark : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        dc.PushTransform(new ScaleTransform(ActualWidth / 64, ActualHeight / 64));
        Draw(dc);
        dc.Pop();
    }

    public static void Draw(DrawingContext dc)
    {
        static LinearGradientBrush Gradient(string a, string b, double angle) =>
            new(Rgb.Parse(a).ToColor(), Rgb.Parse(b).ToColor(), angle);
        dc.DrawGeometry(Gradient("73FFF0", "368FFF", 77), null,
            Geometry.Parse("M5,43 L22,9 Q25,3 31,3 Q38,3 41,10 L45,18 L26,54 Q21,62 12,58 Q0,54 5,43 Z"));
        dc.DrawGeometry(Gradient("4772FF", "B269FF", 16), null,
            Geometry.Parse("M12,58 Q5,55 4,49 Q7,41 19,40 H50 Q61,40 61,50 Q61,60 50,60 H20 Q15,60 12,58 Z"));
        dc.DrawGeometry(Gradient("FFA4E7", "A977FF", 63), null,
            Geometry.Parse("M22,9 Q31,-3 41,10 L59,44 Q65,55 54,59 Q46,62 41,54 L24,20 Q20,13 22,9 Z"));
        dc.DrawGeometry(Gradient("EFA4FF", "8E60FF", 44), null,
            Geometry.Parse("M34,40 H50 C64,40 64,60 50,60 Q44,60 41,54 Z"));
    }
}
