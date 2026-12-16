using Luma.Windows.Services;
using Luma.Windows.Hardware;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed class SettingsPage : UserControl, IPage
{
    private readonly MainWindow _window;
    private readonly StackPanel _stack = new();
    private Session Model => _window.Session;
    private Preferences Settings => Model.Settings;

    internal SettingsPage(MainWindow window)
    {
        _window = window;
        Content = _stack;
    }

    private FrameworkElement StartupRow()
    {
        if (Model.IsPackaged)
        {
            var open = Button("打开启动应用", "Open", () =>
            {
                if (Model.IsPreviewSession) return;
                try { Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Model.Inform("请在 Windows 设置 → 应用 → 启动中管理 Luma RGB。");
                }
            });
            open.IsEnabled = !Model.IsPreviewSession;
            return Row("Start", "登录 Windows 时启动", "静默启动到系统托盘", open);
        }
        // A preview session never reads the user's startup configuration: the switch is
        // disabled anyway, and reading it would touch the registry from a pure preview.
        var login = Switch("登录 Windows 时启动", !Model.IsPreviewSession && Startup.Enabled, on =>
        {
            try
            {
                if (!Model.IsPreviewSession) Startup.Enabled = on;
                Model.Inform(Startup.Enabled == on ? on ? "已启用开机自启。" : "已取消开机自启。" : "设置没有生效，请检查启动应用权限。");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Model.Inform("无法修改当前用户的启动项，请检查权限。");
            }
            Refresh();
        });
        login.IsEnabled = !Model.IsPreviewSession;
        login.ToolTip = "启用后请保留程序所在目录。";
        return Row("Start", "登录 Windows 时启动", "静默启动到系统托盘", login);
    }

    public void Refresh()
    {
        _stack.Children.Clear();
        var exit = Button("完全退出", "Power", () => _window.RequestExit?.Invoke(), "Quiet");
        exit.IsEnabled = _window.RequestExit != null;
        _stack.Children.Add(Header("设置", exit));
        var start = new StackPanel();
        start.Children.Add(StartupRow());
        start.Children.Add(Line());
        var keep = Switch("关闭到托盘", Settings.CloseToTray, on => Model.Set(Settings with { CloseToTray = on }));
        keep.IsEnabled = !Model.IsPreviewSession;
        var taskbar = Button("任务栏设置", "Open", () =>
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Model.Inform("请前往 Windows 设置 → 个性化 → 任务栏，展开其他系统托盘图标。");
            }
        }, "Quiet");
        taskbar.IsEnabled = !Model.IsPreviewSession;
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        taskbar.Margin = new(0, 0, 12, 0);
        controls.Children.Add(taskbar);
        controls.Children.Add(keep);
        start.Children.Add(Row("Device", "关闭窗口时保留托盘图标",
            Model.TrayWarning ?? "在右下角 ∧ 中找回图标，也可再次打开 Luma。", controls));
        start.Children.Add(Line());
        start.Children.Add(Row("Power", "完全退出时关灯", null,
            Switch("退出时关灯", Settings.OffOnExit, on => Model.Set(Settings with { OffOnExit = on }))));
        _stack.Children.Add(Card(start));
        _stack.Children.Add(Section("外观"));
        var look = new StackPanel();
        var theme = Combo("主题", ["跟随 Windows", "浅色", "深色"], (int)Settings.Theme, 178);
        theme.SelectionChanged += (_, _) =>
        {
            if (theme.SelectedIndex >= 0) Model.Set(Settings with { Theme = (Appearance)theme.SelectedIndex });
        };
        look.Children.Add(Row("Color", "应用主题", null, theme));
        look.Children.Add(Line());
        look.Children.Add(Row("Moon", "减少预览动画", null,
            Switch("减少预览动画", Settings.ReduceMotion, on => Model.Set(Settings with { ReduceMotion = on }))));
        _stack.Children.Add(Card(look));
        _stack.Children.Add(Section("关于"));
        var data = Button("配置目录", "Folder", () =>
        {
            try
            {
                if (Model.DataFolder == null) return;
                Model.Flush();
                Directory.CreateDirectory(Model.DataFolder);
                Process.Start(new ProcessStartInfo(Model.DataFolder) { UseShellExecute = true });
            }
            catch (Exception) { Model.Inform("暂时无法打开配置目录。"); }
        });
        data.IsEnabled = !Model.IsPreviewSession;
        var version = typeof(App).Assembly.GetName().Version?.ToString(3);
        if (Model.IsPackaged) version += "  ·  商店版";
        else if (OutputFactory.Compact) version += "  ·  精简版";
        var about = new StackPanel();
        about.Children.Add(Row("Info", $"Luma RGB  {version}", null));
        about.Children.Add(Line());
        about.Children.Add(Row("Folder", Model.SaveProblem == null ? "配置位置" : "尚未保存",
            Model.DataFolder ?? "预览模式不保存配置", data));
        if (Model.SaveProblem != null)
        {
            about.Children.Add(Line());
            about.Children.Add(Row("Info", "所有配置位置均写入失败", Model.SaveProblem,
                Button("重试保存", "Refresh", Model.Flush)));
        }
        _stack.Children.Add(Card(about));
        _stack.Children.Add(Text("快捷键    Ctrl+L 灯光开关     Ctrl+S 保存场景     Ctrl+I 导入参数     Ctrl+1–5 切换页面" +
            (Model.HasScreen ? "     Ctrl+6 水冷屏" : ""), "Hint"));
    }
}
