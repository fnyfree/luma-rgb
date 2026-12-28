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
        Loaded += (_, _) => ReadLogin();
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
        bool ready = !Model.IsPreviewSession && _loaded && !_saving;
        if (_login == LoginMode.DisabledTask)
        {
            var remove = Button("移除已停用任务", "Start", () => ChangeLogin(LoginMode.Off));
            remove.IsEnabled = ready;
            return Row("Start", "登录 Windows 时启动", _loginError ??
                "任务已在 Windows 中停用。移除后可以重新设置。", remove);
        }
        bool enabled = _login != LoginMode.Off;
        var login = Switch("登录 Windows 时启动", enabled, on =>
            ChangeLogin(on ? LoginMode.Normal : LoginMode.Off));
        login.IsEnabled = ready;
        bool automatic = _login is LoginMode.Automatic or LoginMode.LoginOnly;
        bool location = Model.IsPreviewSession || automatic ||
            WindowsLogin.ProtectedLocation(Environment.ProcessPath ?? "", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var permission = Combo("登录启动权限", ["普通权限", "管理员 · 自动"], automatic ? 1 : 0, 164);
        permission.IsEnabled = ready && enabled && location;
        permission.SelectionChanged += (_, _) =>
        {
            if (permission.SelectedIndex >= 0 && permission.IsEnabled)
                ChangeLogin(permission.SelectedIndex == 1 ? LoginMode.Automatic : LoginMode.Normal);
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        permission.Margin = new(0, 0, 14, 0);
        controls.Children.Add(permission);
        controls.Children.Add(login);
        var hint = _loginError ?? (_saving ? "正在更新登录设置…" :
            !location ? "管理员自动启动需安装在受保护的 Program Files 子目录。" : _login switch
        {
            LoginMode.Automatic => "登录或切回本地桌面时自动以管理员身份启动。手动打开可能需要确认。",
            LoginMode.LoginOnly => "登录时自动以管理员身份启动。手动打开可能需要确认。",
            LoginMode.Normal => PawnBus.Elevated ? "选择「管理员 · 自动」后，登录时将以管理员身份启动。" :
                "如需自动控制内存，先点上方「以管理员身份重启」。",
            _ => "开启后可选择登录时的运行权限。"
        });
        return Row("Start", "登录 Windows 时启动", hint, controls);
    }

    private LoginMode _login;
    private bool _loaded, _saving;
    private string? _loginError;

    private void ChangeLogin(LoginMode value)
    {
        if (!_loaded || _saving || Model.IsPackaged || Model.IsPreviewSession || value == _login) return;
        if (value == LoginMode.Automatic || _login is LoginMode.Automatic or LoginMode.LoginOnly or LoginMode.DisabledTask)
        {
            if (!PawnBus.Elevated)
            {
                _loginError = "请先点上方「以管理员身份重启」，再更改自动模式。";
                Refresh();
                return;
            }
            bool upgrade = _login == LoginMode.LoginOnly;
            if (value == LoginMode.Automatic && !Prompt.Ask(_window, upgrade ? "更新登录任务？" : "启用管理员自动启动？",
                (upgrade ? "Windows 将更新当前账户的登录任务。" : "Windows 将创建当前账户的登录任务。") +
                "登录或切回本地桌面时，Luma 会以管理员身份进入托盘，无需逐次确认。\n\n关闭登录启动或改用普通权限时会移除该任务。",
                upgrade ? "更新登录任务" : "启用自动启动"))
            {
                Refresh();
                return;
            }
        }
        ReadLogin(value);
    }

    private async void ReadLogin(LoginMode? change = null)
    {
        if (_saving || Model.IsPackaged || Model.IsPreviewSession ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "Luma.exe", StringComparison.OrdinalIgnoreCase)) return;
        _saving = true;
        Model.UpdatingLogin = change.HasValue;
        _loaded = false;
        _loginError = null;
        try
        {
            Refresh();
            (_login, _loginError) = await Task.Run(() =>
            {
                using var store = new WindowsLogin();
                string? error = null;
                try
                {
                    if (change is { } mode) Startup.Change(store, mode, PawnBus.Elevated);
                }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    error = e is IOException ? e.Message : "修改登录启动失败，请检查权限后重试。";
                }
                return (Startup.Read(store), error);
            });
            _loaded = true;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _loginError = e is IOException ? e.Message : "无法访问 Windows 启动项或任务计划程序。请检查权限后重新打开设置。";
        }
        finally
        {
            Model.UpdatingLogin = false;
            _saving = false;
            if (IsLoaded) Refresh();
        }
    }

    public void Refresh()
    {
        _stack.Children.Clear();
        var exit = Button("完全退出", "Power", () => _window.RequestExit?.Invoke(), "Quiet");
        exit.IsEnabled = _window.RequestExit != null && !Model.UpdatingLogin;
        _stack.Children.Add(Header("设置", exit));
        var start = new StackPanel();
        if (!Model.IsPackaged)
        {
            bool admin = !Model.IsPreviewSession && PawnBus.Elevated;
            start.Children.Add(Row("Lock", "运行权限", Model.IsPreviewSession ? "预览模式" : admin ? "当前以管理员身份运行" :
                "当前为普通权限。直连 ENE 内存需要管理员权限。", admin ? null : _window.AdministratorButton()));
            start.Children.Add(Line());
        }
        start.Children.Add(StartupRow());
        if (_login == LoginMode.LoginOnly)
        {
            start.Children.Add(Line());
            var upgrade = Button("更新登录任务", "Start", () => ChangeLogin(LoginMode.Automatic));
            upgrade.IsEnabled = _loaded && !_saving && !Model.IsPreviewSession;
            start.Children.Add(Row("Start", "切回本地桌面时启动", "更新后，切换用户再返回也能自动恢复控制。", upgrade));
        }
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
