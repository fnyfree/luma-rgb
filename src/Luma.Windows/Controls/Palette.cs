namespace Luma.Windows.Controls;

internal static class Palette
{
    internal static Color ToColor(this Rgb rgb, byte alpha = 255) => Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B);

    internal static SolidColorBrush Brush(this Rgb rgb, byte alpha = 255)
    {
        var brush = new SolidColorBrush(rgb.ToColor(alpha));
        brush.Freeze();
        return brush;
    }
}
