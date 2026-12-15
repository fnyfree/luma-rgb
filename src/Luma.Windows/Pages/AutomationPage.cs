using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Luma.Windows.Services;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed class AutomationPage : UserControl, IPage
{
    private readonly MainWindow _window;
    private readonly StackPanel _stack = new();
    private readonly TextBlock _next = Text("", "Hint", new(0, 0, 0, 10));
    private readonly TextBlock _countdown = Text("", "Hint", new(0, 4, 0, 0));
    private Preferences Settings => _window.Session.Settings;

    internal AutomationPage(MainWindow window)
    {
        _window = window;
        Content = _stack;
    }

    private void Change(Preferences next) => _window.Session.Set(next);
    private void Rules(ScheduleRule[] rules) => Change(Settings with { Rules = rules, OverrideUntil = null });

    public void RefreshClock()
    {
        var next = _window.Session.NextChange;
        _next.Visibility = Settings.Rules.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _next.Text = !Settings.ScheduleEnabled ? "定时计划已暂停" :
            next.HasValue ? $"下次切换  {next:MM 月 dd 日  HH:mm}" : "没有启用的时段";
        _next.ToolTip = Settings.Rules.Length > 1 ? "时段重叠时，下方的规则优先。" : null;
        if (Settings.SleepAt is { } until)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.Now).TotalMinutes));
            _countdown.Text = $"{until.LocalDateTime:HH:mm} 关灯  ·  剩余 {minutes} 分钟";
        }
    }

    public void Refresh()
    {
        _stack.Children.Clear();
        // Reusable clock text is disconnected before its parent container is replaced.
        if (_countdown.Parent is Panel previous) previous.Children.Remove(_countdown);
        var master = Switch("启用定时计划", Settings.ScheduleEnabled, value =>
            Change(Settings with { ScheduleEnabled = value, OverrideUntil = null }));
        master.ToolTip = "手动关灯后，定时计划不会重新开灯。";
        _stack.Children.Add(Header("自动化", Button("添加时段", "Plus", () => EditRule(null), "Primary")));
        var activity = new StackPanel();
        var idleCheck = Switch("空闲时调整灯光", Settings.IdleEnabled, value => Change(Settings with { IdleEnabled = value }));
        activity.Children.Add(Row("Keyboard", "空闲时调整灯光", "恢复活动时还原灯效", idleCheck));
        if (Settings.IdleEnabled)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(38, 14, 0, 0) };
            int[] delays = [1, 2, 3, 5, 10, 15, 20, 30, 45, 60, 90, 120, 180, 240];
            int[] levels = [0, 5, 10, 15, 20, 25, 30, 40, 50];
            var idle = Options("空闲时间", delays, Settings.IdleMinutes, n => $"{n} 分钟",
                n => Change(Settings with { IdleMinutes = n }), 123);
            var level = Options("空闲亮度", levels, Settings.IdleBrightness, n => n == 0 ? "关闭灯光" : $"调暗至 {n}%",
                n => Change(Settings with { IdleBrightness = n }), 145);
            row.Children.Add(Text("空闲", null, new(0, 0, 11, 0)));
            row.Children.Add(idle);
            row.Children.Add(Text("后", null, new(12, 0, 12, 0)));
            row.Children.Add(level);
            activity.Children.Add(row);
        }
        activity.Children.Add(Line());
        activity.Children.Add(Row("Lock", "锁屏时熄灯", "解锁时恢复",
            Switch("锁屏时熄灯", Settings.LockOff, on => Change(Settings with { LockOff = on }))));
        _stack.Children.Add(Card(activity));
        _stack.Children.Add(Countdown());

        var heading = new DockPanel { Margin = new(0, 9, 0, 4) };
        DockPanel.SetDock(master, Dock.Right);
        heading.Children.Add(master);
        heading.Children.Add(Text("定时计划", "Heading"));
        _stack.Children.Add(heading);
        _stack.Children.Add(_next);
        RefreshClock();
        if (Settings.Rules.Length == 0)
            _stack.Children.Add(Card(Row("Clock", "还没有定时计划", null,
                Button("添加时段", "Plus", () => EditRule(null)))));
        else
            foreach (var rule in Settings.Rules) _stack.Children.Add(RuleCard(rule));
    }

    private Border Countdown()
    {
        if (Settings.SleepAt != null)
        {
            var details = new StackPanel();
            details.Children.Add(Row("Moon", "倒计时关灯", null,
                Button("取消倒计时", "", () => Change(Settings with { SleepAt = null }))));
            _countdown.Margin = new(38, 0, 0, 0);
            details.Children.Add(_countdown);
            return Card(details);
        }
        int[] minutes = [5, 10, 15, 20, 30, 45, 60, 90, 120, 180];
        var picker = Combo("倒计时时长", minutes.Select(n => $"{n} 分钟"), 4, 112);
        var start = Button("开始", "Start", () =>
        {
            var n = minutes[picker.SelectedIndex];
            Change(Settings with { SleepAt = DateTimeOffset.Now.AddMinutes(n) });
            _window.ToastMessage($"将在 {n} 分钟后关闭灯光。");
        });
        start.Margin = new(9, 0, 0, 0);
        start.IsEnabled = Settings.Power;
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(picker);
        panel.Children.Add(start);
        return Card(Row("Moon", "倒计时关灯", Settings.Power ? "关灯后需手动开启" : "请先打开灯光总开关", panel));
    }

    private static ComboBox Options(string name, int[] numbers, int current, Func<int, string> format, Action<int> commit, int width)
    {
        var all = numbers.Append(current).Distinct().Order().ToArray();
        var combo = Combo(name, all.Select(format), Array.IndexOf(all, current), width);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) commit(all[combo.SelectedIndex]); };
        return combo;
    }

    private Border RuleCard(ScheduleRule rule)
    {
        var preset = Settings.Presets.FirstOrDefault(p => p.Id == rule.PresetId);
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        var toggle = Switch(rule.Name, rule.Enabled, enabled =>
            Rules(Settings.Rules.Select(r => r.Id == rule.Id ? r with { Enabled = enabled } : r).ToArray()));
        toggle.Margin = new(0, 0, 12, 0);
        controls.Children.Add(toggle);
        controls.Children.Add(IconButton($"编辑时段「{rule.Name}」", "Edit", () => EditRule(rule)));
        controls.Children.Add(IconButton($"删除时段「{rule.Name}」", "Remove", () =>
        {
            if (Prompt.Ask(_window, "删除时段", $"要删除「{rule.Name}」吗？", "删除"))
                Rules(Settings.Rules.Where(r => r.Id != rule.Id).ToArray());
        }));
        var time = rule.Start.ToString("HH:mm") + " – " + (rule.Start > rule.End ? "次日 " : "") + rule.End.ToString("HH:mm");
        var target = preset == null ? "关灯" : $"{preset.Scene.Name}  {rule.Brightness ?? preset.Scene.Brightness}%";
        var active = _window.Session.State.Rule?.Id == rule.Id && _window.Session.State.Reason is Reason.Schedule or Reason.ScheduledOff;
        return Card(Row(preset == null ? "Moon" : "Clock", $"{time}     {rule.Name}",
            $"{Labels.Days(rule.Days)}  ·  {target}" + (active ? "  ·  生效中" : ""), controls));
    }

    private void EditRule(ScheduleRule? previous)
    {
        if (previous == null && Settings.Rules.Length >= Preferences.MaxRules)
        {
            _window.ToastMessage($"最多支持 {Preferences.MaxRules} 个时段。");
            return;
        }
        var entry = previous ?? new ScheduleRule(Guid.NewGuid(), "夜间休息", true,
            ScheduleRule.Daily, new(23, 0), new(7, 0), null);
        var prompt = new Prompt(_window, previous == null ? "添加时段" : "编辑时段", "保存", 478);
        var body = prompt.Body;
        var name = Input("时段名称", entry.Name);
        AddField(body, "时段名称", name);
        prompt.InitialFocus = name;
        var times = new UniformGrid { Rows = 1, Margin = new(-5, 0, -5, 0) };
        var start = Input("开始时间", entry.Start.ToString("HH:mm", CultureInfo.InvariantCulture), 5);
        var end = Input("结束时间", entry.End.ToString("HH:mm", CultureInfo.InvariantCulture), 5);
        foreach (var (input, text) in new[] { (start, "开始  (24 小时制)"), (end, "结束  (可跨午夜)") })
        {
            var column = new StackPanel { Margin = new(5, 0, 5, 0) };
            AddField(column, text, input);
            times.Children.Add(column);
        }
        body.Children.Add(times);
        var days = new UniformGrid { Rows = 1, Margin = new(-3, 0, -3, 0) };
        var choices = new List<ToggleButton>();
        for (int i = 0; i < 7; i++)
        {
            var day = "一二三四五六日"[i].ToString();
            var button = new ToggleButton
            {
                Style = Elements.Style("Choice"), Content = day, IsChecked = (entry.Days & (1 << i)) != 0
            };
            AutomationProperties.SetName(button, "星期" + day);
            choices.Add(button);
            days.Children.Add(button);
        }
        AddField(body, "重复日期（按开始日）", days);
        var targets = Settings.Presets;
        var scenes = Combo("执行操作", new[] { "关闭灯光" }.Concat(targets.Select(p => p.Scene.Name)),
            Array.FindIndex(targets, p => p.Id == entry.PresetId) + 1);
        AddField(body, "执行操作", scenes);
        var levels = new StackPanel { Margin = new(0, 13, 0, 0) };
        var slider = new Slider { Minimum = 1, Maximum = 100, Value = entry.Brightness ?? 60 };
        AutomationProperties.SetName(slider, "时段亮度");
        var useLevel = Switch("单独设置亮度", entry.Brightness != null, _ => { });
        var valueLabel = Text("", "Hint");
        var adjust = Row("Sun", "单独设置亮度", null, useLevel);
        levels.Children.Add(adjust);
        levels.Children.Add(valueLabel);
        levels.Children.Add(slider);
        body.Children.Add(levels);
        void Sync()
        {
            levels.Visibility = scenes.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
            var custom = useLevel.IsChecked == true;
            valueLabel.Text = custom ? $"{slider.Value:F0}%" : "跟随场景亮度";
            slider.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        }
        scenes.SelectionChanged += (_, _) => Sync();
        useLevel.Checked += (_, _) => Sync();
        useLevel.Unchecked += (_, _) => Sync();
        slider.ValueChanged += (_, _) => Sync();
        Sync();

        ScheduleRule? result = null;
        prompt.Validate = () =>
        {
            if (!Scene.ValidName(name.Text.Trim())) return "请输入时段名称。";
            if (!ParseTime(start.Text, out var from) || !ParseTime(end.Text, out var to))
                return "使用 24 小时制输入时间，例如 08:30。";
            if (from == to) return "开始时间和结束时间不能相同。";
            var mask = 0;
            for (int i = 0; i < choices.Count; i++)
                if (choices[i].IsChecked == true) mask |= 1 << i;
            if (mask == 0) return "请至少选择一天。";
            var index = scenes.SelectedIndex;
            result = entry with
            {
                Name = name.Text.Trim(), Days = mask, Start = from, End = to,
                PresetId = index > 0 ? targets[index - 1].Id : null,
                Brightness = index > 0 && useLevel.IsChecked == true ? (int)slider.Value : null
            };
            return null;
        };
        if (prompt.ShowDialog() != true || result == null) return;
        Rules(previous == null ? [.. Settings.Rules, result] :
            Settings.Rules.Select(r => r.Id == entry.Id ? result : r).ToArray());
        _window.ToastMessage(!Settings.ScheduleEnabled ? "时段已保存。启用定时计划后生效。" : "时段已保存。");
    }

    internal static bool ParseTime(string value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "H:mm", "HHmm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out time);
}
