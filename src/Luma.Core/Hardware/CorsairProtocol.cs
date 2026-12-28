namespace Luma.Core.Hardware;

// Lighting Node software stream. No fan, reset, persistent-effect, brightness,
// bootloader or device LED-count commands. The count is a local frame limit.
internal static class CorsairProtocol
{
    internal const ushort Vendor = 0x1B1C;
    internal const int Size = 65, ReplySize = 17, Limit = 204, Chunk = 50;
    internal static int Ports(ushort pid) => pid switch
    {
        0x0C1A => 1,
        0x0C0B or 0x0C10 or 0x1D00 => 2,
        _ => 0
    };

    private static void Begin(Span<byte> packet, byte command)
    {
        if (packet.Length != Size) throw new ArgumentException(nameof(packet));
        packet.Clear();
        packet[1] = command;
    }

    internal static void Query(Span<byte> packet) => Begin(packet, 2);

    internal static void Software(Span<byte> packet, int port)
    {
        if ((uint)port > 1) throw new ArgumentOutOfRangeException(nameof(port));
        Begin(packet, 0x38);
        packet[2] = (byte)port;
        packet[3] = 2;
    }

    internal static void Plane(Span<byte> packet, int port, int offset, int length, int component, byte level)
    {
        if ((uint)port > 1 || (uint)component > 2 || length is < 1 or > Chunk ||
            offset < 0 || offset > Limit - length) throw new ArgumentOutOfRangeException();
        Begin(packet, 0x32);
        packet[2] = (byte)port;
        packet[3] = (byte)offset;
        packet[4] = (byte)length;
        packet[5] = (byte)component;
        packet.Slice(6, length).Fill(level);
    }

    internal static void Display(Span<byte> packet)
    {
        Begin(packet, 0x33);
        packet[2] = 0xFF;
    }

    internal static bool Acknowledged(ReadOnlySpan<byte> data) =>
        data.Length == ReplySize && data[0] == 0 && data[1] == 0;

    internal static string Firmware(ReadOnlySpan<byte> data)
    {
        if (!Acknowledged(data) || data[2..5].IndexOfAnyExcept((byte)0) < 0 ||
            data[2..5].IndexOfAnyExcept((byte)255) < 0)
            throw new OutputIOException(OutputProblem.Protocol, "未能核对海盗船控制器固件。");
        return $"{data[2]}.{data[3]}.{data[4]}";
    }
}
