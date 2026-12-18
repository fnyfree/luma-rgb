namespace Luma.Core;

public enum Reason { Manual, Schedule, ManualOverride, PoweredOff, ScheduledOff, Idle, Locked }

public readonly record struct LightingState(Scene Scene, int Level, Reason Reason, ScheduleRule? Rule)
{
    public bool IsLit => Level > 0;
    public bool Animated => IsLit && Scene.Effect switch
    {
        Effect.Fade => Scene.Color != Scene.Secondary,
        Effect.Breathe => Scene.Color != Rgb.Black,
        Effect.Spectrum => true,
        _ => false
    };
    public Rgb ColorAt(double seconds) => Effects.Sample(Scene, Level, seconds);
}

public static class Effects
{
    private static double Period(Scene scene) => 16 * Math.Pow(.1, (scene.Speed - 1) / 99d);
    private const double BreathSlope = .92 * 8 / 3;
    private static double Peak(Scene scene, int level) =>
        Math.Max(scene.Color.R, Math.Max(scene.Color.G, scene.Color.B)) * level / 100d;

    // A half cycle eases in and out over the outer quarters. The matched
    // tangents keep velocity continuous, while the linear middle caps the
    // largest brightness step on a slow strip. Same period, endpoints and mean.
    private static double Ramp(double phase) => 1 - Math.Abs(2 * Math.Abs(phase) - 1);
    private static double Envelope(double phase)
    {
        double x = Ramp(phase);
        double brightness = x switch
        {
            < .25 => 8d / 3 * x * x,
            > .75 => 1 - 8d / 3 * (1 - x) * (1 - x),
            _ => (x - .125) * (4d / 3)
        };
        return .08 + .92 * brightness;
    }

    // Whole-light luminance changes expose steps much more than hue shifts.
    // Windows can round a 50 ms one-shot up to ~62 ms. Sample fast ramps
    // more often without asking Windows to change the global timer resolution.
    public static TimeSpan Interval(Scene scene, int level)
    {
        var first = scene.Color;
        var last = scene.Secondary;
        if (scene.Effect == Effect.Breathe)
        {
            double slope = Peak(scene, level) * BreathSlope / Period(scene);
            return TimeSpan.FromMilliseconds(slope switch
            {
                < 18 => 45, < 95 => 30, _ => 20
            });
        }
        var delta = scene.Effect switch
        {
            Effect.Fade => Math.Max(Math.Abs(first.R - last.R),
                Math.Max(Math.Abs(first.G - last.G), Math.Abs(first.B - last.B))) * Math.PI,
            Effect.Spectrum => 6 * 255 * .8,
            _ => 0
        };
        var rate = Math.Clamp(Math.Ceiling(delta * level / 200 / Period(scene)), 8, 20);
        return TimeSpan.FromMilliseconds(Math.Floor(1000 / rate));
    }

    // Sample the ramp in one- to two-level steps, doubling or tripling
    // the delay around the turns. Keep at least 48 samples per period
    // unless the transport or the existing animation rate caps it.
    public static (TimeSpan Fast, TimeSpan Slow) BreathRange(Scene scene, int level, TimeSpan minimum) =>
        (BreathDelay(scene, level, Period(scene) / 4, minimum), BreathDelay(scene, level, 0, minimum));

    public static TimeSpan BreathDelay(Scene scene, int level, double seconds, TimeSpan minimum)
    {
        if (scene.Effect != Effect.Breathe || minimum.TotalMilliseconds >= 100 ||
            minimum <= TimeSpan.Zero || level <= 0) return minimum;
        double peak = Peak(scene, level), period = Period(scene);
        double x = Ramp(seconds / period % 1);
        double slope = peak * BreathSlope / period;
        double limit = Math.Min(125, period * 1000 / 48);
        double step = Math.Clamp(slope / 22, 1, Math.Clamp(peak / 56.5, 1, 1.83));
        double change = Math.Min(x, 1 - x) * 4;
        double stride = Math.Max(minimum.TotalMilliseconds, step * 1000 / Math.Max(1, slope));
        double delay = Math.Min(limit, stride * (change >= .72 ? 1 : change >= .28 ? 2 : 3));
        return TimeSpan.FromMilliseconds(Math.Max(minimum.TotalMilliseconds, delay));
    }

    // Fit a whole number of fast samples into each slow transport window.
    // Otherwise a 38 ms tick just missing a 76 ms gate can cost another 38 ms.
    public static int BreathSlices(Scene scene, int level, double seconds, TimeSpan minimum, int windowMs)
    {
        if (windowMs <= 0 || minimum <= TimeSpan.Zero || scene.Effect != Effect.Breathe) return 1;
        double period = Period(scene);
        double start = Envelope(seconds / period % 1);
        double end = Envelope((seconds + windowMs / 1000d) / period % 1);
        double peak = Peak(scene, level);
        double distance = peak * Math.Abs(end - start);
        int capacity = Math.Max(1, (int)(windowMs / minimum.TotalMilliseconds));
        // Slow down near each turn. Use whole subdivisions of the board's
        // interval so a fast sample never shifts the next board boundary.
        // Aim for one level on a gentle ramp. A fixed two-level threshold
        // made a small change in USB latency alternate between 11 and 22 Hz.
        double slope = peak * BreathSlope / period;
        double maxStep = slope * windowMs / (1000 * capacity);
        // Keep the fine subdivisions through the darker half. On the bright
        // half two levels can cost an entire extra SMBus transaction per LED.
        // Save that write only when the smaller endpoint is already >= 56
        // (two levels are then <= 1/28 of the output). Never skip a larger jump.
        double low = Math.Min(start, end);
        double target = low >= .54 && low * peak >= 56 ? 2 : Math.Clamp(slope / 22, 1.05, 2);
        double step = Math.Clamp(maxStep, target, 3);
        int slices = (int)Math.Ceiling(distance / step);
        // Above a 30 Hz target, add more samples only if the average change
        // would exceed four channel levels. A steep ramp can use every slot.
        int baseline = (int)Math.Ceiling(windowMs * 30d / 1000);
        if (slices > baseline)
            slices = Math.Min(slices, Math.Max(baseline, (int)Math.Ceiling(distance / 4)));
        return Math.Clamp(slices, Math.Min(capacity, (windowMs + 124) / 125), capacity);
    }

