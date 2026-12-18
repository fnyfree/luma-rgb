using Draw = System.Drawing;
using Forms = System.Windows.Forms;

namespace Luma.Windows.Services;

// Load WinForms menu controls and drawing resources only after a context-menu request.
internal sealed class TrayMenu : IDisposable
{
    private readonly Session _session;
    private readonly Action _show, _exit;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Draw.Font _font;

    internal TrayMenu(Session session, Action show, Action exit)
    {
        _session = session;
        _show = show;
        _exit = exit;
        _font = new Draw.Font("Microsoft YaHei UI", 9.5f);
        _menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false, ShowCheckMargin = false, Font = _font, AutoSize = true
        };
    }

    internal void Show(int x, int y)
    {
        if (_menu.Visible) _menu.Close();
        BuildMenu();
        _menu.Show(new Draw.Point(x, y), Forms.ToolStripDropDownDirection.AboveLeft);
    }

    internal void BuildMenu()
    {
        while (_menu.Items.Count > 0) _menu.Items[0].Dispose();
        var dark = Theme.Dark;
        var background = dark ? Draw.Color.FromArgb(40, 45, 54) : Draw.Color.FromArgb(249, 251, 253);
        var foreground = dark ? Draw.Color.WhiteSmoke : Draw.Color.FromArgb(25, 34, 45);
        var renderer = new MenuRenderer(background, dark);
        void Style(Forms.ToolStripDropDown menu)
        {
            menu.BackColor = background;
            menu.ForeColor = foreground;
            menu.Renderer = renderer;
            menu.Padding = new(5, 5, 5, 5);
        }
        Style(_menu);
        Forms.ToolStripMenuItem Item(string title, Action? action = null)
        {
            var item = new Forms.ToolStripMenuItem(title.Replace("&", "&&"))
            {
                Padding = new(12, 6, 12, 6), ForeColor = foreground, BackColor = background
            };
            if (action != null) item.Click += (_, _) => action();
            return item;
        }

        _menu.Items.Add(Item("打开 Luma RGB", _show));
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(Item(_session.IsSwitchedOn ? "关闭灯光" : "开启灯光", _session.TogglePower));
        if (!_session.IsPreviewSession) _menu.Items.Add(Item("重新连接设备", _session.Refresh));
        var brightness = Item($"亮度   {_session.State.Scene.Brightness}%");
        Style(brightness.DropDown);
        foreach (var amount in new[] { 10, 25, 50, 75, 100 })
            brightness.DropDownItems.Add(Item($"{amount}%", () =>
                _session.Edit(_session.State.Scene with { Name = "自定义", Brightness = amount }, true)));
        _menu.Items.Add(brightness);
        var scenes = Item("切换场景");
        Style(scenes.DropDown);
        foreach (var preset in _session.Settings.Presets.Take(12))
            scenes.DropDownItems.Add(Item(preset.Scene.Name, () => _session.Edit(preset.Scene, true)));
        scenes.Enabled = scenes.DropDownItems.Count != 0;
        _menu.Items.Add(scenes);
        if (_session.Settings.OverrideUntil != null)
            _menu.Items.Add(Item("恢复定时计划", _session.RestoreSchedule));
        if (_session.Settings.SleepAt != null)
            _menu.Items.Add(Item("取消倒计时", () => _session.Set(_session.Settings with { SleepAt = null })));
        else
        {
            var timer = Item("倒计时关灯");
            timer.Enabled = _session.Settings.Power;
            Style(timer.DropDown);
            foreach (int minutes in new[] { 15, 30, 60, 90 })
                timer.DropDownItems.Add(Item($"{minutes} 分钟后", () =>
                    _session.Set(_session.Settings with { SleepAt = DateTimeOffset.Now.AddMinutes(minutes) })));
            _menu.Items.Add(timer);
        }
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(Item("退出", () => System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(_exit)));
    }

    public void Dispose()
    {
        _menu.Dispose();
        _font.Dispose();
    }

    private sealed class MenuRenderer(Draw.Color background, bool dark) : Forms.ToolStripProfessionalRenderer
    {
        private Draw.Color Highlight => dark ? Draw.Color.FromArgb(64, 75, 90) : Draw.Color.FromArgb(223, 234, 249);
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e) => e.Graphics.Clear(background);
        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            using var brush = new Draw.SolidBrush(e.Item.Selected ? Highlight : background);
            e.Graphics.FillRectangle(brush, new Draw.Rectangle(Draw.Point.Empty, e.Item.Size));
        }
        protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = dark ? Draw.Color.Gainsboro : Draw.Color.SlateGray;
            base.OnRenderArrow(e);
        }
        protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e) { }
        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip == null) return;
            using var pen = new Draw.Pen(Highlight);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }
        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Draw.Pen(Highlight);
            e.Graphics.DrawLine(pen, 8, 3, e.Item.Width - 8, 3);
        }
    }
}
