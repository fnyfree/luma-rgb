using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Luma.Core;

[JsonConverter(typeof(RgbJsonConverter))]
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = default;
    public static readonly Rgb White = new(255, 255, 255);

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";

    public static Rgb Parse(string value) => TryParse(value, out var color)
        ? color : throw new FormatException("颜色应为 #RRGGBB，例如 #65BAFF。");

    public static bool TryParse(string? value, out Rgb color)
    {
        color = default;
        var span = value.AsSpan().Trim();
        if (span.StartsWith('#')) span = span[1..];
        if (span.Length is not (3 or 6)
            || !uint.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n))
            return false;

        color = span.Length == 3
            ? new((byte)((n >> 8) * 17), (byte)(((n >> 4) & 15) * 17), (byte)((n & 15) * 17))
            : new((byte)(n >> 16), (byte)(n >> 8), (byte)n);
        return true;
    }

    private static byte Channel(double value) => (byte)Math.Clamp((int)(value + .5), 0, 255);

    public Rgb Scale(double value)
    {
        if (value >= 1) return this;
        return value <= 0 ? Black : new(Channel(R * value), Channel(G * value), Channel(B * value));
    }

    public Rgb Mix(Rgb other, double fraction)
    {
        var t = Math.Clamp(fraction, 0, 1);
        return new(Channel(R + (other.R - R) * t),
            Channel(G + (other.G - G) * t), Channel(B + (other.B - B) * t));
    }

    public (double Hue, double Saturation, double Value) ToHsv()
    {
        var max = Math.Max(R, Math.Max(G, B));
        var min = Math.Min(R, Math.Min(G, B));
        var range = (double)(max - min);
        if (range == 0) return (0, 0, max / 255d);
        var hue = max == R ? (G - B) / range : max == G ? 2 + (B - R) / range : 4 + (R - G) / range;
        return ((hue * 60 + 360) % 360, range / max, max / 255d);
    }

    public static Rgb FromHsv(double hue, double saturation, double value = 1)
    {
        var step = ((hue % 360 + 360) % 360) / 60;
        var v = Math.Clamp(value, 0, 1) * 255;
        var c = v * Math.Clamp(saturation, 0, 1);
        var x = c * (1 - Math.Abs(step % 2 - 1));
        var m = v - c;
        var hi = Channel(v);
        var mid = Channel(x + m);
        var lo = Channel(m);
        return (int)step switch
        {
            0 => new(hi, mid, lo),
            1 => new(mid, hi, lo),
            2 => new(lo, hi, mid),
            3 => new(lo, mid, hi),
            4 => new(mid, lo, hi),
            _ => new(hi, lo, mid)
        };
    }
}

public sealed class RgbJsonConverter : JsonConverter<Rgb>
{
    public override Rgb Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && Rgb.TryParse(reader.GetString(), out var rgb)) return rgb;
        throw new JsonException("颜色应为 #RRGGBB。");
    }

    public override void Write(Utf8JsonWriter writer, Rgb value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
