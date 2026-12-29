using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using D = System.Drawing;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using LinearGradientBrush = System.Drawing.Drawing2D.LinearGradientBrush;

namespace Luma.Windows.Services;

/// <summary>The on-screen preview and the physical display share exactly the same 1× artwork.</summary>
internal static class ScreenRenderer
{
    private static readonly D.Color Ice = D.Color.FromArgb(94, 222, 244);
    private static readonly D.Color Apricot = D.Color.FromArgb(255, 165, 108);
    private static readonly D.Color Snow = D.Color.FromArgb(245, 249, 255);
    private static readonly D.Color Muted = D.Color.FromArgb(165, 182, 202);
    private static readonly D.Color Line = D.Color.FromArgb(38, 52, 70);

    // Owned by one LCD worker. Never retain source files or a second background for another face.
    internal sealed class Background : IDisposable
    {
        private D.Bitmap? _image;
        private PanelFormat _format;
        private (int Angle, long Minute, string? Folder, string? Hash, bool Fit, long Size, long WriteTime) _key;
        private Dictionary<float, D.Font>? _fonts;
        private D.StringFormat? _center;
        private D.SolidBrush? _ink;
        private D.Pen? _stroke;
        internal int Builds { get; private set; }

        // Only the fixed sizes of the dynamic readouts use this cache. They
        // belong to this worker, never the UI or a process-wide font table.
        internal D.Font Font(float size)
        {
            _fonts ??= [];
            if (!_fonts.TryGetValue(size, out var font))
                _fonts.Add(size, font = new D.Font("Segoe UI", size, D.FontStyle.Bold, D.GraphicsUnit.Pixel));
            return font;
        }
        internal D.StringFormat Center => _center ??= Centered();

        // The LCD owner draws each primitive synchronously. Share just one
        // brush and one rounded pen, including while overlaying a video.
        internal D.SolidBrush Ink(D.Color color)
        {
            if (_ink == null) _ink = new(color);
            else if (_ink.Color != color) _ink.Color = color;
            return _ink;
        }

        internal D.Pen Stroke(D.Color color, float width)
        {
            if (_stroke == null) _stroke = Rounded(color, width);
            else
            {
                _stroke.Color = color;
                _stroke.Width = width;
            }
            return _stroke;
        }

        private D.Bitmap Get(ScreenSettings settings, DateTime now, string? folder, PanelFormat format)
        {
            bool picture = settings.Face == ScreenFace.Picture;
            if (picture && (folder == null || settings.ImageHash == null))
                throw new InvalidDataException("请先选择图片。");
            // Revalidate changed media before decoding it. Cached pixels came from a SHA-256 checked PNG.
            var file = picture ? new FileInfo(Path.Combine(folder!, "screen.png")) : null;
            var key = (settings.Angle, picture ? -1L : now.Ticks / TimeSpan.TicksPerMinute,
                picture ? folder : null, picture ? settings.ImageHash : null, picture && settings.FitImage,
                file?.Length ?? 0, file?.LastWriteTimeUtc.Ticks ?? 0);
            if (_image == null || _key != key || _format != format)
            {
                ClearImage();
                _image = DrawBase(settings, now, folder, null, 0, format);
                _format = format;
                _key = key;
                Builds++;
            }
            return _image;
        }

        internal D.Bitmap Copy(ScreenSettings settings, DateTime now, string? folder, PanelFormat format = PanelFormat.Classic)
        {
            var image = Get(settings, now, folder, format);
            return image.Clone(new D.Rectangle(0, 0, image.Width, image.Height), PixelFormat.Format32bppArgb);
        }

        internal void CopyTo(ScreenSettings settings, DateTime now, string folder, PanelFormat format, byte[] output)
            => Pixels(Get(settings, now, folder, format), output);

        internal void ClearImage()
        {
            _image?.Dispose();
            _image = null;
            _key = default;
        }

        internal void Clear()
        {
            ClearImage();
            if (_fonts != null)
            {
                foreach (var font in _fonts.Values) font.Dispose();
                _fonts = null;
            }
            _center?.Dispose();
            _center = null;
            _ink?.Dispose();
            _ink = null;
            _stroke?.Dispose();
            _stroke = null;
        }

        public void Dispose() => Clear();
    }

