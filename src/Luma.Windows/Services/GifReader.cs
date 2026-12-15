using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using D = System.Drawing;

namespace Luma.Windows.Services;

// WIC returns local frame rectangles. Composite them on the logical screen before sampling,
// including transparent pixels and restore-background / restore-previous disposal.
internal static class GifReader
{
    private static int Field(BitmapMetadata? meta, string path, int fallback = 0)
    {
        if (meta == null || !meta.ContainsQuery(path)) return fallback;
        return meta.GetQuery(path) switch { ushort u => u, byte b => b, _ => fallback };
    }

    public static int Convert(string path, ScreenClip.ClipWriter writer, CancellationToken cancel)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(input);
        string header = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(6));
        int w = reader.ReadUInt16(), h = reader.ReadUInt16();
        if (header is not ("GIF87a" or "GIF89a") || w is < 1 or > 4096 || h is < 1 or > 4096 || w * h > 8_388_608)
            throw new InvalidDataException("GIF 尺寸或格式不支持。");
        input.Position = 0;
        var source = new GifBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        int count = source.Frames.Count;
        if (count is < 1 or > 15000) throw new InvalidDataException("GIF 帧数超出范围。");
        using var canvas = new D.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        int milliseconds = 0;
        for (int i = 0; i < count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var frame = source.Frames[i];
            var meta = frame.Metadata as BitmapMetadata;
            int x = Field(meta, "/imgdesc/Left"), y = Field(meta, "/imgdesc/Top");
            int width = frame.PixelWidth, height = frame.PixelHeight;
            int disposal = Field(meta, "/grctlext/Disposal");
            int delay = Field(meta, "/grctlext/Delay");
            if (width < 1 || height < 1 || width > w - x || height > h - y)
                throw new InvalidDataException("GIF 帧超出画布范围。");
            using var previous = disposal == 3 ? (D.Bitmap)canvas.Clone() : null;
            using (var layer = new D.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                var rgba = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
                var bits = layer.LockBits(new D.Rectangle(0, 0, width, height), ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try { rgba.CopyPixels(Int32Rect.Empty, bits.Scan0, bits.Stride * height, bits.Stride); }
                finally { layer.UnlockBits(bits); }
                using var graphics = D.Graphics.FromImage(canvas);
                graphics.DrawImageUnscaled(layer, x, y);
            }
            writer.Add(canvas, milliseconds);
            milliseconds += delay > 0 ? 10 * delay : 100;
            if (milliseconds > ScreenClip.MaxDuration) throw new InvalidDataException("GIF 超过 15 分钟。");
            if (disposal is 2 or 3)
            {
                using var graphics = D.Graphics.FromImage(canvas);
                graphics.CompositingMode = CompositingMode.SourceCopy;
                if (previous != null) graphics.DrawImageUnscaled(previous, 0, 0);
                else graphics.FillRectangle(D.Brushes.Transparent, x, y, width, height);
            }
            writer.Progress((i + 1) * 100 / count);
        }
        return milliseconds;
    }
}
