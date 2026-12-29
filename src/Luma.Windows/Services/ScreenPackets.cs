using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using D = System.Drawing;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Luma.Windows.Services;

// The JPEG encoder and its surface exist only on the wide, active display.
// No secondary media player, decoder process, file writes or extra timer.
internal sealed class ScreenPackets : IDisposable
{
    private WideJpeg? _wide;

    internal byte[] Encode(PanelFormat format, byte[]? output, byte[]? pixels, int angle, int brightness)
    {
        EncodeInto(format, ref output, pixels, angle, brightness, exact: true);
        return output!;
    }

    // Cached frames are exact-size. In a live stream the JPEG length can
    // change on every tick. Grow a single scratch buffer up to the wire
    // limit, and hand off only the slice that belongs to this frame.
    internal int EncodeInto(PanelFormat format, ref byte[]? output, byte[]? pixels, int angle, int brightness,
        bool exact = false)
    {
        if (brightness is < 0 or > 100 || brightness > 0 && pixels?.Length != TrccPanel.PixelBytes(format))
            throw new InvalidDataException("水冷屏画面规格不匹配。");
        _ = TrccPanel.Canvas(format, angle);
        if (format == PanelFormat.Wide)
        {
            ReadOnlySpan<byte> jpeg = (_wide ??= new()).Encode(pixels, angle, brightness);
            int length = TrccPanel.Aligned(jpeg.Length);
            if (output == null || output.Length < length || (exact && output.Length != length))
                output = new byte[exact ? length : Math.Min(TrccPanel.Aligned(TrccPanel.JpegLimit - 1),
                    (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)length))];
            TrccPanel.Wide(jpeg, output.AsSpan(0, length));
            return length;
        }
        else if (format == PanelFormat.Square)
        {
            if (output?.Length != TrccPanel.SquareFrame) output = new byte[TrccPanel.SquareFrame];
            TrccPanel.Square(pixels, output, angle, brightness);
        }
        else
        {
            if (output?.Length != TrccProtocol.FrameBytes) output = new byte[TrccProtocol.FrameBytes];
            if (brightness == 0) TrccProtocol.EncodeBlack(output);
            else TrccProtocol.Encode(pixels, output, angle, brightness);
        }
        return output.Length;
    }

    internal void ReleaseEncoder()
    {
        _wide?.Dispose();
        _wide = null;
    }

    public void Dispose() => ReleaseEncoder();

    private sealed class WideJpeg : IDisposable
    {
        private static readonly ImageCodecInfo Codec =
            ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
        private readonly D.Bitmap _surface = new(TrccPanel.WideWidth, TrccPanel.WideHeight, PixelFormat.Format24bppRgb);
        private readonly MemoryStream _stream = new(64 * 1024);
        private readonly ImageAttributes _attributes = new();
        private int _level = -1;
        private EncoderParameters? _quality;
        private int _lastQuality;
        private static ReadOnlySpan<int> Levels => [88, 72, 50, 30];

        public ReadOnlySpan<byte> Encode(byte[]? source, int angle, int brightness)
        {
            var (width, height) = TrccPanel.Canvas(PanelFormat.Wide, angle);
            using (var g = D.Graphics.FromImage(_surface))
            {
                g.Clear(D.Color.Black);
                if (brightness > 0)
                {
                    var pin = GCHandle.Alloc(source!, GCHandleType.Pinned);
                    try
                    {
                        using var bitmap = new D.Bitmap(width, height, width * 4,
                            PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
                        if (_level != brightness)
                        {
                            float k = brightness / 100f;
                            _attributes.SetColorMatrix(new ColorMatrix { Matrix00 = k, Matrix11 = k, Matrix22 = k });
                            _level = brightness;
                        }
                        g.TranslateTransform(TrccPanel.WideWidth / 2, TrccPanel.WideHeight / 2);
                        g.RotateTransform(-angle);
                        g.InterpolationMode = D.Drawing2D.InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = D.Drawing2D.PixelOffsetMode.Half;
                        g.DrawImage(bitmap, new D.Rectangle(-width / 2, -height / 2, width, height),
                            0, 0, width, height, D.GraphicsUnit.Pixel, _attributes);
                    }
                    finally { pin.Free(); }
                }
            }
            foreach (int quality in Levels)
            {
                if (_lastQuality != quality)
                {
                    _quality?.Dispose();
                    _quality = new EncoderParameters(1);
                    _quality.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                    _lastQuality = quality;
                }
                _stream.SetLength(0);
                _surface.Save(_stream, Codec, _quality);
                if (_stream.Length < TrccPanel.JpegLimit) return _stream.GetBuffer().AsSpan(0, (int)_stream.Length);
            }
            throw new InvalidDataException("水冷屏 JPEG 超过传输上限。");
        }

        public void Dispose()
        {
            _quality?.Dispose();
            _attributes.Dispose();
            _surface.Dispose();
            _stream.Dispose();
        }
    }
}
