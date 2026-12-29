using System.Buffers.Binary;

namespace Luma.Core.Hardware;

internal enum PanelFormat { Classic, Square, Wide }

// Thermalright type 2 HID only (0416:5302). PM and SUB, never the USB ID or
// user settings, select the encoder. The classic wire format stays separate.
internal static class TrccPanel
{
    internal const int SquareSide = 240, WideWidth = 1280, WideHeight = 480;
    internal const int JpegLimit = 450000;
    internal const int SquarePayload = SquareSide * SquareSide * 2;
    internal const int SquareFrame = (TrccProtocol.Header + SquarePayload + 511) / 512 * 512;
    private static ReadOnlySpan<byte> Magic => [0xDA, 0xDB, 0xDC, 0xDD];

    internal static (byte Model, byte Variant, PanelFormat Format) Identify(ReadOnlySpan<byte> reply)
    {
        // One complete info reply is required before any PM/SUB can select an encoder.
        if (reply.Length != 36 || !reply[..4].SequenceEqual(Magic) ||
            BinaryPrimitives.ReadUInt32LittleEndian(reply[12..]) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(reply[16..]) != 16)
            throw new InvalidDataException("屏幕未返回有效的型号信息，未发送画面。");

        byte model = reply[5], variant = reply[4];
        var format = (model, variant) switch
        {
            (36, 0) => PanelFormat.Square,
            (128, 1) => PanelFormat.Wide,
            // Only SUB0 of the BA120 Vision (PM52) shares the classic RGB565 layout.
            (51 or 53 or 58, _) or (52, 0) => PanelFormat.Classic,
            _ => throw new InvalidDataException($"此屏幕的型号码为 {model}，未验证像素格式，已暂停发送。")
        };
        return (model, variant, format);
    }

    internal static (int Width, int Height) Canvas(PanelFormat format, int angle)
    {
        var normal = TrccProtocol.Canvas(angle);
        return format switch
        {
            PanelFormat.Classic => normal,
            PanelFormat.Square => (SquareSide, SquareSide),
            PanelFormat.Wide => angle is 0 or 180 ? (WideWidth, WideHeight) : (WideHeight, WideWidth),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    internal static int PixelBytes(PanelFormat format) => format switch
    {
        PanelFormat.Classic => TrccProtocol.PixelBytes,
        PanelFormat.Square => SquareSide * SquareSide * 4,
        PanelFormat.Wide => WideWidth * WideHeight * 4,
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private static InvalidDataException Invalid() => new("水冷屏型号与画面格式不匹配。");

    private static void Header(Span<byte> frame, bool jpeg, int bytes)
    {
        frame[..TrccProtocol.Header].Clear();
        Magic.CopyTo(frame);
        frame[4] = 2;
        frame[6] = jpeg ? (byte)0 : (byte)1;
        // Type 2 uses a constant 240 × 320 header for RGB565, including PM36.
        BinaryPrimitives.WriteUInt16LittleEndian(frame[8..], jpeg ? (ushort)WideWidth : (ushort)240);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[10..], jpeg ? (ushort)WideHeight : (ushort)320);
        frame[12] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(frame[16..], bytes);
        frame[(TrccProtocol.Header + bytes)..].Clear();
    }

    internal static void Square(ReadOnlySpan<byte> pixels, Span<byte> frame, int angle, int brightness)
    {
        if (frame.Length != SquareFrame || brightness is < 0 or > 100 || angle is not (0 or 90 or 180 or 270) ||
            brightness > 0 && pixels.Length != SquareSide * SquareSide * 4) throw Invalid();
        Header(frame, false, SquarePayload);
        if (brightness == 0)
        {
            frame[TrccProtocol.Header..].Clear();
            return;
        }
        Span<byte> levels = stackalloc byte[256];
        for (int i = 0; i < levels.Length; i++) levels[i] = (byte)((i * brightness + 50) / 100);
        const int n = SquareSide;
        int step = angle switch { 0 => 1, 90 => n, 180 => -1, _ => -n };
        int pos = TrccProtocol.Header;
        for (int y = 0; y < n; y++)
        {
            int src = angle switch
            {
                0 => n * y, 90 => n - 1 - y, 180 => n * (n - y) - 1, _ => n * (n - 1) + y
            };
            for (int x = 0; x < n; x++, src += step)
            {
                int offset = src * 4;
                ushort rgb = (ushort)(((levels[pixels[offset + 2]] & 248) << 8) |
                    ((levels[pixels[offset + 1]] & 252) << 3) | (levels[pixels[offset]] >> 3));
                BinaryPrimitives.WriteUInt16LittleEndian(frame[pos..], rgb);
                pos += 2;
            }
        }
    }

    internal static int Aligned(int size) => (TrccProtocol.Header + size + 511) / 512 * 512;

    // Only our baseline, 8-bit, three-component JPEG encoder feeds PM128.
    // Check the embedded dimensions as well as the HID header. Never pass
    // through arbitrary file bytes or interpret entropy data as a marker.
    private static bool WideJpeg(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length is < 4 or >= JpegLimit || jpeg[0] != 0xFF || jpeg[1] != 0xD8 ||
            jpeg[^2] != 0xFF || jpeg[^1] != 0xD9) return false;
        bool geometry = false;
        int end = jpeg.Length - 2;
        for (int p = 2; p <= end - 4;)
        {
            if (jpeg[p++] != 0xFF) return false;
            int tag = jpeg[p++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[p..]);
            if (length < 2 || length > end - p) return false;
            if (tag == 0xC0)
            {
                if (geometry || length != 17 || jpeg[p + 2] != 8 || jpeg[p + 7] != 3 ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(p + 3)..]) != WideHeight ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(p + 5)..]) != WideWidth) return false;
                geometry = true;
            }
            else if (tag == 0xDA)
                return geometry && length == 12 && jpeg[p + 2] == 3 && p + length < end;
            else if (tag is not (0xC4 or 0xDB or 0xDD or 0xFE or >= 0xE0 and <= 0xEF)) return false;
            p += length;
        }
        return false;
    }

    internal static void Wide(ReadOnlySpan<byte> jpeg, Span<byte> frame)
    {
        if (!WideJpeg(jpeg) || frame.Length != Aligned(jpeg.Length)) throw Invalid();
        Header(frame, true, jpeg.Length);
        jpeg.CopyTo(frame[TrccProtocol.Header..]);
    }

    // Guard the final handoff to HID, including blackouts and cached media.
    internal static bool Valid(PanelFormat format, ReadOnlySpan<byte> frame)
    {
        if (frame.Length < TrccProtocol.Block || frame.Length % TrccProtocol.Block != 0 ||
            !frame[..4].SequenceEqual(Magic) || frame[4] != 2 || frame[5] != 0 || frame[7] != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame[12..]) != 2) return false;
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(frame[16..]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(frame[8..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(frame[10..]);
        if (bytes is < 4 or >= JpegLimit || frame.Length != Aligned(bytes) ||
            frame[(TrccProtocol.Header + bytes)..].IndexOfAnyExcept((byte)0) >= 0) return false;
        if (format == PanelFormat.Wide)
            return frame[6] == 0 && width == WideWidth && height == WideHeight &&
                WideJpeg(frame.Slice(TrccProtocol.Header, bytes));
        return frame[6] == 1 && width == 240 && height == 320 &&
            (format == PanelFormat.Classic && bytes == TrccProtocol.PayloadBytes ||
             format == PanelFormat.Square && bytes == SquarePayload);
    }
}