    // All outputs use the same monotonic clock. Changing system time only affects the scheduler.
    public static Rgb Sample(Scene scene, int level, double seconds)
    {
        if (level <= 0) return Rgb.Black;
        var brightness = level / 100d;
        if (scene.Effect == Effect.Solid) return scene.Color.Scale(brightness);
        var period = Period(scene);
        var phase = (seconds / period) % 1;
        return scene.Effect switch
        {
            Effect.Breathe => scene.Color.Scale(brightness * Envelope(phase)),
            Effect.Fade => scene.Color.Mix(scene.Secondary, .5 - .5 * Math.Cos(phase * Math.Tau)).Scale(brightness),
            Effect.Spectrum => Rgb.FromHsv(scene.Color.ToHsv().Hue + phase * 360, .8, brightness),
            _ => scene.Color.Scale(brightness)
        };
    }
}

public static class Automation
{
    public static ScheduleRule? ActiveRule(Preferences settings, DateTime now) =>
        settings.ScheduleEnabled ? settings.Rules.LastOrDefault(rule => rule.Includes(now)) : null;

    public static LightingState Evaluate(Preferences settings, DateTime localNow, TimeSpan idle, bool locked)
    {
        var rule = ActiveRule(settings, localNow);
        var held = rule != null && settings.OverrideUntil > localNow;
        var preset = held || rule?.PresetId is not Guid id ? null
            : settings.Presets.FirstOrDefault(p => p.Id == id);
        var scene = preset?.Scene ?? settings.Current;
        if (preset != null && rule?.Brightness is int level)
            scene = scene with { Brightness = level };

        if (!settings.Power) return new(scene, 0, Reason.PoweredOff, rule);
        if (locked && settings.LockOff) return new(scene, 0, Reason.Locked, rule);
        if (rule != null && !held && preset == null) return new(scene, 0, Reason.ScheduledOff, rule);
        if (settings.IdleEnabled && idle >= TimeSpan.FromMinutes(settings.IdleMinutes))
            return new(scene, Math.Min(settings.IdleBrightness, scene.Brightness), Reason.Idle, rule);
        var reason = held ? Reason.ManualOverride : rule != null ? Reason.Schedule : Reason.Manual;
        return new(scene, scene.Brightness, reason, rule);
    }

    // Check actual boundary candidates, not every minute of the next week. Skip hidden overlap edges.
    public static DateTime? NextChange(Preferences settings, DateTime now)
    {
        if (!settings.ScheduleEnabled || settings.Rules.Length == 0) return null;
        var events = new SortedSet<DateTime>();
        for (var day = -1; day <= 7; day++)
        {
            var date = now.Date.AddDays(day);
            foreach (var rule in settings.Rules)
            {
                if (!rule.Enabled || (rule.Days & ScheduleRule.DayBit(date.DayOfWeek)) == 0) continue;
                var start = date.Add(rule.Start.ToTimeSpan());
                var end = date.AddDays(rule.End < rule.Start ? 1 : 0).Add(rule.End.ToTimeSpan());
                if (start > now) events.Add(start);
                if (end > now) events.Add(end);
            }
        }
        var before = ActiveRule(settings, now)?.Id;
        foreach (var candidate in events)
            if (ActiveRule(settings, candidate)?.Id != before) return candidate;
        return null;
    }

    public static Preferences ManualScene(Preferences settings, Scene scene, DateTime now, bool turnOn = false)
    {
        return settings with
        {
            Current = scene,
            Power = turnOn || settings.Power,
            OverrideUntil = ActiveRule(settings, now) == null ? null : NextChange(settings, now)
        };
    }

    public static Preferences Power(Preferences settings, bool on, DateTime now)
    {
        if (!on) return settings with { Power = false, SleepAt = null };
        var enabled = settings with { Power = true };
        var state = Evaluate(enabled, now, TimeSpan.Zero, false);
        if (state.IsLit) return enabled;
        var scene = state.Scene.Brightness == 0 ? state.Scene with { Brightness = 75 } : state.Scene;
        return ManualScene(enabled, scene, now);
    }

    public static Preferences Expire(Preferences settings, DateTimeOffset now)
    {
        if (settings.SleepAt <= now) settings = settings with { Power = false, SleepAt = null };
        if (settings.OverrideUntil <= now.LocalDateTime) settings = settings with { OverrideUntil = null };
        return settings;
    }
}