    // Match the actual labels on each face. Sensor-source metadata still goes to the settings UI.
    internal static bool ReadingsChanged(ScreenSettings settings, MonitorSample previous, MonitorSample current)
    {
        bool monitor = settings.Face == ScreenFace.Monitor;
        if (!monitor && !(settings.Overlay && settings.Face is ScreenFace.Picture or ScreenFace.Motion)) return false;
        return previous.CpuTemp != current.CpuTemp || previous.GpuTemp != current.GpuTemp ||
            monitor && (previous.CpuUsage != current.CpuUsage || previous.GpuUsage != current.GpuUsage);
    }

    public static D.Bitmap Draw(ScreenSettings settings, MonitorSample sample, DateTime now, string? folder,
        ScreenClip? clip = null, int frame = 0, Background? background = null, PanelFormat format = PanelFormat.Classic)
    {
        bool monitor = settings.Face == ScreenFace.Monitor;
        bool overlay = settings.Overlay && settings.Face is ScreenFace.Picture or ScreenFace.Motion;
        bool cache = monitor || overlay && settings.Face == ScreenFace.Picture;
        if (!cache) background?.Clear();
        var bitmap = cache && background != null
            ? background.Copy(settings, now, folder, format)
            : DrawBase(settings, now, folder, clip, frame, format);
        if (!monitor && !overlay) return bitmap;
        try
        {
            using var g = D.Graphics.FromImage(bitmap);
            Configure(g);
            Readings(g, bitmap.Width, bitmap.Height, format, sample, now, overlay, background);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static void Readings(D.Graphics g, int width, int height, PanelFormat format,
        MonitorSample sample, DateTime now, bool overlay, Background? cache)
    {
        if (overlay) Overlay(g, width, height, sample, now, cache);
        else if (format != PanelFormat.Classic)
            AdaptedMonitor(g, format, width, now, sample, cache);
        else if (width > height)
        {
            Gauge(g, 82, 134, 59, sample.CpuTemp, Ice, cache);
            Gauge(g, 238, 134, 59, sample.GpuTemp, Apricot, cache);
            Load(g, 82, 192, 113, sample.CpuUsage, Ice, cache);
            Load(g, 238, 192, 113, sample.GpuUsage, Apricot, cache);
        }
        else
        {
            Gauge(g, 66, 125, 51, sample.CpuTemp, Ice, cache);
            Gauge(g, 66, 250, 51, sample.GpuTemp, Apricot, cache);
            Load(g, 175, 118, 84, sample.CpuUsage, Ice, cache);
            Load(g, 175, 243, 84, sample.GpuUsage, Apricot, cache);
        }
    }

    private static void Configure(D.Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
    }

    // Draw wide telemetry at native resolution using a 2× logical grid. The
    // two outer gauges stay independent of the time in the centre.
    private static void AdaptedMonitor(D.Graphics g, PanelFormat format, int width, DateTime now, MonitorSample? values,
        Background? cache = null)
    {
        bool square = format == PanelFormat.Square;
        bool landscape = !square && width == TrccPanel.WideWidth;
        if (!square) g.ScaleTransform(2, 2);
        if (values == null)
        {
            float x = landscape ? 320 : 120;
            Label(g, now.ToString("HH:mm", CultureInfo.InvariantCulture), x, landscape ? 103 : square ? 29 : 47,
                landscape ? 62 : square ? 35 : 54, Snow);
            if (!square)
            {
                Label(g, now.ToString("MM 月 dd 日", CultureInfo.InvariantCulture), x, landscape ? 152 : 92, 18, Muted, true);
                Track(g, x - 76, landscape ? 186 : 123, 152, now.Minute / 59f, Ice, 4);
            }
            else
            {
                using var rule = new D.Pen(Line);
                g.DrawLine(rule, 16, 54, 224, 54);
            }
        }
        for (int i = 0; i < 2; i++)
        {
            int x = square ? 62 + 116 * i : landscape ? 107 + 426 * i : 120;
            int y = square ? 126 : landscape ? 103 : 231 + 244 * i;
            int r = square ? 47 : landscape ? 71 : 77;
            D.Color color = i == 0 ? Ice : Apricot;
            if (values is not { } sample) GaugeBase(g, x, y, r, i == 0 ? "CPU" : "GPU", color);
            else
            {
                Gauge(g, x, y, r, i == 0 ? sample.CpuTemp : sample.GpuTemp, color, cache);
                Load(g, x, y + r + (square ? 5 : 12), square ? 80 : 130,
                    i == 0 ? sample.CpuUsage : sample.GpuUsage, color, cache);
            }
        }
    }

    private static D.Bitmap DrawBase(ScreenSettings settings, DateTime now, string? folder, ScreenClip? clip, int frame,
        PanelFormat format)
    {
        var (width, height) = TrccPanel.Canvas(format, settings.Angle);
        var bitmap = new D.Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = D.Graphics.FromImage(bitmap);
            Configure(g);
            g.Clear(D.Color.Black);
            if (settings.Face == ScreenFace.Motion)
            {
                if (clip == null) throw new InvalidDataException("请先导入视频或 GIF。");
                using var bytes = clip.OpenFrame(frame);
                using var image = D.Image.FromStream(bytes, false, false);
                PaintImage(g, image, width, height, settings.FitImage);
                return bitmap;
            }
            if (settings.Face == ScreenFace.Picture)
            {
                if (folder == null || settings.ImageHash == null) throw new InvalidDataException("请先选择图片。");
                var bytes = JsonFormat.ReadLimited(Path.Combine(folder, "screen.png"));
                if (Convert.ToHexString(SHA256.HashData(bytes)) != settings.ImageHash)
                    throw new InvalidDataException("屏幕图片已变化，请重新选择。");
                using var stream = new MemoryStream(bytes, writable: false);
                using var photo = D.Image.FromStream(stream, false, false);
                PaintImage(g, photo, width, height, settings.FitImage);
                return bitmap;
            }
            using var fill = new LinearGradientBrush(new D.Rectangle(0, 0, width, height),
                D.Color.FromArgb(17, 26, 40), D.Color.FromArgb(5, 10, 18), 74f);
            g.FillRectangle(fill, 0, 0, width, height);
            if (format != PanelFormat.Classic && settings.Face == ScreenFace.Monitor)
            {
                AdaptedMonitor(g, format, width, now, null);
                return bitmap;
            }
            if (format == PanelFormat.Wide)
            {
                g.ScaleTransform(2, 2);
                width /= 2;
                height /= 2;
            }
            var time = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            var date = now.ToString("MM 月 dd 日", CultureInfo.InvariantCulture);
            string day = "周" + "日一二三四五六"[(int)now.DayOfWeek];
            bool wide = width > height;
            if (settings.Face == ScreenFace.Clock)
            {
                float x = width / 2f, y = height / 2f;
                Label(g, day, x, y - 72, 19, Ice, true);
                Label(g, time, x, y - 5, wide ? 86 : 70, Snow);
                Label(g, date, x, y + 59, 18, Muted, true);
                Track(g, 34, y + 87, width - 68, now.Minute / 59f, Ice, 4);
                return bitmap;
            }

            Label(g, time, wide ? 66 : 58, 28, wide ? 36 : 32, Snow);
            Label(g, wide ? $"{date}  {day}" : now.ToString("MM.dd") + "  " + day,
                wide ? 234 : 179, 30, wide ? 16 : 15, Muted, true);
            using var rule = new D.Pen(Line, 1);
            g.DrawLine(rule, 16, 56, width - 16, 56);
            if (wide)
            {
                GaugeBase(g, 82, 134, 59, "CPU", Ice);
                GaugeBase(g, 238, 134, 59, "GPU", Apricot);
            }
            else
            {
                GaugeBase(g, 66, 125, 51, "CPU", Ice);
                GaugeBase(g, 66, 250, 51, "GPU", Apricot);
                g.DrawLine(rule, 16, 187, width - 16, 187);
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    internal static void PaintImage(D.Graphics g, D.Image photo, int width, int height, bool fit)
    {
        if (photo.Width > 480 || photo.Height > 480) throw new InvalidDataException("屏幕图片过大。");
        float sx = (float)width / photo.Width, sy = (float)height / photo.Height;
        float scale = fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        float w = scale * photo.Width, h = scale * photo.Height;
        g.DrawImage(photo, (width - w) / 2, (height - h) / 2, w, h);
    }

    private static void Overlay(D.Graphics g, int width, int height, MonitorSample sample, DateTime now, Background? cache)
    {
        if (width == TrccPanel.WideWidth || height == TrccPanel.WideWidth)
        {
            g.ScaleTransform(2, 2);
            width /= 2;
            height /= 2;
        }
        var shadow = D.Color.FromArgb(194, 4, 9, 16);
        using var shade = cache == null ? new D.SolidBrush(shadow) : null;
        g.FillRectangle(shade ?? cache!.Ink(shadow), 0, height - 32, width, 32);
        int size = width > 320 ? 20 : width == 320 ? 17 : 14;
        static string Temp(int? value) => value != null ? $"{value}°" : "—";
        Label(g, "CPU " + Temp(sample.CpuTemp), width * .17f, height - 17, size, Ice, cache: cache);
        Label(g, "GPU " + Temp(sample.GpuTemp), width * .51f, height - 17, size, Apricot, cache: cache);
        Label(g, now.ToString("HH:mm", CultureInfo.InvariantCulture), width * .85f, height - 17, size, Snow, cache: cache);
    }

    private static D.Pen Rounded(D.Color color, float width) =>
        new(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };

    private static void GaugeBase(D.Graphics g, int x, int y, int r, string name, D.Color color)
    {
        using var pen = Rounded(Line, 8);
        g.DrawArc(pen, new D.Rectangle(x - r, y - r, r * 2, r * 2), 142, 256);
        Label(g, name, x, y - 23, 16, color);
    }

    private static void Gauge(D.Graphics g, int x, int y, int r, int? temp, D.Color color, Background? cache)
    {
        if (temp is > 0)
        {
            var bounds = new D.Rectangle(x - r, y - r, r * 2, r * 2);
            using var pen = cache == null ? Rounded(color, 8) : null;
            g.DrawArc(pen ?? cache!.Stroke(color, 8), bounds, 142f, 256f * Math.Min(temp.Value, 100) / 100f);
        }
        Label(g, temp is int t ? $"{t}°" : "—", x + 2, y + 8, temp >= 100 ? 32 : r > 55 ? 42 : 36, Snow, cache: cache);
    }

    private static void Load(D.Graphics g, int x, int y, int width, int? percent, D.Color color, Background? cache)
    {
        Label(g, percent is int p ? $"{p}%" : "—", x, y + 3, 25, Snow, cache: cache);
        Track(g, x - width / 2f, y + 26, width, (percent ?? 0) / 100f, color, 6, cache);
    }

    private static void Track(D.Graphics g, float x, float y, float width, float fraction, D.Color color, float thickness,
        Background? cache = null)
    {
        using var local = cache == null ? Rounded(Line, thickness) : null;
        var pen = local ?? cache!.Stroke(Line, thickness);
        g.DrawLine(pen, x, y, x + width, y);
        if (fraction <= 0) return;
        pen.Color = color;
        g.DrawLine(pen, x, y, x + width * Math.Clamp(fraction, 0, 1), y);
    }

    private static D.StringFormat Centered() => new()
    {
        Alignment = D.StringAlignment.Center, LineAlignment = D.StringAlignment.Center,
        FormatFlags = D.StringFormatFlags.NoWrap
    };

    private static void Label(D.Graphics g, string text, float x, float y, float size, D.Color color,
        bool chinese = false, Background? cache = null)
    {
        using var font = cache != null && !chinese ? null : new D.Font(chinese ? "Microsoft YaHei UI" : "Segoe UI", size,
            chinese ? D.FontStyle.Regular : D.FontStyle.Bold, D.GraphicsUnit.Pixel);
        using var brush = cache == null ? new D.SolidBrush(color) : null;
        using var format = cache == null ? Centered() : null;
        g.DrawString(text, font ?? cache!.Font(size), brush ?? cache!.Ink(color), x, y, format ?? cache!.Center);
    }

    internal static void RenderPixels(ScreenSettings settings, MonitorSample sample, DateTime now, string folder,
        ScreenClip? clip, int index, Background background, byte[] pixels, PanelFormat format = PanelFormat.Classic)
    {
        if (pixels.Length != TrccPanel.PixelBytes(format)) throw new ArgumentException(nameof(pixels));
        var (width, height) = TrccPanel.Canvas(format, settings.Angle);
        bool readings = settings.Face == ScreenFace.Monitor || settings.Face == ScreenFace.Picture && settings.Overlay;
        if (readings)
        {
            // Copy the base once, then paint directly into the worker's buffer.
            // Avoid cloning a 32-bit native bitmap on every sensor update.
            background.CopyTo(settings, now, folder, format, pixels);
        }
        else if (settings.Face != ScreenFace.Motion || clip == null)
        {
            using var art = Draw(settings, sample, now, folder, clip, index, background, format);
            Pixels(art, pixels);
            return;
        }
        else if (settings.Overlay) background.ClearImage();
        else background.Clear();

        using var stream = readings ? null : clip!.OpenFrame(index);
        using var frame = stream == null ? null : D.Image.FromStream(stream, false, false);
        if (!settings.Overlay && frame is D.Bitmap bitmap && bitmap.PixelFormat == PixelFormat.Format24bppRgb &&
            bitmap.Width == width && bitmap.Height == height)
        {
            // Our clip writer has already composited transparency onto black. For
            // an exact-size opaque image no scaling or second bitmap is needed.
            Pixels(bitmap, pixels);
            return;
        }

        // Scale and composite directly into the existing BGRA buffer. Both GDI+
        // objects must be gone before the buffer can move or be handed to USB.
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var surface = new D.Bitmap(width, height, width * 4, PixelFormat.Format32bppArgb,
                pin.AddrOfPinnedObject());
            using var g = D.Graphics.FromImage(surface);
            Configure(g);
            if (frame != null)
            {
                g.Clear(D.Color.Black);
                PaintImage(g, frame, width, height, settings.FitImage);
            }
            if (readings || settings.Overlay)
                Readings(g, width, height, format, sample, now, settings.Face != ScreenFace.Monitor, background);
        }
        finally { pin.Free(); }
    }

    internal static void Pixels(D.Bitmap bitmap, byte[] pixels)
    {
        if (pixels.Length != bitmap.Width * bitmap.Height * 4) throw new ArgumentException(nameof(pixels));
        var bits = bitmap.LockBits(new D.Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (bits.Stride != bitmap.Width * 4) throw new InvalidDataException("像素行长度无效。");
            Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
        }
        finally { bitmap.UnlockBits(bits); }
    }

    // Pure string check first: only a drive-anchored absolute path may proceed, which rules
    // out //server/share, \\server\share and device paths without touching the filesystem.
    // GetFullPath on a UNC containing ~ would query the network before we could refuse it.
    internal static bool IsLocalFile(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
        (path[2] == '\\' || path[2] == '/') &&
        !Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal);

    // Re-encode pixels into one bounded, local PNG. Never retain the source path, metadata or original file.
    internal static string Import(string path, string folder, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!IsLocalFile(path)) throw new InvalidDataException("请选择本地文件。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("请选择 16 MB 以内的图片。");
        Span<byte> head = stackalloc byte[8];
        stream.ReadExactly(head);
        if (!(head[0] == 0xff && head[1] == 0xd8 || head.SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }) ||
            head[..2].SequenceEqual("BM"u8))) throw new InvalidDataException("支持 PNG、JPEG 和 BMP 图片。");
        stream.Position = 0;
        using var source = D.Image.FromStream(stream, false, false);
        if (source.Width > 16384 || source.Height > 16384 || (long)source.Width * source.Height > 25_000_000)
            throw new InvalidDataException("图片尺寸过大，请选择 2500 万像素以内的图片。");
        if (source.PropertyIdList.Contains(0x112) && source.GetPropertyItem(0x112)?.Value is { Length: >= 2 } exif)
        {
            var rotation = BitConverter.ToUInt16(exif) switch
            {
                2 => D.RotateFlipType.RotateNoneFlipX, 3 => D.RotateFlipType.Rotate180FlipNone,
                4 => D.RotateFlipType.Rotate180FlipX, 5 => D.RotateFlipType.Rotate90FlipX,
                6 => D.RotateFlipType.Rotate90FlipNone, 7 => D.RotateFlipType.Rotate270FlipX,
                8 => D.RotateFlipType.Rotate270FlipNone, _ => D.RotateFlipType.RotateNoneFlipNone
            };
            if (rotation != D.RotateFlipType.RotateNoneFlipNone) source.RotateFlip(rotation);
        }
        double ratio = Math.Min(1, 480d / Math.Max(source.Width, source.Height));
        using var thumb = new D.Bitmap(Math.Max(1, (int)Math.Round(source.Width * ratio)),
            Math.Max(1, (int)Math.Round(source.Height * ratio)), PixelFormat.Format24bppRgb);
        using (var g = D.Graphics.FromImage(thumb))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(D.Color.Black);
            g.DrawImage(source, 0, 0, thumb.Width, thumb.Height);
        }
        using var output = new MemoryStream();
        thumb.Save(output, ImageFormat.Png);
        var bytes = output.ToArray();
        if (bytes.Length > JsonFormat.MaxFileSize) throw new InvalidDataException("图片转换失败。");
        var target = Path.Combine(folder, "screen.png");
        token.ThrowIfCancellationRequested();
        JsonFormat.WriteAtomic(target, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
