using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Luma.Core.Hardware;

/// <summary>Thermalright 0416:5302, 320×240 RGB565 panels. USB report zero is added by the HID transport.</summary>
public static class TrccProtocol
{
    public const int Width = 320, Height = 240, Block = 512, Header = 20;
    public const int PixelBytes = Width * Height * 4;
    public const int PayloadBytes = Width * Height * 2;
    public const int FrameBytes = (PayloadBytes + Header + Block - 1) / Block * Block;
    private static ReadOnlySpan<byte> Magic => [0xDA, 0xDB, 0xDC, 0xDD];

    public static byte[] InfoRequest()
    {
        var packet = new byte[Block];
        Magic.CopyTo(packet);
        packet[12] = 1;
        return packet;
    }

    public static (byte Model, byte Variant) Identify(ReadOnlySpan<byte> response)
    {
        if (response.Length != 36 || !response[..4].SequenceEqual(Magic) || response[12] != 1 || response[16] != 16)
            throw new InvalidDataException("屏幕未返回有效的型号信息，未发送画面。");
        // Only panels with the matching 320×240, little-endian RGB565 format.
        // PM52 SUB0 (BA120 Vision) shares the same portrait wire geometry.
        // A product ID alone also matches square and wide JPEG panels.
        if (response[5] is not (51 or 53 or 58) && !(response[5] == 52 && response[4] == 0))
            throw new InvalidDataException($"此屏幕的型号码为 {response[5]}，未验证像素格式，已暂停发送。");
        return (response[5], response[4]);
    }

    public static (int Width, int Height) Canvas(int angle) => angle switch
    {
        0 or 180 => (Width, Height), 90 or 270 => (Height, Width),
        _ => throw new ArgumentOutOfRangeException(nameof(angle))
    };

