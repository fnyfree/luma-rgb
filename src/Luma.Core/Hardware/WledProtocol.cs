using System.Buffers.Binary;
using System.Net;
using System.Text.Json;

namespace Luma.Core.Hardware;

// A single user-selected unicast endpoint. No discovery, broadcast, host
// names, arbitrary ports, URLs or settings imported from WLED presets.
internal static class WledProtocol
{
    internal const int Port = 21324, MaxInfo = 16384;
    internal const int Direct = 490, Part = 489, Maximum = 4 * Part;
    internal const byte Timeout = 6;
    internal const int RenewalSeconds = 2;

    internal static bool PrivateAddress(string? text)
    {
        if (text is not { Length: >= 7 and <= 15 } || !IPAddress.TryParse(text, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != text)
            return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _) || bytes[3] is 0 or 255) return false;
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
    }

    private static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "WLED 信息不匹配。请核对灯珠数、实时输入和默认 UDP 端口 21324。");

    internal static int ReadInfo(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxInfo) throw Invalid();
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            var info = doc.RootElement;
            if (info.ValueKind != JsonValueKind.Object ||
                !info.TryGetProperty("brand", out var brand) || !brand.ValueEquals("WLED") ||
                !info.TryGetProperty("ver", out var version) || version.GetString() is not { Length: > 0 and <= 64 } ||
                !info.TryGetProperty("udpport", out var port) || !port.TryGetInt32(out int udp) || udp != Port ||
                !info.TryGetProperty("leds", out var strip) || !strip.TryGetProperty("count", out var count) ||
                !count.TryGetInt32(out int leds) || leds is < 1 or > Maximum ||
                strip.TryGetProperty("lc", out var caps) && (!caps.TryGetInt32(out int flags) || flags < 0 || (flags & 1) == 0) ||
                !info.TryGetProperty("live", out var live) || live.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid();
            if (info.TryGetProperty("liveseg", out var segment) && (!segment.TryGetInt32(out int index) || index != -1))
                throw new OutputIOException(OutputProblem.Protocol, "请在 WLED 中关闭仅向主分段实时输出。");
            if (live.GetBoolean()) throw new DeviceBusyException("WLED 已有实时输入，请先停止其他发送端。");
            return leds;
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException) { throw Invalid(); }
    }

    // DRGB fits in one datagram up to 490 LEDs. For a longer strip each
    // DNRGB datagram includes the 16-bit start index in network byte order.
    internal static byte[][] Allocate(int leds)
    {
        if (leds is < 1 or > Maximum) throw new ArgumentOutOfRangeException(nameof(leds));
        bool direct = leds <= Direct;
        var packets = new byte[direct ? 1 : (leds + Part - 1) / Part][];
        for (int i = 0; i < packets.Length; i++)
        {
            int first = i * Part;
            int pixels = direct ? leds : Math.Min(Part, leds - first);
            var packet = packets[i] = new byte[(direct ? 2 : 4) + 3 * pixels];
            packet[0] = direct ? (byte)2 : (byte)4;
            packet[1] = Timeout;
            if (!direct) BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)first);
        }
        return packets;
    }

    internal static void Fill(byte[][] packets, Rgb color)
    {
        foreach (var packet in packets)
            for (int i = packet[0] == 2 ? 2 : 4; i < packet.Length; i += 3)
            {
                packet[i] = color.R;
                packet[i + 1] = color.G;
                packet[i + 2] = color.B;
            }
    }
}
