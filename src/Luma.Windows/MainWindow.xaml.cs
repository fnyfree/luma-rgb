using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Threading;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Pages;
using Luma.Windows.Services;

namespace Luma.Windows;

internal interface IPage
{
    void Refresh();
}

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private readonly RadioButton[] _navigation;
    private readonly Dictionary<string, UserControl> _pages = [];
    private bool _allowClose;
    private bool _compact, _requestingAdmin;

    internal Session Session { get; }
    internal Action? RequestExit { get; set; }
    internal event Action? HiddenToTray;
    internal UserControl ActivePage => (UserControl)PageHost.Content;
    internal int SelectedIndex => Array.FindIndex(_navigation, button => button.IsChecked == true);

    internal MainWindow(Session session)
    {
        Session = session;
        InitializeComponent();
        _navigation = [HomeLink, LibraryLink, ScheduleLink, DevicesLink, SettingsLink, ScreenLink];
        ScreenLink.Visibility = session.HasScreen ? Visibility.Visible : Visibility.Collapsed;
        HomeLink.IsChecked = true;
        SourceInitialized += (_, _) => Native.Decorate(this);
        WindowArea.SizeChanged += (_, _) => ResizeLayout();
        StateChanged += (_, _) =>
        {
            var maximized = WindowState == WindowState.Maximized;
            WindowArea.Margin = maximized ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + 4) : default;
            MaxGlyph.Kind = maximized ? "Restore" : "Maximize";
            MaxButton.ToolTip = maximized ? "还原" : "最大化";
            PreviewVisibility();
        };
        IsVisibleChanged += (_, _) => PreviewVisibility();
        Activated += (_, _) => PreviewVisibility();
        Deactivated += (_, _) => PreviewVisibility();
        session.Changed += Refresh;
        session.DevicesChanged += DevicesChanged;
        session.ScreenChanged += ScreenChanged;
        session.Notice += ToastMessage;
        session.AppearanceChanged += ApplyTheme;
        session.Frame += PreviewFrame;
        session.Minute += Minute;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Refresh();
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 32));
        ResizeLayout();
    }

    private void ResizeLayout()
    {
        var compact = (WindowArea.ActualWidth > 0 ? WindowArea.ActualWidth : Width) < 1000;
        if (compact != _compact)
        {
            _compact = compact;
            RailWidth.Width = new(compact ? 151 : 192);
            SetStatus();
        }
        var h = compact ? 19 : 30;
        var bottom = (WindowArea.ActualHeight > 0 ? WindowArea.ActualHeight : Height) < 670 ? 15 : 24;
        PageHost.Margin = new(h, 0, h, bottom);
        if (PageHost.Content is HomePage home) home.Layout();
    }

    private void ApplyTheme()
    {
        Native.Decorate(this);
        Refresh();
    }

    private void PreviewFrame(Rgb color)
    {
        if (PageHost.Content is HomePage home) home.ShowFrame(color);
    }

    private void Minute()
    {
        if (ActivePage is AutomationPage automation) automation.RefreshClock();
        if (ActivePage is HomePage home) home.RefreshLabel();
    }

    private void DevicesChanged()
    {
        SetStatus();
        if (ActivePage is DevicesPage devices) devices.Refresh();
        if (ActivePage is HomePage home) home.RefreshLabel();
    }

    private void SetStatus()
    {
        var report = Session.Report;
        var (title, key) = report.State switch
        {
            ConnectionState.Ready => ($"已连接 {report.Devices.Count} 个灯区", "Positive"),
            ConnectionState.Paused => ("输出已暂停", "Warning"),
            ConnectionState.Unavailable => ("未连接设备", "Warning"),
            ConnectionState.Searching => ("正在连接", "Muted"),
            _ => ("仅预览", "Accent")
        };
        StatusLabel.Text = _compact && report.State == ConnectionState.Ready
            ? $"{report.Devices.Count} 个灯区" : title;
        System.Windows.Automation.AutomationProperties.SetName(StatusButton, title + "，查看设备");
        StatusDot.Fill = Theme.Get(key);
        StatusButton.ToolTip = report.Message;
    }

    private void Refresh()
    {
        SetStatus();
        if (PageHost.Content is IPage p) p.Refresh();
    }

    private void ScreenChanged()
    {
        bool visible = Session.HasScreen || ScreenLink.IsChecked == true;
        if (visible != (ScreenLink.Visibility == Visibility.Visible))
            ScreenLink.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (ActivePage is DevicesPage devices) devices.UpdateScreenStatus();
        if (ActivePage is ScreenPage page) page.RefreshFrame();
    }

    private void PreviewVisibility()
    {
        bool visible = IsVisible && WindowState != WindowState.Minimized;
        if (!visible && PageHost.Content is HomePage home) home.Preview.DropLayers();
        bool active = visible && (IsActive || Session.IsPreviewSession);
        Session.SetPreviewVisible(active && HomeLink.IsChecked == true);
        Session.WatchScreen(active && ScreenLink.IsChecked == true);
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string section }) return;
        if (!_pages.TryGetValue(section, out var page))
        {
            page = section switch
            {
                "Library" => new LibraryPage(this),
                "Clock" => new AutomationPage(this),
                "Device" => new DevicesPage(this),
                "Panel" => new ScreenPage(this),
                "Settings" => new SettingsPage(this),
                _ => new HomePage(this)
            };
            _pages[section] = page;
        }
        PageHost.Content = page;
        Scroller.ScrollToTop();
        PreviewVisibility();
        Refresh();
    }

    internal void Go(int page) => _navigation[page == 5 && !Session.HasScreen ? 3 : page].IsChecked = true;
    internal void PageTop() => Scroller.ScrollToTop();

    internal Button AdministratorButton()
    {
        var button = Elements.Button("以管理员身份重启", "Lock", RestartAsAdministrator);
        button.IsEnabled = !Session.IsPreviewSession && !Session.IsPackaged && !PawnBus.Elevated;
        return button;
    }

    private async void RestartAsAdministrator()
    {
        if (_requestingAdmin || Session.IsPreviewSession || Session.IsPackaged || PawnBus.Elevated) return;
        if (!Session.SaveForHandoff())
        {
            ToastMessage(UpdateGate.Explain(Handoff.Busy));
            return;
        }
        _requestingAdmin = true;
        try
        {
            // The successor checks the tray's save and drain verdict. A cancelled
            // prompt leaves both the current process and the login preference alone.
            var result = await Task.Run(() => UpdateGate.ElevateAsync(LaunchIntent.Switch, UpdateGate.CurrentScope()));
            if (result != Handoff.Ready) ToastMessage(UpdateGate.Explain(result));
        }
        finally { _requestingAdmin = false; }
    }

    internal void ToastMessage(string message)
    {
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    internal void ShowPanel()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Refresh();
    }

    internal void ClosePanel()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            if (Session.Settings.CloseToTray && !Session.IsPreviewSession)
            {
                Session.Flush();
                if (Session.TrayWarning != null)
                    WindowState = WindowState.Minimized;
                else
                {
                    Hide();
                    HiddenToTray?.Invoke();
                }
            }
            else if (RequestExit != null) Dispatcher.BeginInvoke(RequestExit);
            else e.Cancel = false;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _toastTimer.Stop();
        Session.Changed -= Refresh;
        Session.DevicesChanged -= DevicesChanged;
        Session.ScreenChanged -= ScreenChanged;
        Session.WatchScreen(false);
        Session.AppearanceChanged -= ApplyTheme;
        Session.Notice -= ToastMessage;
        Session.Frame -= PreviewFrame;
        Session.Minute -= Minute;
        Session.SetPreviewVisible(false);
        base.OnClosed(e);
    }

    private void OnShortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key >= Key.D1 && e.Key <= Key.D5) Go(e.Key - Key.D1);
        else if (e.Key == Key.D6 && Session.HasScreen) Go(5);
        else if (e.Key == Key.S) SceneActions.Save(this);
        else if (e.Key == Key.I) SceneActions.Import(this);
        else if (e.Key == Key.V && ActivePage is LibraryPage) SceneActions.Paste(this);
        else if (e.Key == Key.L) Session.TogglePower();
        else return;
        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 }
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
        {
            string path = paths[0];
            if (Session.HasScreen && ScreenPage.IsMedia(path))
            {
                Go(5);
                _ = Session.ImportScreenAsync(path);
            }
            else SceneActions.Import(this, path);
        }
        e.Handled = true;
    }

    private void StatusClicked(object sender, RoutedEventArgs e) => Go(3);
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
