using System.Buffers.Binary;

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
        if (response[5] is not (51 or 53 or 58))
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
}
