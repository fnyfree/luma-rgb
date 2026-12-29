namespace Luma.Tests;

internal static class Schedules
{
    private static readonly DateTime Monday = new(2026, 12, 14);
    private static readonly Preferences Defaults = new();
    private static readonly Preset Alternate = Defaults.Presets[2];
    private static readonly ScheduleRule Night = new(Guid.NewGuid(), "Night", true, ScheduleRule.Weekdays,
        new TimeOnly(22, 45), new TimeOnly(6, 15), null);
    private static readonly ScheduleRule Work = new(Guid.NewGuid(), "Work", true, ScheduleRule.Weekdays,
        new TimeOnly(9, 0), new TimeOnly(18, 0), Alternate.Id, 36);

    private static LightingState At(Preferences p, DateTime time, int idleSeconds = 0, bool locked = false) =>
        Automation.Evaluate(p, time, TimeSpan.FromSeconds(idleSeconds), locked);

    // Independent oracle. Enumerate the weekly timeline and test the effective
    // winner at every start/end, including yesterday's overnight intervals.
    private static DateTime? ReferenceEdge(Preferences p, DateTime now)
    {
        Guid? Winner(DateTime t) => p.Rules.LastOrDefault(rule => rule.Includes(t))?.Id;
        var initial = Winner(now);
        DateTime? edge = null;
        void Consider(DateTime t)
        {
            if (t > now && (edge == null || t < edge) && Winner(t) != initial) edge = t;
        }
        for (int d = -1; d <= 7; d++)
        {
            var date = now.Date.AddDays(d);
            foreach (var rule in p.Rules)
            {
                if (!rule.Enabled || (rule.Days & ScheduleRule.DayBit(date.DayOfWeek)) == 0) continue;
                Consider(date + rule.Start.ToTimeSpan());
                Consider(date.AddDays(rule.End < rule.Start ? 1 : 0) + rule.End.ToTimeSpan());
            }
        }
        return edge;
    }

