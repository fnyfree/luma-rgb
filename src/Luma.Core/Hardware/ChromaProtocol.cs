namespace Luma.Core.Hardware;

// Chroma extended-matrix devices. Only read firmware and set one volatile
// RGB value. No profile storage, mode switching, brightness, macros or polling.
internal static class ChromaProtocol
{
    internal const ushort Vendor = 0x1532;
    internal const int Bytes = 91; // Report zero followed by 90 bytes.
    internal readonly record struct Model(ushort Product, byte Interface, byte Transaction, byte Led,
        DeviceClass Category);

    // Keep data for the four fields which actually affect a report. Do not
    // assume all revisions of a named peripheral use the same matrix format.
    internal static Model? Find(ushort product) => product switch
    {
        0x0241 or 0x0228 or 0x025E or 0x025D or 0x028F or 0x02A1 or 0x02A3 or 0x0294 =>
            new(product, 2, 0x1F, 5, DeviceClass.Keyboard),
        0x025A or 0x0A24 or 0x022A or 0x023F or 0x021E or 0x0227 or 0x0226 or 0x0257 or 0x0243 =>
            new(product, 2, 0x3F, 5, DeviceClass.Keyboard),
        0x0086 or 0x0088 or 0x00AA or 0x00AB or 0x00CC or 0x00CD or 0x00D6 or 0x00D7 or 0x00B9 or
        0x00AF or 0x00B0 or 0x0084 or 0x008C or 0x006C or 0x0093 or 0x008D or 0x00A7 or 0x00A8 =>
            new(product, 0, 0x1F, 0, DeviceClass.Mouse),
        0x005C => new(product, 0, 0x3F, 0, DeviceClass.Mouse),
        0x0C01 or 0x0C02 or 0x0C04 or 0x0C05 => new(product, 0, 0x3F, 0, DeviceClass.Mousemat),
        0x0F09 => new(product, 2, 0x3F, 0, DeviceClass.Strip),
        0x0F1F => new(product, 0, 0x3F, 0, DeviceClass.Strip),
        0x0F13 => new(product, 2, 0x1F, 0, DeviceClass.Case),
        0x0F08 => new(product, 0, 0x3F, 0, DeviceClass.HeadsetStand),
        0x0F20 => new(product, 0, 0x1F, 0, DeviceClass.HeadsetStand),
        0x0F0D or 0x0F2B or 0x0F1D => new(product, 0, 0x1F, 0, DeviceClass.Accessory),
        _ => null
    };

    private static byte Check(ReadOnlySpan<byte> packet)
    {
        byte sum = 0;
        foreach (byte b in packet[3..89]) sum ^= b;
        return sum;
    }

    private static void Start(Span<byte> packet, Model model)
    {
        if (packet.Length != Bytes || Find(model.Product) != model) throw new ArgumentException("未知 Chroma 接口。");
        packet.Clear();
        packet[2] = model.Transaction;
    }

    internal static void Firmware(Span<byte> packet, Model model)
    {
        Start(packet, model);
        packet[6] = 2;
        packet[8] = 0x81;
        packet[89] = Check(packet);
    }

    internal static void Static(Span<byte> packet, Model model, Rgb color)
    {
        Start(packet, model);
        packet[6] = 9;
        packet[7] = 0x0F;
        packet[8] = 2;
        // The storage selector at byte 9 is always zero.
        packet[10] = model.Led;
        packet[11] = 1;
        packet[14] = 1;
        packet[15] = color.R;
        packet[16] = color.G;
        packet[17] = color.B;
        packet[89] = Check(packet);
    }

    internal static bool Allowed(ReadOnlySpan<byte> data, Model model)
    {
        if (data.Length != Bytes || Find(model.Product) != model) return false;
        Span<byte> expected = stackalloc byte[Bytes];
        if (data[7] == 0) Firmware(expected, model);
        else Static(expected, model, new(data[15], data[16], data[17]));
        return data.SequenceEqual(expected);
    }

    // Busy is not success. A stale reply, failed status or damaged packet
    // cannot authorize the first output or advance the last accepted color.
    internal static bool Complete(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> command)
    {
        if (reply.Length != Bytes || command.Length != Bytes || reply[0] != 0 || reply[90] != 0) throw Invalid();
        if (reply[1] == 0) return false;
        if (reply[2] != command[2] || reply[3..6].IndexOfAnyExcept((byte)0) >= 0 ||
            !reply[7..9].SequenceEqual(command[7..9]) || reply[89] != Check(reply)) throw Invalid();
        if (reply[1] == 1) return false;
        if (reply[1] != 2 || reply[6] != command[6]) throw Invalid();
        if (command[7] == 0 && command[8] == 0x81)
        {
            if (reply[9] is 0xFF || (reply[9] | reply[10]) == 0) throw Invalid();
            return true;
        }
        if (command[7] != 0x0F || command[8] != 2 || command[6] != 9) throw Invalid();
        // Static commands reuse the model's transaction byte. A prior reply
        // can have both a valid checksum and the right header. Only accept
        // the full effect, channel and RGB echo; otherwise poll without resending.
        return reply[9..18].SequenceEqual(command[9..18]);
    }

    internal static OutputIOException Invalid() =>
        new(OutputProblem.Protocol, "Chroma 灯控接口或回执不匹配，请检查型号并退出 Synapse。");
}
