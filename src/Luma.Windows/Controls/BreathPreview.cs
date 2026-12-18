using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Vector = System.Numerics.Vector;

namespace Luma.Windows.Controls;

public sealed partial class RigPreview
{
    // Breathing only changes intensity. Rasterize the existing vector artwork
    // at a few intensities and blend into one reusable surface.
    // This affects only the illustration. Hardware colors never use these pixels.
    private BreathLayers? _layers;
    internal bool UsingLayers => _layers is { Ready: true };

    internal void DropLayers()
    {
        if (UsingLayers) InvalidateVisual();
        _layers = null;
    }

    internal void Display(Rgb value, LightingState state, bool reduceMotion)
    {
        if (reduceMotion || state.Scene.Effect != Core.Effect.Breathe || !state.Animated || value == Rgb.Black)
        {
            Color = value;
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        var size = RenderSize;
        var tint = state.Scene.Color;
        int peak = MaxChannel(tint.Scale(state.Level / 100d));
        int width = (int)Math.Round(size.Width * dpi.DpiScaleX);
        int height = (int)Math.Round(size.Height * dpi.DpiScaleY);
        int count = peak > 160 ? 4 : 3;
        if (peak < 32 || width <= 0 || height <= 0 || (long)width * height > 2097152 / count ||
            !MatchesTint(tint, value))
        {
            Color = value;
            return;
        }
        if (_layers == null || _layers.Color != tint || _layers.Level != state.Level || !_layers.Matches(size, dpi))
        {
            DropLayers();
            _layers = new BreathLayers(size, dpi, tint, state.Level, count, width, height);
        }
        var layers = _layers;
        _color = value;
        if (!layers.Ready)
        {
            // Debounce slider/colour edits and build at most one layer per
            // preview frame. Resizing never creates an unbounded size cache.
            if (layers.ShouldBuild)
            {
                try
                {
                    var visual = new DrawingVisual();
                    Recolor(layers.Next);
                    using (var dc = visual.RenderOpen())
                    {
                        dc.PushClip(new RectangleGeometry(new Rect(size), 13, 13));
                        DrawVector(dc, size.Width, size.Height);
                        dc.Pop();
                    }
                    layers.Add(visual);
                }
                catch (Exception error) when (error is InvalidOperationException or NotSupportedException
                    or System.Runtime.InteropServices.COMException)
                {
                    layers.Disabled = true;
                }
            }
            if (layers.Ready) InvalidateVisual();
            else if (_painted.HasValue) Recolor(value);
            else InvalidateVisual();
        }
        if (layers.Ready) layers.Set(MaxChannel(value));
    }

    private static int MaxChannel(Rgb color) => Math.Max(color.R, Math.Max(color.G, color.B));

    // A late preview message may arrive during a scene edit. Never tint it
    // with a stale palette.
    private static bool MatchesTint(Rgb tint, Rgb value)
    {
        var expected = tint.Scale((double)MaxChannel(value) / MaxChannel(tint));
        return Math.Abs(expected.R - value.R) <= 1 && Math.Abs(expected.G - value.G) <= 1 &&
            Math.Abs(expected.B - value.B) <= 1;
    }

    // 8-bit fixed-point interpolation. The largest numerator is 65408.
    // Premultiplied alpha keeps rounded edges identical at every light level.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void MixPixels(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> output, int mix)
    {
        var wa = new Vector<ushort>((ushort)(256 - mix));
        var wb = new Vector<ushort>((ushort)mix);
        var rounding = new Vector<ushort>(128);
        int i = 0;
        for (; i <= output.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(a[i..]), out var a0, out var a1);
            Vector.Widen(new Vector<byte>(b[i..]), out var b0, out var b1);
            var lo = (a0 * wa + b0 * wb + rounding) >> 8;
            var hi = (a1 * wa + b1 * wb + rounding) >> 8;
            Vector.Narrow(lo, hi).CopyTo(output[i..]);
        }
        for (; i < output.Length; i++)
            output[i] = (byte)((a[i] * (256 - mix) + b[i] * mix + 128) >> 8);
    }

    private sealed class BreathLayers(Size size, DpiScale dpi, Rgb tint, int level, int count, int width, int height)
    {
        private readonly byte[][] _images = new byte[count][];
        private readonly int[] _codes = new int[count];
        private int _used, _ticks, _shown = -1;
        private RenderTargetBitmap? _raster;
        private WriteableBitmap? _output;
        private byte[]? _mixed;
        internal Rgb Color => tint;
        internal int Level => level;
        internal bool Disabled { get; set; }
        internal bool Ready => _used == _images.Length;
        internal bool ShouldBuild => !Disabled && ++_ticks > 4;
        internal Rgb Next => tint.Scale(level / 100d * (.08 + .92 * _used / (count - 1)));
        internal bool Matches(Size bounds, DpiScale scale) => size == bounds &&
            dpi.DpiScaleX == scale.DpiScaleX && dpi.DpiScaleY == scale.DpiScaleY;

        internal void Add(DrawingVisual visual)
        {
            _raster ??= new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            _raster.Clear();
            _raster.Render(visual);
            var pixels = new byte[width * height * 4];
            _raster.CopyPixels(pixels, width * 4, 0);
            _codes[_used] = MaxChannel(Next);
            if (_used + 1 == count)
            {
                _raster = null;
                _output = new WriteableBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32, null);
                // Reuse complete scan lines within 64 KiB (at least one row).
                int stride = width * 4;
                _mixed = new byte[stride * Math.Clamp(65536 / stride, 1, height)];
            }
            _images[_used++] = pixels;
        }

        internal void Set(int code)
        {
            if (code == _shown) return;
            int low = 0;
            while (low + 2 < count && _codes[low + 1] <= code) low++;
            int mix = Math.Clamp((code - _codes[low]) * 256 / (_codes[low + 1] - _codes[low]), 0, 256);
            int stride = width * 4;
            int rows = _mixed!.Length / stride;
            // Hold one lock for the entire frame so WPF never displays a
            // mixture of two brightness levels.
            _output!.Lock();
            GCHandle pin = default;
            try
            {
                // The Array overload boxes the first byte on each call.
                // Pin just once for this synchronous update.
                pin = GCHandle.Alloc(_mixed, GCHandleType.Pinned);
                var source = pin.AddrOfPinnedObject();
                for (int y = 0; y < height; y += rows)
                {
                    int lines = Math.Min(rows, height - y);
                    MixPixels(_images[low].AsSpan(y * stride), _images[low + 1].AsSpan(y * stride),
                        _mixed.AsSpan(0, lines * stride), mix);
                    _output.WritePixels(new Int32Rect(0, 0, width, lines), source, lines * stride, stride, 0, y);
                }
                _shown = code;
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                _output.Unlock();
            }
        }

        internal void Draw(DrawingContext dc, Rect bounds)
        {
            dc.DrawImage(_output!, bounds);
        }
    }
}
