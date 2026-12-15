using System.Runtime.InteropServices;
using D = System.Drawing;

namespace Luma.Windows.Services;

// Windows Media Foundation, synchronous source reader on the import worker only.
// Request a small RGB32 video stream. No audio output, player, shell, codecs shipped by Luma or network source.
internal static class VideoReader
{
    private const uint Video = 0xfffffffc, All = 0xfffffffe, MediaSource = 0xffffffff;
    private static readonly Guid Advanced = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid Simple = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MediaVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid Size = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid Duration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid Rotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
    private static readonly Guid Buffer2D = new("33ae5ea6-4316-436f-8ddd-d73d22f829ec");
    private const int MaxPixels = 4096 * 2160;

    public static int Convert(string path, ScreenClip.ClipWriter writer, CancellationToken token)
    {
        Check(MFStartup(0x20070, 1)); // MFSTARTUP_NOSOCKET
        nint reader = 0;
        try
        {
            try { reader = Create(path, true); }
            catch (COMException) { reader = Create(path, false); }
            long duration = GetDuration(reader);
            if (duration > ScreenClip.MaxDuration) throw new InvalidDataException("请选择不超过 15 分钟的视频。");
            return Decode(reader, writer, token, duration);
        }
        finally
        {
            Release(reader);
            MFShutdown();
        }
    }

    private static nint Create(string path, bool resize)
    {
        nint attributes = 0, reader = 0, source = 0, media = 0;
        try
        {
            Check(MFCreateAttributes(out attributes, 1));
            Check(Method<SetUInt>(attributes, 21)(attributes, resize ? Advanced : Simple, 1));
            Check(MFCreateSourceReaderFromURL(path, attributes, out reader));
            var select = Method<StreamSelection>(reader, 4);
            Check(select(reader, All, 0));
            Check(select(reader, Video, 1));
            Check(Method<NativeType>(reader, 5)(reader, Video, 0, out source));
            var (w, h) = Dimensions(source);
            Check(MFCreateMediaType(out media));
            var set = Method<SetGuid>(media, 24);
            Check(set(media, Major, MediaVideo));
            Check(set(media, Subtype, Rgb32));
            if (resize && Math.Max(w, h) > 480)
            {
                double scale = Math.Min(480d / Math.Max(w, h), 320d / Math.Min(w, h));
                long width = Math.Max(2, (int)(w * scale) & ~1);
                long height = Math.Max(2, (int)(h * scale) & ~1);
                Check(Method<SetLong>(media, 22)(media, Size, (width << 32) | height));
            }
            Check(Method<SetType>(reader, 7)(reader, Video, 0, media));
            return reader;
        }
        catch { Release(reader); throw; }
        finally { Release(attributes); Release(media); Release(source); }
    }

    private static (int Width, int Height) Dimensions(nint type)
    {
        Check(Method<GetLong>(type, 8)(type, Size, out var dimensions));
        int w = (int)(dimensions >> 32), h = (int)dimensions;
        if (w is < 1 or > 8192 || h is < 1 or > 8192 || (long)w * h > MaxPixels)
            throw new InvalidDataException("视频尺寸不支持，请使用 4K 以内的片段。");
        return (w, h);
    }

    private static long GetDuration(nint reader)
    {
        int hr = Method<Presentation>(reader, 12)(reader, MediaSource, Duration, out var value);
        try { return hr >= 0 && value.Type is 20 or 21 ? value.Value / 10000 : 0; }
        finally { PropVariantClear(ref value); }
    }

    private static int Decode(nint reader, ScreenClip.ClipWriter writer, CancellationToken token, long duration)
    {
        var read = Method<Read>(reader, 9);
        long origin = long.MinValue;
        int count = 0, end = 0;
        nint type = 0;
        try
        {
            int width = 0, height = 0, stride = 0, angle = 0;
            void ReadFormat()
            {
                Release(type);
                type = 0;
                Check(Method<CurrentType>(reader, 6)(reader, Video, out type));
                Check(Method<GetGuid>(type, 10)(type, Subtype, out Guid format));
                if (format != Rgb32) throw new InvalidDataException("视频帧并非 RGB32。");
                (width, height) = Dimensions(type);
                var get = Method<GetUInt>(type, 7);
                if (get(type, Stride, out stride) < 0) stride = -width * 4;
                if (Math.Abs((long)stride) < width * 4L || Math.Abs((long)stride) > 131072)
                    throw new InvalidDataException("视频像素行长度错误。");
                angle = get(type, Rotation, out var rotate) >= 0 ? rotate : 0;
            }
            ReadFormat();
            while (count++ < 180000)
            {
                token.ThrowIfCancellationRequested();
                int hr = read(reader, Video, 0, out _, out var flags, out var time, out var sample);
                try
                {
                    Check(hr);
                    if ((flags & 1) != 0) throw new InvalidDataException("Windows 解码视频时发生错误。");
                    // A decoder can announce a new stride or aperture on its very first sample.
                    if ((flags & 0x20) != 0) ReadFormat();
                    if (sample != 0)
                    {
                        if (origin == long.MinValue) origin = time;
                        long stamp = Math.Max(0, checked(time - origin) / 10000);
                        if (stamp >= ScreenClip.MaxDuration) throw new InvalidDataException("视频时长超出限制。");
                        int ms = (int)stamp;
                        int length = Method<SampleLength>(sample, 37)(sample, out var span) >= 0
                            ? (int)Math.Clamp(span / 10000, 1, ScreenClip.MaxDuration) : 40;
                        end = Math.Max(end, ms + length);
                        if (writer.Needs(ms)) CopyFrame(sample, width, height, stride, angle, writer, ms);
                        if (duration > 0) writer.Progress((int)(ms * 100L / duration));
                    }
                    if ((flags & 2) != 0)
                        return duration > 0 && duration >= end - 2 ? (int)duration : end;
                }
                finally { Release(sample); }
            }
            throw new InvalidDataException("视频帧数太多，请缩短片段。");
        }
        finally { Release(type); }
    }

