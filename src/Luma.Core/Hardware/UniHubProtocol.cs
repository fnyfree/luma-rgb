namespace Luma.Core.Hardware;

/// <summary>Only populated ports participate. Counts are explicit because SL V2 does not advertise them.</summary>
public readonly record struct UniFanLayout(byte First, byte Second, byte Third, byte Fourth)
{
    internal bool Valid => First <= 6 && Second <= 6 && Third <= 6 && Fourth <= 6;
    internal int Count(int index) => index switch
    {
        0 => First, 1 => Second, 2 => Third, 3 => Fourth,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    internal UniFanLayout Change(int index, int fans)
    {
        if (fans is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(fans));
        return index switch
        {
            0 => this with { First = (byte)fans }, 1 => this with { Second = (byte)fans },
            2 => this with { Third = (byte)fans }, 3 => this with { Fourth = (byte)fans },
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
    }
}

// UNI HUB SL V2 lighting only. Deliberately no PWM, motherboard-sync, flash,
// controller configuration, LCD or motor commands. Other hubs use different framing.
internal static class UniHubProtocol
{
    internal const ushort Vendor = 0x0CF2, Size = 353;
    internal const byte Report = 0xE0;
    internal const int LedsPerFan = 16;
    internal static bool Supported(ushort product) => product is 0xA103 or 0xA105;

    internal static void Frame(Span<byte> destination, int channel, int fans, Rgb color, int part)
    {
        if (channel is < 0 or > 3 || fans is < 1 or > 6 || destination.Length != Size || part is < 0 or > 2)
            throw new ArgumentOutOfRangeException();
        destination.Clear();
        destination[0] = Report;
        if (part == 0)
        {
            destination[1] = 0x10;
            destination[2] = 0x60;
            destination[3] = (byte)((channel << 4) | fans);
        }
        else if (part == 1)
        {
            destination[1] = (byte)(0x30 + channel);
            for (int i = 2; i < 2 + fans * LedsPerFan * 3; i += 3)
            {
                destination[i] = color.R;
                destination[i + 1] = color.B;
                destination[i + 2] = color.G;
            }
        }
        else
        {
            destination[1] = (byte)(0x10 + channel);
            destination[2] = 1; // fixed colour, brightness already applied by Luma
        }
    }
}
