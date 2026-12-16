namespace Luma.Tests;

internal static class Colors
{
    public static void Register(Action<string, Action> test)
    {
        test("HEX, shorthand, normalized output", () =>
        {
            Equal(new Rgb(170, 255, 204), Rgb.Parse(" #afc "));
            Equal("#0102F9", Rgb.Parse("0102f9").ToString());
            foreach (var s in new string?[] { null, "", "#", "#axb", "#ab", "#12345678", "-1f", "0x0000ff", "12 345" })
                True(!Rgb.TryParse(s, out _));
        });
        test("HSV hexagon, wrap and clamping", () =>
        {
            string[] corners = ["F00", "FF0", "0F0", "0FF", "00F", "F0F", "F00"];
            for (int i = 0; i < corners.Length; i++) Equal(Rgb.Parse(corners[i]), Rgb.FromHsv(i * 60, 1));
            Equal(Rgb.Parse("F0F"), Rgb.FromHsv(-60, 1));
            Equal(Rgb.White, Rgb.FromHsv(72, -1, 2));
            Equal(Rgb.Black, Rgb.FromHsv(72, 0, -1));
            Equal(new Rgb(128, 128, 128), Rgb.White.Scale(.5));
        });
        test("100,000 RGB to HSV round trips", () =>
        {
            var random = new Random(470);
            for (int i = 0; i < 100_000; i++)
            {
                var color = new Rgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
                var hsv = color.ToHsv();
                Equal(color, Rgb.FromHsv(hsv.Hue, hsv.Saturation, hsv.Value));
            }
        });
        test("Effect endpoints, speed range, brightness, black", () =>
        {
            var scene = Scene.Default with { Speed = 1, Brightness = 100 };
            foreach (var effect in Enum.GetValues<Effect>())
            {
                var value = scene with { Effect = effect };
                Equal(Rgb.Black, Effects.Sample(value, 0, 100));
                Equal(Effects.Sample(value, 100, 0), Effects.Sample(value, 100, 16));
                Equal(Effects.Sample(value, 100, 0), Effects.Sample(value with { Speed = 100 }, 100, 1.6));
            }
            Equal(scene.Color.Scale(.5), Effects.Sample(scene, 50, 3));
            Equal(scene.Secondary, Effects.Sample(scene with { Effect = Effect.Fade }, 100, 8));
            Equal(scene.Color, Effects.Sample(scene with { Effect = Effect.Breathe }, 100, 8));
            Equal(scene.Color.Scale(.08), Effects.Sample(scene with { Effect = Effect.Breathe }, 100, 0));
            True(Effects.Sample(scene with { Effect = Effect.Spectrum }, 100, 0)
                != Effects.Sample(scene with { Effect = Effect.Spectrum }, 100, 8));
        });
        test("Adaptive sampling spares slow fades, preserves faster transitions and stops identical colors", () =>
        {
            var fade = Preferences.FactoryPresets()[1].Scene;
            var slower = Effects.Interval(fade, fade.Brightness);
            True(slower > TimeSpan.FromMilliseconds(50) && slower <= TimeSpan.FromMilliseconds(125));
            Equal(TimeSpan.FromMilliseconds(50), Effects.Interval(fade with { Speed = 100 }, 100));
            Equal(TimeSpan.FromMilliseconds(125), Effects.Interval(fade with { Speed = 1 }, 2));
            True(!new LightingState(fade with { Color = fade.Secondary }, 68, Reason.Manual, null).Animated);
            True(!new LightingState(fade with { Color = Rgb.Black, Effect = Effect.Breathe }, 68, Reason.Manual, null).Animated);
        });
        test("Breathing samples small and large luminance ramps more frequently without changing their period", () =>
        {
            var breath = Scene.Default with { Effect = Effect.Breathe, Speed = 45 };
            Equal(TimeSpan.FromMilliseconds(30), Effects.Interval(breath, 33));
            Equal(TimeSpan.FromMilliseconds(20), Effects.Interval(breath with { Speed = 90 }, 100));
            Equal(TimeSpan.FromMilliseconds(45), Effects.Interval(breath with { Speed = 1 }, 2));
            foreach (int speed in new[] { 1, 25, 45, 75, 100 })
            {
                var scene = breath with { Speed = speed };
                double period = 16 * Math.Pow(.1, (speed - 1) / 99d);
                Equal(Effects.Sample(scene, 33, 0), Effects.Sample(scene, 33, period));
                Equal(scene.Color.Scale(.33), Effects.Sample(scene, 33, period / 2));
            }
        });
        test("Animation brightness never exceeds configured cap", () =>
        {
            foreach (var effect in Enum.GetValues<Effect>())
            foreach (var speed in new[] { 1, 25, 50, 100 })
            {
                var scene = Scene.Default with { Effect = effect, Speed = speed };
                for (int i = 0; i < 1000; i++)
                {
                    var color = Effects.Sample(scene, 40, i / 15d);
                    True(color.R <= 102 && color.G <= 102 && color.B <= 102);
                }
            }
        });
    }
}
