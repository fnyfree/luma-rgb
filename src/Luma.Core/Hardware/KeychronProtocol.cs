namespace Luma.Core.Hardware;

// VIA 12/13, QMK RGB Matrix channel only. Raw HID can also be used for
// keymaps and persistent profiles. Do not accept an arbitrary command,
// device ID or channel from user settings, imports or IPC.
internal static class KeychronProtocol
{
    internal const ushort Vendor = 0x3434;
    internal const int Bytes = 33; // report 0 and 32 payload bytes
    private const byte Set = 7, Get = 8, Matrix = 3, Level = 1, Effect = 2, Color = 4;
    internal enum Query { Version, Mode, Brightness, HueSat }

    // Each entry matches a wired QMK keyboard.json with RGB Matrix.
    // Variants differ by layout and encoder. Do not extrapolate by family.
    internal static bool Supported(ushort id) => id is
        >= 0x0106 and <= 0x0109 or >= 0x0110 and <= 0x0113 or >= 0x0120 and <= 0x0123 or
        0x0142 or >= 0x0150 and <= 0x0153 or >= 0x0160 and <= 0x0163 or 0x0170 or 0x0172 or
        >= 0x0180 and <= 0x0183 or >= 0x0190 and <= 0x0193 or 0x01A1 or 0x01A3 or
        0x01E0 or 0x01E1 or 0x01D1 or 0x01D3 or
        >= 0x0310 and <= 0x0313 or >= 0x0320 and <= 0x0323 or >= 0x0330 and <= 0x0333 or
        0x0340 or 0x0342 or >= 0x0350 and <= 0x0353 or >= 0x0360 and <= 0x0363 or
        0x0370 or 0x0372 or >= 0x0380 and <= 0x0383 or 0x03A1 or 0x03A3;

    internal static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "键盘未返回匹配的 VIA RGB Matrix 回执。");

    private static void Begin(Span<byte> packet, byte command, byte field)
    {
        if (packet.Length != Bytes) throw Invalid();
        packet.Clear();
        packet[1] = command;
        packet[2] = Matrix;
        packet[3] = field;
    }

    internal static void Ask(Span<byte> packet, Query query, bool repeat = false)
    {
        if (packet.Length != Bytes) throw Invalid();
        if (query == Query.Version)
        {
            packet.Clear();
            packet[1] = 1;
            return;
        }
        Begin(packet, Get, query switch
        {
            Query.Mode => Effect, Query.Brightness => Level, Query.HueSat => Color, _ => throw Invalid()
        });
        // An unsupported firmware may echo the entire query. A valid mode
        // overwrites the sentinel. For the other fields request twice using
        // opposite sentinels, since their entire byte range can be valid.
        packet[4] = repeat ? (byte)0xC3 : (byte)0x3C;
        if (query == Query.HueSat) packet[5] = packet[4];
    }

    internal static void Brightness(Span<byte> packet, byte value)
    {
        Begin(packet, Set, Level);
        packet[4] = value;
    }

    internal static void HueSat(Span<byte> packet, (byte Hue, byte Saturation) hs)
    {
        Begin(packet, Set, Color);
        packet[4] = hs.Hue;
        packet[5] = hs.Saturation;
    }

    internal static (byte Hue, byte Saturation) HueSat(Rgb rgb)
    {
        var (h, s, _) = rgb.ToHsv();
        return ((byte)((int)(h * (256d / 360d) + .5) & 255), (byte)(s * 255 + .5));
    }

    internal static bool Accepted(ReadOnlySpan<byte> request, ReadOnlySpan<byte> answer)
    {
        if (request.Length != Bytes || answer.Length != Bytes || request[0] != 0 ||
            !answer[..2].SequenceEqual(request[..2])) return false;
        if (request[1] == 1)
            return request[2..].IndexOfAnyExcept((byte)0) < 0 && answer[2] == 0 &&
                answer[3] is 12 or 13 && answer[4..].IndexOfAnyExcept((byte)0) < 0;
        if (request[2] != Matrix || !answer[..4].SequenceEqual(request[..4])) return false;
        int end = request[3] == Color ? 6 : 5;
        if (request[end..].IndexOfAnyExcept((byte)0) >= 0 || answer[end..].IndexOfAnyExcept((byte)0) >= 0)
            return false;
        return request[1] switch
        {
            Get => request[3] is Level or Effect or Color,
            Set => request[3] is Level or Color && request.SequenceEqual(answer),
            _ => false
        };
    }
}