    public static void Register(Action<string, Action> test)
    {
        test("Schedule includes start and excludes end", () =>
        {
            True(!Work.Includes(Monday.AddHours(9).AddTicks(-1)));
            True(Work.Includes(Monday.AddHours(9)));
            True(Work.Includes(Monday.AddHours(18).AddTicks(-1)));
            True(!Work.Includes(Monday.AddHours(18)));
            True(!Work.Includes(Monday.AddDays(5).AddHours(10)));
            True(!(Work with { Enabled = false }).Includes(Monday.AddHours(10)));
        });
        test("Midnight, Friday to Saturday and Sunday to Monday", () =>
        {
            True(!Night.Includes(Monday.AddHours(2)));
            True(Night.Includes(Monday.AddHours(23)));
            True(Night.Includes(Monday.AddDays(5).AddHours(6)));
            True(!Night.Includes(Monday.AddDays(5).AddHours(6.25)));
            True((Night with { Days = 64 }).Includes(Monday.AddHours(4)));
            True(!Night.Includes(Monday.AddDays(5).AddHours(23)));
        });
        test("Manual off survives input, lock, new schedules and user edits", () =>
        {
            var p = Defaults with { Rules = [Work] };
            p = Automation.Power(p, false, Monday);
            Equal(Reason.PoweredOff, At(p, Monday.AddHours(10)).Reason);
            Equal(0, At(p, Monday.AddDays(1), 900, true).Level);
            p = Automation.ManualScene(p, Alternate.Scene, Monday.AddHours(12));
            True(!p.Power && !At(p, Monday.AddHours(13)).IsLit);
            p = Automation.Power(p, true, Monday.AddHours(13));
            True(At(p, Monday.AddHours(13)).IsLit);
        });
        test("Workday brightness override does not mutate the preset", () =>
        {
            var p = Defaults with { Rules = [Work] };
            var state = At(p, Monday.AddHours(17));
            Equal(Reason.Schedule, state.Reason);
            Equal(36, state.Level);
            Equal(Alternate.Scene.Color, state.Scene.Color);
            Equal(52, Alternate.Scene.Brightness);
            Equal(Defaults.Current, At(p, Monday.AddHours(18)).Scene);
        });
        test("Idle threshold and automatic activity restore", () =>
        {
            var p = Defaults with { Rules = [Work], IdleMinutes = 10 };
            var now = Monday.AddHours(12);
            Equal(36, At(p, now, 599).Level);
            Equal(0, At(p, now, 600).Level);
            Equal(Reason.Idle, At(p, now, 600).Reason);
            Equal(36, At(p, now, 0).Level);
            Equal(36, At(p with { IdleEnabled = false }, now, 1200).Level);
            Equal(10, At(p with { IdleBrightness = 10 }, now, 1200).Level);
            Equal(36, At(p with { IdleBrightness = 50 }, now, 1200).Level);
            Equal(Reason.Locked, At(p, now, 1000, true).Reason);
            Equal(36, At(p with { LockOff = false }, now, 0, true).Level);
        });
        test("Resume after crossing a schedule boundary uses current policy", () =>
        {
            var p = Defaults with { Rules = [Work, Night], IdleMinutes = 1 };
            Equal(Reason.Idle, At(p, Monday.AddHours(17), 3600).Reason);
            Equal(Defaults.Current, At(p, Monday.AddHours(19)).Scene);
            Equal(Reason.ScheduledOff, At(p, Monday.AddHours(23), 3600).Reason);
            Equal(Reason.ScheduledOff, At(p, Monday.AddHours(23)).Reason);
        });
        test("Scheduled off can be overridden until next transition", () =>
        {
            var p = Defaults with { Rules = [Night] };
            var now = Monday.AddHours(23);
            var on = Automation.Power(p, true, now);
            Equal(Reason.ManualOverride, At(on, now).Reason);
            Equal(Monday.AddDays(1).AddHours(6.25), on.OverrideUntil);
            Equal(Reason.Manual, At(on, Monday.AddDays(1).AddHours(8)).Reason);
            Equal(Reason.ScheduledOff, At(on, Monday.AddDays(1).AddHours(23)).Reason);
        });
        test("Manual dimming pauses a preset, resume returns to rule", () =>
        {
            var p = Defaults with { Rules = [Work] };
            var now = Monday.AddHours(10);
            var changed = Automation.ManualScene(p, p.Current with { Brightness = 17 }, now);
            Equal(17, At(changed, now).Level);
            Equal(Monday.AddHours(18), changed.OverrideUntil);
            Equal(36, At(changed with { OverrideUntil = null }, now).Level);
            Equal(17, At(changed, Monday.AddHours(20)).Level);
            Equal(36, At(changed, Monday.AddDays(1).AddHours(11)).Level);
        });
        test("Overlapping intervals use the last visible rule, ignoring inner edges", () =>
        {
            var longRule = Work with { Id = Guid.NewGuid(), Start = new(8, 0), End = new(21, 0) };
            var p = Defaults with { Rules = [Work, longRule] };
            Equal(longRule.Id, Automation.ActiveRule(p, Monday.AddHours(10))!.Id);
            Equal(Monday.AddHours(21), Automation.NextChange(p, Monday.AddHours(8)));
            var reversed = p with { Rules = [longRule, Work] };
            Equal(Monday.AddHours(9), Automation.NextChange(reversed, Monday.AddHours(8)));
            Equal(Monday.AddHours(18), Automation.NextChange(reversed, Monday.AddHours(9)));
            Equal(Work.Id, Automation.ActiveRule(reversed, Monday.AddHours(11))!.Id);
        });
        test("Following week, midnight exit, disabled plan and empty plan", () =>
        {
            var p = Defaults with { Rules = [Work with { Days = 1 }] };
            Equal(Monday.AddDays(7).AddHours(9), Automation.NextChange(p, Monday.AddHours(20)));
            Equal(null, Automation.NextChange(p with { ScheduleEnabled = false }, Monday));
            Equal(null, Automation.NextChange(Defaults, Monday));
            Equal(Monday.AddHours(6.25), Automation.NextChange(Defaults with { Rules = [Night with { Days = 64 }] }, Monday));
        });
        test("Countdown deadline, cancellation and restart", () =>
        {
            var now = DateTimeOffset.Now;
            var p = Defaults with { SleepAt = now.AddMinutes(15) };
            True(Automation.Expire(p, now).Power);
            var off = Automation.Expire(p, now.AddMinutes(15));
            True(!off.Power && off.SleepAt == null);
            var later = Automation.Expire(p, now.AddDays(1));
            True(!later.Power && later.SleepAt == null);
            True(Automation.Power(p, false, Monday).SleepAt == null);
            var reset = Automation.Expire(p with { OverrideUntil = now.LocalDateTime.AddMinutes(-1) }, now);
            True(reset.OverrideUntil == null);
        });
        test("Turning up a zero level and re-enabling a scheduled scene", () =>
        {
            var p = Defaults with { Current = Defaults.Current with { Brightness = 0 } };
            True(At(Automation.Power(p, true, Monday), Monday).IsLit);
            var rule = Work with { Brightness = 0 };
            p = Defaults with { Rules = [rule] };
            var now = Monday.AddHours(13);
            True(!At(p, now).IsLit);
            True(At(Automation.Power(p, true, now), now).IsLit);
        });
        test("Next boundary matches the full weekly timeline across all masks and overlapping priorities", () =>
        {
            var random = new Random(129872);
            for (int pass = 0; pass < 512; pass++)
            {
                int count = pass < 254 ? 1 : random.Next(2, Preferences.MaxRules + 1);
                var rules = new ScheduleRule[count];
                for (int i = 0; i < count; i++)
                {
                    var seed = (i + pass) % 2 == 0 ? Night : Work;
                    var start = i == 0 ? seed.Start : new TimeOnly(random.Next(24), random.Next(4) * 15);
                    var end = i == 0 ? seed.End : start.AddMinutes(random.Next(1, 96) * 15);
                    rules[i] = seed with { Id = Guid.NewGuid(), Enabled = i == 0 || random.Next(4) != 0,
                        Days = i == 0 ? (pass % 127) + 1 : random.Next(1, 128), Start = start, End = end };
                }
                var p = (Defaults with { Rules = rules }).Validate();
                var date = DateTime.SpecifyKind(Monday.AddDays(pass % 7), (DateTimeKind)(pass % 3));
                var chosen = rules[^1];
                foreach (var t in new[] { date + chosen.Start.ToTimeSpan(), date + chosen.End.ToTimeSpan(),
                    date.AddTicks(random.NextInt64(TimeSpan.TicksPerDay)) })
                foreach (var now in new[] { t.AddTicks(-1), t, t.AddTicks(1) })
                {
                    var edge = Automation.NextChange(p, now);
                    Equal(ReferenceEdge(p, now), edge);
                    True(edge == null || edge > now && edge.Value.Kind == now.Kind);
                }
            }
        });
        test("Scheduling at the DateTime limits does not wrap or invent unreachable dates", () =>
        {
            var p = Defaults with { Rules = [Work] };
            Equal(DateTime.MinValue.AddHours(9), Automation.NextChange(p, DateTime.MinValue));
            Equal(null, Automation.NextChange(p, DateTime.MaxValue));
        });
        test("Every weekday mask agrees with a reference timeline", () =>
        {
            for (int mask = 1; mask <= 127; mask++)
            foreach (var template in new[] { Work, Night })
            {
                var rule = template with { Days = mask };
                var reference = new bool[7 * 1440];
                for (int day = -1; day < 7; day++)
                {
                    if ((mask & (1 << ((day + 7) % 7))) == 0) continue;
                    int from = day * 1440 + rule.Start.Hour * 60 + rule.Start.Minute;
                    int until = day * 1440 + rule.End.Hour * 60 + rule.End.Minute;
                    if (until < from) until += 1440;
                    for (int m = Math.Max(0, from); m < Math.Min(until, reference.Length); m++) reference[m] = true;
                }
                for (int m = 0; m < reference.Length; m++)
                    Equal(reference[m], rule.Includes(Monday.AddMinutes(m)));
            }
        });
    }
}