    private static void BeginFrame(Span<byte> frame)
    {
        if (frame.Length != FrameBytes) throw new ArgumentException("水冷屏画面规格不匹配。");
        frame[..Header].Clear();
        frame[(Header + PayloadBytes)..].Clear();
        Magic.CopyTo(frame);
        frame[4] = 2;  // picture
        frame[6] = 1;  // RGB565
        BinaryPrimitives.WriteUInt16LittleEndian(frame[8..], Height);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[10..], Width);
        frame[12] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(frame[16..], PayloadBytes);
    }

    // The tray can start and stay dark without ever creating a BGRA canvas.
    internal static void EncodeBlack(Span<byte> frame)
    {
        BeginFrame(frame);
        frame.Slice(Header, PayloadBytes).Clear();
    }

    public static void Encode(ReadOnlySpan<byte> bgra, Span<byte> frame, int angle, int brightness)
    {
        if (bgra.Length != PixelBytes || brightness is < 0 or > 100)
            throw new ArgumentException("水冷屏画面规格不匹配。");
        var (width, height) = Canvas(angle);
        BeginFrame(frame);
        if (brightness == 0) { frame.Slice(Header, PayloadBytes).Clear(); return; }
        if (Avx2.IsSupported)
        {
            PackTiles(bgra, MemoryMarshal.Cast<byte, ushort>(frame.Slice(Header, PayloadBytes)), angle, brightness);
            return;
        }

        // Brightness is constant across the frame. Round each possible input once,
        // then look up its contribution to RGB565 without rounding the output again.
        Span<ushort> red = stackalloc ushort[256];
        Span<ushort> green = stackalloc ushort[256];
        Span<ushort> blue = stackalloc ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int value = (i * brightness + 50) / 100;
            red[i] = (ushort)((value & 248) << 8);
            green[i] = (ushort)((value & 252) << 3);
            blue[i] = (ushort)(value >> 3);
        }

        // The panel scans a portrait buffer. Rotate at encode time so the UI, text
        // rasterizer and image crop all work in the user's actual display orientation.
        int p = Header;
        for (int y = 0; y < Width; y++)
        {
            int source = angle switch
            {
                0 => (height - 1) * width + y,
                90 => y * width,
                180 => width - 1 - y,
                _ => (height - y) * width - 1
            };
            int stride = angle switch { 0 => -width, 90 => 1, 180 => width, _ => -1 };
            for (int x = 0; x < Height; x++, source += stride)
            {
                int i = source * 4;
                ushort value = (ushort)(red[bgra[i + 2]] | green[bgra[i + 1]] | blue[bgra[i]]);
                BinaryPrimitives.WriteUInt16LittleEndian(frame[p..], value);
                p += 2;
            }
        }
    }

    // Eight BGRA pixels in, eight RGB565 pixels out. 5243 is ceil(2^19 / 100).
    // For n = channel * brightness + 50 <= 25550 the reciprocal error is
    // below .006, smaller than the .01 minimum distance to the next integer.
    // The high product retains three fractional bits for the channel masks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> PackEight(ReadOnlySpan<byte> bytes, Vector256<ushort> scale)
    {
        var source = MemoryMarshal.Read<Vector256<ushort>>(bytes);
        var half = Vector256.Create((ushort)50);
        var reciprocal = Vector256.Create((ushort)5243);
        var br = Avx2.MultiplyHigh((source & Vector256.Create((ushort)255)) * scale + half, reciprocal).AsUInt32();
        var ga = Avx2.MultiplyHigh((source >> 8) * scale + half, reciprocal).AsUInt32();
        var packed = ((br >> 6) & Vector256.Create(31u)) |
            (ga & Vector256.Create(0x07E0u)) | ((br >> 11) & Vector256.Create(0xF800u));
        return Vector128.Narrow(packed.GetLower(), packed.GetUpper());
    }

    // One call already processes the whole screen. Avoid running the first
    // few seconds of playback with the unoptimized tier of this loop.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PackTiles(ReadOnlySpan<byte> pixels, Span<ushort> output, int angle, int brightness)
    {
        var scale = Vector256.Create((ushort)brightness);
        if (angle is 90 or 270)
        {
            for (int i = 0; i < output.Length; i += 8)
            {
                var row = PackEight(pixels[(i * 4)..], scale);
                if (angle == 90) row.CopyTo(output[i..]);
                else Vector128.Shuffle(row, Vector128.Create((ushort)7, 6, 5, 4, 3, 2, 1, 0))
                    .CopyTo(output[(output.Length - i - 8)..]);
            }
            return;
        }

        // Both panel dimensions are multiples of eight. Transpose in registers
        // instead of walking a 1280-byte stride for every individual pixel.
        int direction = angle == 0 ? -1 : 1;
        int stride = direction * Width * 4;
        int step = -direction * Height;
        for (int y = 0; y < Height; y += 8)
        {
            int start = (angle == 0 ? Height - 1 - y : y) * Width * 4;
            int dest = (angle == 0 ? 0 : (Width - 1) * Height) + y;
            for (int x = 0; x < Width; x += 8, start += 32, dest += step * 8)
            {
                var r0 = PackEight(pixels[start..], scale);
                var r1 = PackEight(pixels[(start + stride)..], scale);
                var r2 = PackEight(pixels[(start + stride * 2)..], scale);
                var r3 = PackEight(pixels[(start + stride * 3)..], scale);
                var r4 = PackEight(pixels[(start + stride * 4)..], scale);
                var r5 = PackEight(pixels[(start + stride * 5)..], scale);
                var r6 = PackEight(pixels[(start + stride * 6)..], scale);
                var r7 = PackEight(pixels[(start + stride * 7)..], scale);
                Columns(Sse2.UnpackLow(r0, r1), Sse2.UnpackLow(r2, r3),
                    Sse2.UnpackLow(r4, r5), Sse2.UnpackLow(r6, r7), output, dest, step);
                Columns(Sse2.UnpackHigh(r0, r1), Sse2.UnpackHigh(r2, r3),
                    Sse2.UnpackHigh(r4, r5), Sse2.UnpackHigh(r6, r7), output, dest + step * 4, step);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Columns(Vector128<ushort> a, Vector128<ushort> b, Vector128<ushort> c,
        Vector128<ushort> d, Span<ushort> output, int offset, int step)
    {
        var left = Sse2.UnpackLow(a.AsUInt32(), b.AsUInt32()).AsUInt64();
        var right = Sse2.UnpackLow(c.AsUInt32(), d.AsUInt32()).AsUInt64();
        Sse2.UnpackLow(left, right).AsUInt16().CopyTo(output[offset..]);
        Sse2.UnpackHigh(left, right).AsUInt16().CopyTo(output[(offset + step)..]);
        left = Sse2.UnpackHigh(a.AsUInt32(), b.AsUInt32()).AsUInt64();
        right = Sse2.UnpackHigh(c.AsUInt32(), d.AsUInt32()).AsUInt64();
        Sse2.UnpackLow(left, right).AsUInt16().CopyTo(output[(offset + step * 2)..]);
        Sse2.UnpackHigh(left, right).AsUInt16().CopyTo(output[(offset + step * 3)..]);
    }
}
