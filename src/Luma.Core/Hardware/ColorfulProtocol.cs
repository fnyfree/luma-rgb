using System.Buffers.Binary;

namespace Luma.Core.Hardware;

/// <summary>Only lighting identification and volatile direct RGB, with an exact PCI allowlist.</summary>
public static class ColorfulProtocol
{
    public const byte LedAddress = 0x61;
    public const int ReplySize = 64;
    public static ReadOnlySpan<byte> Identify => [0xAA, 0xEF, 0x81, 2, 0x1C, 2];

    // The device and subsystem words use NvAPI_GPU_GetPCIIdentifiers ordering.
    // Matching by product name alone would include unrelated cards with different controllers.
    public static int FrameLength(uint device, uint subsystem)
    {
        if ((device & 0xFFFF) != 0x10DE || (subsystem & 0xFFFF) != 0x7377) return 0;
        return (device >> 16, subsystem >> 16) switch
        {
            (0x2C02, 0x1501) or (0x2C05 or 0x2F04, 0x1500 or 0x1501) or
            (0x2D04, 0x1530 or 0x1531) or (0x2D05, 0x1500 or 0x1501 or 0x1531) => 11,
            (0x2684, 0x1301) or (0x2786, 0x1200) => 122,
            (0x2684, 0x1400 or 0x1401) or (0x2704, 0x1500 or 0x1501) or
            (0x2783 or 0x2786, 0x1500) or (0x2705, 0x1500 or 0x2000) or
            (0x2803 or 0x2782 or 0x2689, 0x1400) => 11,
            (0x2206 or 0x2208, 0x1401) or (0x2216 or 0x2503 or 0x2504 or 0x2489, 0x1501 or 0x150A) or
            (0x2482, 0x1400 or 0x1581) or (0x2484 or 0x2489, 0x1401 or 0x140A) or
            (0x2484 or 0x2488, 0x150A) or (0x2504, 0x140A) => 11,
            _ => 0
        };
    }

    public static bool IsController(ReadOnlySpan<byte> reply) =>
        reply.Length is >= 6 and <= ReplySize && reply[..3].SequenceEqual(Identify[..3])
        && !reply[..6].SequenceEqual(Identify);

    public static void Encode(Span<byte> packet, Rgb color)
    {
        if (packet.Length is not (11 or 122)) throw new ArgumentException("不支持的显卡灯控报文。", nameof(packet));
        if (packet.Length == 11)
            ((ReadOnlySpan<byte>)[0xAA, 0xEF, 0x12, 3, 1, 0xFF]).CopyTo(packet);
        else
            ((ReadOnlySpan<byte>)[0xAA, 0xEF, 1, 4, 0x88, 0x26]).CopyTo(packet);
        for (var i = 6; i < packet.Length - 2; i += 3)
        {
            packet[i] = color.R;
            packet[i + 1] = color.G;
            packet[i + 2] = color.B;
        }
        ushort sum = 0;
        foreach (var value in packet[..^2]) sum += value;
        BinaryPrimitives.WriteUInt16LittleEndian(packet[^2..], sum);
    }
}
