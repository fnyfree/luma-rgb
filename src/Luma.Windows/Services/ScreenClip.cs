using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using Luma.Core.Hardware;
using D = System.Drawing;

namespace Luma.Windows.Services;

internal readonly record struct ClipInfo(string Hash, int Duration, int Count, bool IsGif, long Size);

/// <summary>Small independent frames on a local timeline. Only one compressed frame is held at playback.</summary>
internal sealed class ScreenClip : IDisposable
{
    internal const int MaxDuration = 15 * 60 * 1000;
    private const long MaxSize = 256L * 1024 * 1024;
    private const int MaxFrames = 15000;
    private const int MaxFrameBytes = 1024 * 1024;
    private const ulong Signature = 0x0144434C414D554C; // LUMALCD + version
    private const string FileName = "screen.lmc";
    private readonly FileStream _file;
    private readonly int[] _times;
    private readonly (int Offset, int Size)[] _positions;
    private readonly byte[] _frame;
    internal ClipInfo Info { get; }
    internal int Index(int time) => Playback.Find(_times, time);
    internal int FrameEnd(int index) => index + 1 < _times.Length ? _times[index + 1] : Info.Duration;
    internal int FrameDuration(int index) => FrameEnd(index) - _times[index];

    public ScreenClip(string folder, string hash)
    {
        _file = new FileStream(Path.Combine(folder, FileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (_file.Length is < 28 or > MaxSize || Convert.ToHexString(SHA256.HashData(_file)) != hash)
                throw new InvalidDataException("媒体缓存不完整，请重新导入。");
            _file.Position = 0;
            using var r = new BinaryReader(_file, System.Text.Encoding.UTF8, true);
            if (r.ReadUInt64() != Signature) throw new InvalidDataException("无法读取此媒体格式。");
            int count = r.ReadInt32(), duration = r.ReadInt32(), type = r.ReadInt32();
            if (count is < 1 or > MaxFrames || duration is < 1 or > MaxDuration || type is not (1 or 2))
                throw new InvalidDataException("媒体时间轴无效。");
            Info = new(hash, duration, count, type == 1, _file.Length);
            _times = new int[count];
            _positions = new (int, int)[count];
            int max = 0;
            for (int i = 0; i < count; i++)
            {
                int start = r.ReadInt32(), length = r.ReadInt32();
                if ((i == 0 ? start != 0 : start <= _times[i - 1]) || start >= duration ||
                    length is <= 0 or > MaxFrameBytes || _file.Position + length > _file.Length)
                    throw new InvalidDataException("媒体帧数据无效。");
                _times[i] = start;
                _positions[i] = ((int)_file.Position, length);
                _file.Position += length;
                max = Math.Max(max, length);
            }
            if (_file.Position != _file.Length) throw new InvalidDataException("媒体帧长度不匹配。");
            _frame = new byte[max];
        }
        catch { _file.Dispose(); throw; }
    }

    // Only the LCD owner reads this buffer. Dispose the image before opening the next frame.
    internal MemoryStream OpenFrame(int index)
    {
        var (offset, size) = _positions[index];
        _file.Position = offset;
        _file.ReadExactly(_frame.AsSpan(0, size));
        return new MemoryStream(_frame, 0, size, writable: false);
    }

    public void Dispose() => _file.Dispose();

    internal static ClipInfo Import(string path, string folder, CancellationToken token, IProgress<int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        bool gif = IsGif(path);
        if (!gif && !IsVideo(path)) throw new InvalidDataException("请选择 GIF 或本机可解码的视频。");
        if (!ScreenRenderer.IsLocalFile(path)) throw new InvalidDataException("请选择本地文件。");
        var input = new FileInfo(path);
        if (!input.Exists || input.Length < 8 || input.Length > (gif ? 32L * 1024 * 1024 : 2L * 1024 * 1024 * 1024))
            throw new InvalidDataException("无法读取文件。GIF 最大 32 MB，视频最大 2 GB。");
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".clip-{Guid.NewGuid():N}.tmp");
        try
        {
            ClipInfo info;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var encoder = new ClipWriter(stream, gif, progress, token);
                int duration = gif ? GifReader.Convert(path, encoder, token) : VideoReader.Convert(path, encoder, token);
                info = encoder.Finish(duration);
            }
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(folder, FileName);
            if (File.Exists(target))
            {
                // MoveFileEx cannot overwrite the file our playback worker is reading
                // on Windows. ReplaceFile keeps that reader on the old data until the
                // owner receives the new hash, with no gap between the two clips.
                try { File.Replace(temporary, target, null, ignoreMetadataErrors: true); }
                catch (IOException e) when ((e.HResult & 0xFFFF) is 1 or 50 or 120)
                {
                    File.Move(temporary, target, overwrite: true);
                }
            }
            else File.Move(temporary, target);
            return info;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool IsGif(string path) => Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);
    public static bool IsVideo(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".mp4" or ".m4v" or ".mov" or ".wmv" or ".avi" or ".webm" or ".mkv";

    internal sealed class ClipWriter
    {
        private readonly FileStream _file;
        private readonly bool _gif;
        private readonly IProgress<int>? _progress;
        private readonly CancellationToken _token;
        private int _last = -1, _lastProgress = -1, _count;
        private readonly BinaryWriter _writer;

        internal ClipWriter(FileStream file, bool gif, IProgress<int>? progress, CancellationToken token)
        {
            _file = file;
            _gif = gif;
            _progress = progress;
            _token = token;
            _writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true);
            _writer.Write(Signature);
            _writer.Write(0);
            _writer.Write(0);
            _writer.Write(gif ? 1 : 2);
        }

        public void Progress(int value)
        {
            value = Math.Clamp(value, 0, 99);
            if (value <= _lastProgress) return;
            _progress?.Report(_lastProgress = value);
        }

        public bool Needs(int milliseconds)
        {
            _token.ThrowIfCancellationRequested();
            if (milliseconds is < 0 or >= MaxDuration) throw new InvalidDataException("请选择不超过 15 分钟的片段。");
            // A 5302 panel typically handles 8–10 updates a second. Preserve the original
            // timestamps, including long GIF holds, and discard redundant high-rate samples.
            return _last < 0 || milliseconds / 100 > _last / 100;
        }

        public void Add(D.Bitmap source, int milliseconds)
        {
            if (!Needs(milliseconds)) return;
            if (_count >= MaxFrames) throw new InvalidDataException("视频帧数过多。");
            int width = source.Width, height = source.Height;
            double scale = Math.Min(1, Math.Min(480d / Math.Max(width, height), 320d / Math.Min(width, height)));
            int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
            using var bitmap = new D.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = D.Graphics.FromImage(bitmap))
            {
                g.Clear(D.Color.Black);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, 0, 0, w, h);
            }
            using var content = new MemoryStream();
            bitmap.Save(content, _gif ? ImageFormat.Png : ImageFormat.Jpeg);
            if (content.Length > MaxFrameBytes || _file.Position + 8 + content.Length > MaxSize)
                throw new InvalidDataException("小屏缓存超过 256 MB，请选择更短的片段。");
            _writer.Write(_count == 0 ? 0 : milliseconds);
            _writer.Write((int)content.Length);
            _writer.Write(content.GetBuffer(), 0, (int)content.Length);
            _count++;
            _last = milliseconds;
        }

        internal ClipInfo Finish(int duration)
        {
            if (_count < 1 || duration <= _last || duration > MaxDuration)
                throw new InvalidDataException("媒体缺少有效帧，或片段超过 15 分钟。");
            _file.Position = 8;
            _writer.Write(_count);
            _writer.Write(duration);
            _writer.Flush();
            _file.Flush(true);
            _file.Position = 0;
            string hash = Convert.ToHexString(SHA256.HashData(_file));
            _progress?.Report(100);
            return new(hash, duration, _count, _gif, _file.Length);
        }
    }
}
