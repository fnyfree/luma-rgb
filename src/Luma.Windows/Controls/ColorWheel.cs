using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Luma.Windows.Controls;

public sealed class ColorWheel : FrameworkElement
{
    private static readonly Lazy<BitmapSource> Spectrum = new(CreateSpectrum);
    private Rgb _color = Scene.Default.Color;
    private double _hue = 205;

    public ColorWheel()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
        AutomationProperties.SetName(this, "色轮，左右调整色相，上下调整饱和度");
        ToolTip = "拖动选择颜色。方向键微调，按住 Shift 加大步长。";
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    public event Action<Rgb>? Changed;
    public Rgb Color
    {
        get => _color;
        set
        {
            if (value == _color) return;
            _color = value;
            var hsv = value.ToHsv();
            if (hsv.Saturation > .001) _hue = hsv.Hue;
            InvalidateVisual();
        }
    }

    private static BitmapSource CreateSpectrum()
    {
        const int size = 512;
        const double radius = size / 2d;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var dx = (x + .5 - radius) / radius;
            var dy = (y + .5 - radius) / radius;
            var saturation = Math.Sqrt(dx * dx + dy * dy);
            if (saturation > 1) continue;
            var hue = Math.Atan2(dy, dx) * 180 / Math.PI + 90;
            var rgb = Rgb.FromHsv(hue, saturation);
            var index = 4 * (y * size + x);
            pixels[index] = rgb.B;
            pixels[index + 1] = rgb.G;
            pixels[index + 2] = rgb.R;
            pixels[index + 3] = (byte)(255 * Math.Clamp((1 - saturation) * radius, 0, 1));
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, 4 * size);
        bitmap.Freeze();
        return bitmap;
    }

    private double Radius => Math.Max(1, Math.Min(ActualWidth, ActualHeight) / 2 - 9);
    protected override void OnRender(DrawingContext dc)
    {
        var r = Radius;
        var cx = ActualWidth / 2;
        var cy = ActualHeight / 2;
        var hsv = _color.ToHsv();
        var angle = (_hue - 90) * Math.PI / 180;
        var point = new Point(cx + Math.Cos(angle) * hsv.Saturation * r, cy + Math.Sin(angle) * hsv.Saturation * r);
        dc.DrawImage(Spectrum.Value, new Rect(cx - r, cy - r, 2 * r, 2 * r));
        if (IsKeyboardFocused) dc.DrawEllipse(null, new Pen(Theme.Get("Accent"), 1.5), new(cx, cy), r + 4, r + 4);
        dc.DrawEllipse(null, new Pen(Rgb.Black.Brush(92), 3.5), point, 8.25, 8.25);
        dc.DrawEllipse(_color.Brush(), new Pen(Brushes.White, 2.5), point, 7.7, 7.7);
    }

    private void Select(Point p)
    {
        double dx = p.X - ActualWidth / 2, dy = p.Y - ActualHeight / 2;
        _hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 450) % 360;
        var saturation = Math.Clamp(Math.Sqrt(dx * dx + dy * dy) / Radius, 0, 1);
        var color = Rgb.FromHsv(_hue, saturation);
        if (Color == color) return;
        Color = color;
        Changed?.Invoke(color);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if ((e.GetPosition(this) - new Point(ActualWidth / 2, ActualHeight / 2)).Length > Radius + 9) return;
        Focus();
        CaptureMouse();
        Select(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Select(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnKeyDown(KeyEventArgs e)
    {
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        var saturation = _color.ToHsv().Saturation;
        switch (e.Key)
        {
            case Key.Left: _hue -= step; break;
            case Key.Right: _hue += step; break;
            case Key.Up: saturation += step * .01; break;
            case Key.Down: saturation -= step * .01; break;
            default: return;
        }
        e.Handled = true;
        Color = Rgb.FromHsv(_hue, saturation);
        Changed?.Invoke(Color);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
