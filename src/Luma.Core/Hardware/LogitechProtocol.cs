namespace Luma.Core.Hardware;

// Direct USB mouse devices with HID++ 2.0 long reports. A product match
// permits feature discovery, never a fixed feature index or a receiver scan.
internal static class LogitechProtocol
{
    internal const ushort Vendor = 0x046D;
    internal const int Bytes = 20;
    internal const byte Extended = 0x71, Legacy = 0x70;
    internal readonly record struct Feature(byte Page, byte Index)
    {
        internal bool Modern => Page == Extended;
        internal bool Valid => Page is Legacy or Extended && Index is > 0 and < 0x80;
    }
    internal readonly record struct Zone(byte Number, byte StaticIndex);

    internal static bool Supported(ushort product) => product is
        0xC080 or 0xC081 or 0xC082 or 0xC083 or 0xC084 or 0xC085 or 0xC086 or 0xC087 or 0xC088 or
        0xC08B or 0xC08C or 0xC08D or 0xC08F or 0xC090 or 0xC091 or 0xC092 or 0xC095 or 0xC09D or 0xC332;

    internal static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "罗技 HID++ 灯控回执或灯区布局不匹配，已停止同步。");

    // Correlate each request, including successive updates of the same zone.
    private static void Begin(Span<byte> packet, byte feature, byte function)
    {
        if (packet.Length != Bytes) throw Invalid();
        int tag = (packet[3] & 15) % 15 + 1;
        packet.Clear();
        packet[0] = 0x11;
        packet[1] = 0xFF;
        packet[2] = feature;
        packet[3] = (byte)(function | tag);
    }

    internal static void Lookup(Span<byte> query, byte page)
    {
        if (page is not (Extended or Legacy)) throw Invalid();
        Begin(query, 0, 0);
        query[4] = 0x80;
        query[5] = page;
    }

    internal static void Info(Span<byte> query, Feature feature, byte zone = 0xFF, byte effect = 0xFF)
    {
        if (!feature.Valid || zone != 0xFF && zone >= 8 || effect != 0xFF && (zone == 0xFF || effect >= 16))
            throw Invalid();
        byte function = feature.Modern || zone == 0xFF ? (byte)0 : (byte)(effect == 0xFF ? 0x10 : 0x20);
        Begin(query, feature.Index, function);
        if (feature.Modern || zone != 0xFF) query[4] = zone;
        if (feature.Modern || effect != 0xFF) query[5] = effect;
    }

    internal static void Static(Span<byte> command, Feature feature, Zone zone, Rgb color)
    {
        if (!feature.Valid || zone.Number >= 8 || zone.StaticIndex >= 16) throw Invalid();
        Begin(command, feature.Index, feature.Modern ? (byte)0x10 : (byte)0x30);
        command[4] = zone.Number;
        command[5] = zone.StaticIndex;
        command[6] = color.R;
        command[7] = color.G;
        command[8] = color.B;
        command[9] = 2; // direct transition
        // Persistence and power flags at report byte 16 remain zero.
    }

    internal static bool Matches(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> sent)
    {
        if (sent.Length != Bytes || reply.Length != Bytes) throw Invalid();
        if (reply[0] != 0x11 || reply[1] != 0xFF) return false;
        if (reply[2] == 0xFF && reply[3] == sent[2] && reply[4] == sent[3]) throw Invalid();
        return reply[2..4].SequenceEqual(sent[2..4]);
    }

    internal static byte Count(Feature feature, ReadOnlySpan<byte> reply)
    {
        if (!feature.Valid || reply.Length != Bytes ||
            feature.Modern && (reply[4] != 0xFF || reply[5] != 0xFF)) throw Invalid();
        byte count = reply[feature.Modern ? 6 : 4];
        return count is > 0 and <= 8 ? count : throw Invalid();
    }

    internal static byte Effects(Feature feature, ReadOnlySpan<byte> reply, byte zone)
    {
        if (!feature.Valid || reply.Length != Bytes || reply[4] != zone || feature.Modern && reply[5] != 0xFF)
            throw Invalid();
        byte effects = reply[feature.Modern ? 8 : 7];
        return effects is > 0 and <= 16 ? effects : throw Invalid();
    }

    internal static bool IsStatic(ReadOnlySpan<byte> reply, byte zone, byte effect)
    {
        if (reply.Length != Bytes || reply[4] != zone || reply[5] != effect) throw Invalid();
        return reply[6] == 0 && reply[7] == 1;
    }
}
