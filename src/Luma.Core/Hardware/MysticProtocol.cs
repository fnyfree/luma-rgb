namespace Luma.Core.Hardware;

// 0DB0:0076 describes a family, not a layout. Use the existing per-board
// allowlist, the exact HID descriptor and the user's current port lengths.
// Only transient per-pixel reports leave this encoder. Never synthesize a
// controller setup, select-all, LED count update, store or probing frame.
internal static class MysticProtocol
{
    internal const ushort Vendor = 0x0DB0, Product = 0x0076;
    internal const int FeatureBytes = 761, ConfigurationBytes = 290, ColorBytes = 727;
    internal const byte ReadLayout = 0x50, Pixels = 0x51;
    internal readonly record struct Port(byte Row, byte Count)
    {
        internal string Label => Row switch { 3 => "JAF", 4 => "IO Shield", _ => $"JARGB {Row + 1}" };
        internal byte? Header => Row == 4 ? null : (byte)(Row + 1);
    }

    internal static int PortCount(string board) =>
        MsiHeaders.CommonModel(board, 4) ? 4 : MsiHeaders.CommonModel(board, 5) ? 5 : 0;

    internal static Port[] Read(string board, ReadOnlySpan<byte> report)
    {
        int ports = PortCount(board);
        if (ports == 0 || report.Length != FeatureBytes || report[0] != ReadLayout ||
            report[ConfigurationBytes - 1] > 1 || report[ConfigurationBytes..].IndexOfAnyExcept((byte)0) >= 0)
            throw new OutputIOException(OutputProblem.Protocol, "微星灯口配置与主板不匹配，已跳过直连。");

        var result = new List<Port>(ports);
        for (byte i = 0; i < ports; i++)
        {
            var area = report.Slice(1 + i * 16, 16);
            if (area[15] == 0) continue;
            // An unknown or firmware-controlled zone is never initialized by Luma.
            if (area[0] != 9 || (area[14] & 7) is 0 or > 5 || area[15] > 240)
                throw new OutputIOException(OutputProblem.Protocol, "微星灯口未处于可用的直控模式，已保留主板设置。");
            // The fixed shield is ten pixels, irrespective of its cycle count.
            if (i == 4 && area[15] < 10) throw new OutputIOException(OutputProblem.Protocol, "微星 IO 灯区长度不匹配。");
            result.Add(new(i, i == 4 ? (byte)10 : area[15]));
        }
        if (result.Count == 0)
            throw new OutputIOException(OutputProblem.NoDevices, "微星灯口长度均为 0，已跳过直连。");
        return result.ToArray();
    }

    internal static void Encode(Span<byte> buffer, Port port, Rgb color)
    {
        if (buffer.Length != FeatureBytes || port.Row > 4 || port.Count is 0 or > 240 ||
            port.Row == 4 && port.Count != 10) throw new ArgumentOutOfRangeException(nameof(port));
        buffer.Clear();
        buffer[0] = Pixels;
        buffer[1] = 9;
        buffer[2] = port.Row switch { 3 => 8, 4 => 6, _ => 4 };
        if (port.Row < 3) buffer[3] = port.Row;
        buffer[6] = port.Count;
        for (int i = 7; i < 7 + 3 * port.Count; i += 3)
        {
            buffer[i] = color.R;
            buffer[i + 1] = color.G;
            buffer[i + 2] = color.B;
        }
    }
}
