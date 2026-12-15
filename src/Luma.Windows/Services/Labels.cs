using Luma.Core.Hardware;

namespace Luma.Windows.Services;

internal static class Labels
{
    public static string EffectName(Effect effect) => effect switch
    {
        Effect.Breathe => "呼吸",
        Effect.Fade => "渐变",
        Effect.Spectrum => "光谱",
        _ => "常亮"
    };

    public static string Days(int days)
    {
        if (days == ScheduleRule.Daily) return "每天";
        if (days == ScheduleRule.Weekdays) return "工作日";
        if (days == ScheduleRule.Weekend) return "周末";
        return "周" + string.Join("、", Enumerable.Range(0, 7)
            .Where(i => (days & (1 << i)) != 0).Select(i => "一二三四五六日"[i]));
    }

    public static string StateLine(Session session)
    {
        var intent = Activity(session);
        if (intent != null)
            return session.Report.State == ConnectionState.Ready ? intent : "预览  ·  " + intent;
        return Connection(session.Report);
    }

    internal static string Connection(DeviceReport report) => report.State switch
    {
        ConnectionState.Ready => "实时同步",
        ConnectionState.Searching => "正在连接设备…",
        ConnectionState.Unavailable => "未连接设备  ·  仅预览",
        ConnectionState.Paused => report.Message.Split('。', 2)[0] + "  ·  仅预览",
        _ => "仅预览"
    };

    private static string? Activity(Session session) => session.State.Reason switch
    {
        Reason.Locked => "已锁屏，解锁后恢复",
        Reason.Idle when session.State.Level == 0 => "空闲熄灯，活动后恢复",
        Reason.Idle => $"空闲调暗至 {session.State.Level}%",
        Reason.PoweredOff => "灯光已关闭",
        Reason.ScheduledOff => $"定时关灯 · 至 {session.NextChange:HH:mm}",
        Reason.Schedule => $"按计划 · {session.State.Rule?.Name}",
        Reason.ManualOverride => $"手动调整 · {session.Settings.OverrideUntil:HH:mm} 恢复计划",
        _ when session.Settings.SleepAt.HasValue => $"{session.Settings.SleepAt.Value.LocalDateTime:HH:mm} 关灯",
        _ when session.State.Level == 0 => "亮度为零",
        _ => null
    };
}
