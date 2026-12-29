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
        test("Breathing reduces work at both turns without changing tempo, mode limits or brightness", () =>
        {
            var sample = Scene.Default with { Effect = Effect.Breathe, Color = new(137, 255, 202), Speed = 45 };
            var modeLimit = TimeSpan.FromMilliseconds(100);
            Equal(modeLimit, Effects.BreathDelay(sample, 40, 1.2, modeLimit));
            Equal(TimeSpan.Zero, Effects.BreathDelay(sample, 40, 1.2, TimeSpan.Zero));
            var other = TimeSpan.FromMilliseconds(50);
            Equal(other, Effects.BreathDelay(sample with { Effect = Effect.Fade }, 40, 1.2, other));
            foreach (int speed in new[] { 1, 16, 40, 45, 70, 100 })
            foreach (int level in new[] { 2, 10, 33, 40, 67, 100 })
            {
                var scene = sample with { Speed = speed };
                double period = 16 * Math.Pow(.1, (speed - 1) / 99d);
                var minimum = Effects.Interval(scene, level);
                var fastest = Effects.BreathDelay(scene, level, period / 4, minimum);
                True(Effects.BreathDelay(scene, level, 0, minimum) >= fastest);
                True(Effects.BreathDelay(scene, level, period / 2, minimum) >= fastest);
                int steps = 0, highest = 0, jump = 0;
                double time = 0;
                int previous = Effects.Sample(scene, level, 0).G;
                while (time < period)
                {
                    var delay = Effects.BreathDelay(scene, level, time, minimum);
                    True(delay >= minimum && delay.TotalMilliseconds <= 125);
                    time += delay.TotalSeconds;
                    int next = Effects.Sample(scene, level, time).G;
                    highest = Math.Max(highest, next);
                    jump = Math.Max(jump, Math.Abs(next - previous));
                    previous = next;
                    steps++;
                }
                True(Math.Abs(highest - scene.Color.Scale(level / 100d).G) <= 1);
                if (speed == 45 && level == 40)
                    True(steps is >= 95 and <= 115 && jump <= 3);
            }
        });
        test("Breathing has smooth turns with the same endpoints, symmetry and average light", () =>
        {
            var breath = Scene.Default with { Effect = Effect.Breathe, Color = Rgb.White };
            for (int speed = 1; speed <= 100; speed++)
            {
                var scene = breath with { Speed = speed };
                double period = 16 * Math.Pow(.1, (speed - 1) / 99d);
                int previous = 0;
                for (int i = 0; i <= 128; i++)
                {
                    var seconds = period * i / 256;
                    var color = Effects.Sample(scene, 100, seconds);
                    True(color.G >= previous);
                    True(Math.Abs(color.G - Effects.Sample(scene, 100, period - seconds).G) <= 1);
                    Equal(color, Effects.Sample(scene, 100, -seconds));
                    int opposite = Effects.Sample(scene, 100, period / 2 - seconds).G;
                    True(Math.Abs(color.G + opposite - 255 * 1.08) <= 1);
                    previous = color.G;
                }
                Equal(255, previous);
            }
        });
        test("A long Aura transfer contains complete evenly spaced subframes without oversampling", () =>
        {
            const int window = 83;
            var breath = Scene.Default with { Effect = Effect.Breathe, Color = new(137, 255, 202) };
            foreach (var (level, speed) in new[] { (40, 45), (52, 38), (55, 80), (65, 31), (100, 90) })
            {
                var scene = breath with { Speed = speed };
                var minimum = Effects.Interval(scene, level);
                int biggest = 0, fastest = 0, count = 0;
                for (int i = 0; i < 500; i++)
                {
                    double t = i * window / 1000d;
                    int n = Effects.BreathSlices(scene, level, t, minimum, window);
                    True(n >= 1 && window >= n * minimum.TotalMilliseconds);
                    count += n;
                    int start = Effects.Sample(scene, level, t).G, last = start;
                    for (int j = 1; j <= n; j++)
                    {
                        int sample = Effects.Sample(scene, level, t + window * j / (1000d * n)).G;
                        fastest = Math.Max(fastest, Math.Abs(sample - last));
                        last = sample;
                    }
                    biggest = Math.Max(biggest, Math.Abs(last - start));
                }
                if (level == 40) True(biggest <= 4 && fastest <= 2 && count is >= 750 and <= 900);
                if (level == 52) True(biggest <= 5 && fastest <= 3);
                if (level == 55) True(biggest <= 12 && fastest <= 4 && count is >= 1200 and <= 1400);
            }
        });
        test("Fast samples fit the measured Aura window and expand for large brightness changes", () =>
        {
            var breath = Scene.Default with { Effect = Effect.Breathe, Color = new(137, 255, 202) };
            foreach (var (level, speed, expected) in new[] { (40, 16, 2), (40, 45, 2), (55, 80, 3), (100, 90, 4) })
            {
                var scene = breath with { Speed = speed };
                double middle = 4 * Math.Pow(.1, (speed - 1) / 99d);
                Equal(expected, Effects.BreathSlices(scene, level, middle, Effects.Interval(scene, level), 83));
            }
        });
        test("Gentle breathing stays smooth across a changing board latency without wasting turn frames", () =>
        {
            var scene = Scene.Default with { Effect = Effect.Breathe, Speed = 16, Color = new(137, 255, 202) };
            var minimum = Effects.Interval(scene, 40);
            True(Effects.BreathDelay(scene, 40, 2, minimum).TotalMilliseconds is >= 40 and <= 48);
            for (int window = 76; window <= 94; ++window)
            {
                Equal(2, Effects.BreathSlices(scene, 40, 2, minimum, window));
                Equal(1, Effects.BreathSlices(scene, 40, 0, minimum, window));
                Equal(1, Effects.BreathSlices(scene, 40, 2, TimeSpan.FromMilliseconds(100), window));
            }
            Equal(1, Effects.BreathSlices(scene, 40, 3.6, minimum, 87));
            Equal(2, Effects.BreathSlices(scene, 40, 3.6, minimum, 94));
            Equal(2, Effects.BreathSlices(scene, 27, 3.6, Effects.Interval(scene, 27), 92));
            int count = 0, largest = 0, darkJump = 0;
            for (int i = 0; i < 1000; i++)
            {
                double t = i * .087;
                int n = Effects.BreathSlices(scene, 40, t, minimum, 87);
                count += n;
                int previous = Effects.Sample(scene, 40, t).G;
                for (int j = 1; j <= n; j++)
                {
                    int next = Effects.Sample(scene, 40, t + .087 * j / n).G;
                    int delta = Math.Abs(next - previous);
                    largest = Math.Max(largest, delta);
                    if (Math.Min(next, previous) is >= 24 and < 56) darkJump = Math.Max(darkJump, delta);
                    previous = next;
                }
            }
            True(count is >= 1300 and <= 1430 && largest <= 2 && darkJump <= 1);
        });
        test("All 100 breath speeds respect the transport budget and the smooth ramp's maximum slope", () =>
        {
            int[] levels = [1, 10, 27, 40, 65, 100];
            int[] windows = [31, 47, 70, 83, 89, 94, 120, 165];
            for (int speed = 1; speed <= 100; ++speed)
            {
                var scene = Scene.Default with { Effect = Effect.Breathe, Color = new(137, 255, 202), Speed = speed };
                double period = 16 * Math.Pow(.1, (speed - 1) / 99d);
                foreach (var level in levels)
                {
                    var minimum = Effects.Interval(scene, level);
                    // A half ramp has a linear middle with derivative 4/3.
                    // The two quarter turns ease to zero and never exceed it.
                    double perSecond = 255 * level / 100d * .92 * 4 / 3 / (period / 2);
                    foreach (var window in windows)
                    for (int phase = 0; phase < 96; ++phase)
                    {
                        double t = period * phase / 96;
                        int parts = Effects.BreathSlices(scene, level, t, minimum, window);
                        True(parts >= 1 && parts <= Math.Max(1, (int)(window / minimum.TotalMilliseconds)));
                        double dt = window / (1000d * parts);
                        int bound = (int)Math.Ceiling(perSecond * dt + 1e-9);
                        int previous = Effects.Sample(scene, level, t).G;
                        for (int j = 1; j <= parts; ++j)
                        {
                            int next = Effects.Sample(scene, level, t + dt * j).G;
                            True(Math.Abs(next - previous) <= bound);
                            previous = next;
                        }
                    }
                }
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
