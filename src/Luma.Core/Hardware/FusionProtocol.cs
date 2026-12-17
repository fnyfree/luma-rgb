using System.Buffers.Binary;

namespace Luma.Core.Hardware;

// RGB Fusion 2.0 USB, single controller, one whole-board color. The public
// surface deliberately has no arbitrary packet, zone, flash or calibration API.
internal sealed class FusionProtocol
{
    internal const int Bytes = 64;
    internal const byte Report = 0xCC;
    internal const ushort UsagePage = 0xFF89;
    internal const ushort Vendor = 0x048D;
    private readonly ushort _mask;

    internal FusionProtocol(ushort product)
    {
        _mask = product switch
        {
            0x5702 => 0x00FF,
            0x5711 => 0x07FF,
            _ => throw new InvalidDataException("未知的 RGB Fusion USB 控制器。")
        };
    }

    private static void Prefix(Span<byte> data, byte instruction)
    {
        if (data.Length != Bytes) throw new InvalidDataException();
        data.Clear();
        data[0] = Report;
        data[1] = instruction;
    }

    internal static void Request(Span<byte> data) => Prefix(data, 0x60);
    internal static uint Identify(ReadOnlySpan<byte> response)
    {
        if (response.Length == Bytes && response[0] == Report)
        {
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(response[4..]);
            var text = response.Slice(12, 28);
            int end = text.IndexOf((byte)0);
            if (end >= 0) text = text[..end];
            if (version is not (0 or uint.MaxValue) && !text.IsEmpty &&
                !text.ContainsAnyExceptInRange((byte)32, (byte)126) && text.ContainsAnyExcept((byte)32))
                return version;
        }
        throw new InvalidDataException("RGB Fusion 硬件信息不匹配，已跳过调色。");
    }

    // Stage a solid color, latch it, then on the first frame let the
    // addressable headers follow the staged effect. Keep saved lengths.
    internal void Color(Span<byte> data, Rgb color)
    {
        Prefix(data, 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(data[2..], _mask);
        data[11] = 1;      // static
        data[12] = 255;    // brightness is already baked into the color
        data[14] = color.B;
        data[15] = color.G;
        data[16] = color.R;
    }

    internal void Latch(Span<byte> data)
    {
        Prefix(data, 0x28);
        BinaryPrimitives.WriteUInt16LittleEndian(data[2..], _mask);
    }

    internal static void FollowEffect(Span<byte> data) => Prefix(data, 0x32);
}
