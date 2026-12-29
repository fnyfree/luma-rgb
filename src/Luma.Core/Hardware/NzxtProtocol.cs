namespace Luma.Core.Hardware;

// HUE 2 lighting interface. Do not configure sensor reporting, PWM curves,
// firmware effects or a pump. A single channel mask can select several ports.
internal static class NzxtProtocol
{
    internal const ushort Vendor = 0x1E71;
    internal const int Size = 64;
    internal readonly record struct Port(int Number, int Leds)
    {
        internal byte Mask => (byte)(1 << (Number - 1));
    }

    internal static bool Kraken(ushort product) => product is 0x2007 or 0x2014 or 0x3008;
    internal static bool Rgb2023(ushort product) => product is 0x2012 or 0x2021;

    // The six-channel 2011/2019/201F controllers speak a different protocol.
    internal static int Channels(ushort product) => product switch
    {
        0x2001 => 4,
        0x2002 or 0x2006 or 0x2009 or 0x200D or 0x200E or 0x200F or 0x2010 => 2,
        0x2020 => 6,
        0x2007 or 0x2014 or 0x2012 or 0x2021 => 3,
        0x3008 => 1,
        _ => 0
    };

    private static int Leds(byte accessory) => accessory switch
    {
        0x01 or 0x04 or 0x0A => 10,
        0x02 or 0x05 or 0x0B or 0x0C or 0x17 or 0x18 or 0x19 => 8,
        0x06 => 6, 0x08 => 14, 0x09 => 15, 0x1C => 16,
        0x13 or 0x14 => 18, 0x15 or 0x16 => 20, 0x1D or 0x1F => 24,
        _ => 0
    };

    internal static Port[] Parse(ushort product, ReadOnlySpan<byte> reply)
    {
        int channels = Channels(product);
        if (channels == 0 || reply.Length != Size || reply[0] != 0x21 || reply[1] != 3 || reply[14] != channels)
            throw new OutputIOException(OutputProblem.Protocol, "NZXT 灯光接口与通道布局不匹配。");
        var ports = new List<Port>(channels);
        for (int i = 0; i < channels; i++)
        {
            var accessories = reply.Slice(15 + i * 6, 6);
            // Kraken Z3 only advertises an external strip. On X3 require
            // exactly one ring and logo on their dedicated channels.
            if (i > 0 && Kraken(product))
            {
                if (accessories[0] != (i == 1 ? 0x10 : 0x11) || accessories[1..].IndexOfAnyExcept((byte)0) >= 0)
                    throw new OutputIOException(OutputProblem.Protocol, "Kraken 灯环和标志的布局不匹配。");
                ports.Add(new(i + 1, i == 1 ? 8 : 1));
                continue;
            }
            int count = 0;
            bool ended = false;
            foreach (var accessory in accessories)
            {
                if (accessory == 0) { ended = true; continue; }
                int leds = Leds(accessory);
                if (ended || leds == 0 || count + leds > 40)
                    throw new OutputIOException(OutputProblem.Protocol, $"NZXT 灯口 {i + 1} 的配件布局暂不支持。");
                count += leds;
            }
            if (count > 0) ports.Add(new(i + 1, count));
        }
        if (ports.Count == 0) throw new OutputIOException(OutputProblem.NoDevices, "NZXT 未检测到灯光配件。");
        return ports.ToArray();
    }

    internal static void Query(Span<byte> data)
    {
        if (data.Length != Size) throw new ArgumentException(nameof(data));
        data.Clear();
        data[0] = 0x20;
        data[1] = 3;
    }

    // Two 20-pixel GRB banks, then one latch. All selected accessories
    // receive the same color. Unselected ports are left untouched.
    internal static void Pixels(Span<byte> data, byte mask, Rgb color)
    {
        if (data.Length != Size || mask is 0 or > 63) throw new ArgumentException();
        data[0] = 0x22;
        data[1] = 0x10;
        data[2] = mask;
        data[3] = 0;
        for (int i = 4; i < Size; i += 3)
        {
            data[i] = color.G;
            data[i + 1] = color.R;
            data[i + 2] = color.B;
        }
    }

    internal static void Apply(Span<byte> data, byte mask, ushort product)
    {
        if (data.Length != Size || mask == 0 || mask >= 1 << Channels(product)) throw new ArgumentException();
        data.Clear();
        data[0] = 0x22;
        data[1] = 0xA0;
        data[2] = mask;
        data[4] = 1;
        if (Kraken(product) || Rgb2023(product))
        {
            data[7] = 8;
            data[10] = 128;
        }
        else data[10] = 100;
        data[12] = 50;
        data[15] = 1;
    }
}