    private static void CopyFrame(nint sample, int width, int height, int stride, int angle,
        ScreenClip.ClipWriter writer, int ms)
    {
        Check(Method<Buffer>(sample, 41)(sample, out var buffer));
        try
        {
            if (Marshal.QueryInterface(buffer, Buffer2D, out var surface) >= 0)
            {
                try
                {
                    if (Method<Lock2DSize>(surface, 10)(surface, 1, out var top, out var pitch, out var origin, out var size) >= 0)
                    {
                        try
                        {
                            long offset = top - origin, last = offset + (height - 1L) * pitch;
                            if (top == 0 || origin == 0 || Math.Min(offset, last) < 0 ||
                                Math.Max(offset, last) + width * 4L > size || Math.Abs((long)pitch) < width * 4L)
                                throw new InvalidDataException("视频像素行越界。");
                            using var picture = new D.Bitmap(width, height, pitch, System.Drawing.Imaging.PixelFormat.Format32bppRgb, top);
                            Append(picture, angle, writer, ms);
                            return;
                        }
                        finally { Method<Unlock>(surface, 4)(surface); }
                    }
                }
                finally { Release(surface); }
            }
            Check(Method<Lock>(buffer, 3)(buffer, out var start, out _, out var length));
            try
            {
                if (start == 0 || (height - 1L) * Math.Abs(stride) + width * 4L > length)
                    throw new InvalidDataException("视频画面不完整。");
                nint first = stride < 0 ? start + (height - 1) * -stride : start;
                using var image = new D.Bitmap(width, height, stride, System.Drawing.Imaging.PixelFormat.Format32bppRgb, first);
                Append(image, angle, writer, ms);
            }
            finally { Method<Unlock>(buffer, 4)(buffer); }
        }
        finally { Release(buffer); }
    }

    private static void Append(D.Bitmap surface, int angle, ScreenClip.ClipWriter writer, int ms)
    {
        if (angle is not (90 or 180 or 270)) { writer.Add(surface, ms); return; }
        // The decoder can return a read-only surface, which must never be rotated in place.
        using var rotated = new D.Bitmap(surface);
        rotated.RotateFlip((D.RotateFlipType)(angle / 90));
        writer.Add(rotated, ms);
    }

    // Slot numbers are from IMFAttributes, IMFSourceReader, IMFSample and IMFMediaBuffer
    // in the Windows SDK. Keep COM references on the importing thread and release each sample promptly.
    private static T Method<T>(nint obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));
    private static void Check(int hr) { if (hr < 0) throw new COMException("Windows 无法解码此视频。", hr); }
    private static void Release(nint value) { if (value != 0) Marshal.Release(value); }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public long Value; }
    private delegate int SetUInt(nint obj, in Guid key, int value);
    private delegate int SetLong(nint obj, in Guid key, long value);
    private delegate int SetGuid(nint obj, in Guid key, in Guid value);
    private delegate int GetUInt(nint obj, in Guid key, out int result);
    private delegate int GetLong(nint obj, in Guid key, out long result);
    private delegate int GetGuid(nint obj, in Guid key, out Guid result);
    private delegate int StreamSelection(nint reader, uint stream, int selected);
    private delegate int CurrentType(nint reader, uint stream, out nint type);
    private delegate int NativeType(nint reader, uint stream, uint index, out nint type);
    private delegate int SetType(nint reader, uint stream, nint reserved, nint type);
    private delegate int Read(nint reader, uint stream, uint flags, out uint index, out uint status, out long time, out nint sample);
    private delegate int Presentation(nint reader, uint stream, in Guid key, out Variant value);
    private delegate int SampleLength(nint sample, out long length);
    private delegate int Buffer(nint sample, out nint buffer);
    private delegate int Lock(nint buffer, out nint start, out int maxLength, out int length);
    private delegate int Lock2DSize(nint buffer, int flags, out nint top, out int pitch, out nint origin, out int length);
    private delegate int Unlock(nint buffer);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out nint attributes, int initialSize);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint media);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromURL(string url, nint attributes, out nint reader);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref Variant value);
}
