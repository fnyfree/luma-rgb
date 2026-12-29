using System.Buffers.Binary;

namespace Luma.Core.Hardware;

// Wooting RGB SDK matrix protocol on the multi-report configuration collection.
// No keyboard input, profile selection, remapping, storage or firmware commands.
internal static class WootingProtocol
{
    internal const ushort Vendor = 0x31E3, Size = 2047;
    internal const byte OutputReport = 5;
    internal const int Keys = 6 * 21;
    internal enum Command : byte { Inspect = 0x13, StartRgb = 0x21 }

    // The last nibble identifies a game controller setting, not a board revision.
    internal static bool Supported(ushort product) => (product & 15) <= 2 && (product & 0xFFF0) is
        0x1100 or 0x1200 or 0x1210 or 0x1220 or 0x1230 or 0x1300 or 0x1310 or 0x1320 or
        0x1340 or 0x1400 or 0x1410 or 0x1510;

    internal static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "Wooting 未确认多报告 RGB 接口。请核对固件和 Wootility 状态。");

    internal static byte[] Feature(Command command) => command is Command.Inspect or Command.StartRgb
        ? [1, 0xD1, 0xDA, (byte)command, 0, 0, 0, 0] : throw Invalid();

    internal static bool Matches(ReadOnlySpan<byte> reply, Command command)
    {
        if (reply.Length is < 7 or > Size || reply[0] is < 1 or > 6 ||
            reply[1] != 0xD1 || reply[2] != 0xDA || reply[3] != (byte)command || reply[4] != 0x88) return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(reply[5..]);
        return count <= reply.Length - 7 && command switch
        {
            Command.Inspect => count >= 4,
            Command.StartRgb => true,
            _ => false
        };
    }

    internal static ushort Pack(Rgb color) =>
        (ushort)(((color.R >> 3) << 11) | ((color.G >> 2) << 5) | (color.B >> 3));

    internal static void Frame(Span<byte> packet, ushort rgb565)
    {
        if (packet.Length != Size) throw Invalid();
        // Only 255 payload bytes are meaningful. Windows requires the advertised
        // report length including zero padding. Report 4 would truncate the matrix.
        packet[0] = OutputReport;
        packet[1] = 0xD1;
        packet[2] = 0xDA;
        packet[3] = 0x0B;
        for (int p = 4; p < 4 + Keys * 2; p += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(packet[p..], rgb565);
        packet[(4 + Keys * 2)..].Clear();
    }
}
