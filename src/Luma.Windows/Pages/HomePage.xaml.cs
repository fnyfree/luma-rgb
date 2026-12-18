using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Shapes;
using Luma.Core.Hardware;
using Luma.Windows.Services;

namespace Luma.Windows.Pages;

public partial class HomePage : UserControl, IPage
{
    private readonly MainWindow _window;
    private Session Model => _window.Session;
    private Scene Scene => Model.State.Scene;
    private readonly List<RadioButton> _effects = [];
    private readonly List<(Border Ring, Rgb Color)> _swatches = [];
    private bool _secondary;
    private bool _loading = true;
    private Rgb Editing => _secondary ? Scene.Secondary : Scene.Color;
    private bool _discardEdit;

    internal HomePage(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        foreach (var effect in Enum.GetValues<Effect>())
        {
            var stack = new StackPanel();
            stack.Children.Add(new Glyph { Kind = effect.ToString(), Width = 25, Height = 25 });
            stack.Children.Add(new TextBlock
            {
                Text = Labels.EffectName(effect), FontSize = 13, Margin = new(0, 7, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var button = new RadioButton
            {
                Style = (Style)FindResource("Choice"), Content = stack, GroupName = "Effect",
                ToolTip = effect switch
                {
                    Core.Effect.Breathe => "在明暗之间柔和呼吸",
                    Core.Effect.Fade => "让主色与副色来回渐变",
                    Core.Effect.Spectrum => "从当前色相开始循环彩虹色",
                    _ => "保持固定颜色"
                }
            };
            AutomationProperties.SetName(button, Labels.EffectName(effect));
            button.Checked += (_, _) =>
            {
                if (_loading) return;
                _secondary = false;
                Edit(Scene with { Effect = effect });
            };
            _effects.Add(button);
            Choices.Children.Add(button);
        }

        foreach (var hex in new[] { "FF686E", "FF9B57", "FFDA73", "6DDF99", "50DEDA", "56B7FF", "758BFF", "B78BFF", "FF89CA", "FFFFFF" })
        {
            var color = Rgb.Parse(hex);
            var ring = new Border
            {
                Width = 30, Height = 30, CornerRadius = new(15), BorderThickness = new(1.6),
                Child = new Ellipse { Width = 21, Height = 21, Fill = color.Brush(), Stroke = Rgb.Black.Brush(26), StrokeThickness = 1 }
            };
            var button = new Button
            {
                Style = (Style)FindResource("Quiet"), Padding = default, ToolTip = color.ToString(), Content = ring,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetName(button, "颜色 " + color);
            button.Click += (_, _) => SetColor(color);
            _swatches.Add((ring, color));
            Swatches.Children.Add(button);
        }
        Wheel.Changed += SetColor;
        Loaded += (_, _) => { Layout(); Refresh(); };
        _loading = false;
    }

    internal void Layout()
    {
        if (!IsInitialized) return;
        var height = _window.WindowArea.ActualHeight > 0 ? _window.WindowArea.ActualHeight : _window.Height;
        var width = _window.WindowArea.ActualWidth > 0 ? _window.WindowArea.ActualWidth : _window.Width;
        var dense = height < 670;
        var gap = dense ? 12 : 17;
        var available = height - 49 - gap - _window.PageHost.Margin.Bottom;
        PageHeader.Height = dense ? 63 : 80;
        ControlsArea.Margin = new(0, gap, 0, 0);
        Banner.Height = Math.Clamp((height - 130) * .332, 139,
            Math.Max(139, Math.Min(available - PageHeader.Height - 309, Math.Min(282, width * .22))));
        ControlsArea.Height = Math.Clamp(available - Banner.Height - PageHeader.Height, 308, 455);
        var inset = width < 980 ? 14 : 22;
        ColorCard.Padding = EffectCard.Padding = new(inset, dense ? 12 : 17, inset, dense ? 13 : 18);
    }

    private void Edit(Scene edited)
    {
        var match = Model.Settings.Presets.FirstOrDefault(p => p.Scene.SameLighting(edited));
        Model.Edit(edited with { Name = match?.Scene.Name ?? "自定义" });
    }

    private void SetColor(Rgb color) =>
        Edit(_secondary ? Scene with { Secondary = color } : Scene with { Color = color });

    public void Refresh()
    {
        _loading = true;
        try
        {
            Layout();
            var scene = Scene;
            if (scene.Effect != Core.Effect.Fade) _secondary = false;
            Power.IsChecked = Model.IsSwitchedOn;
            PowerLabel.Text = Model.State.Reason switch
            {
                Reason.Idle => Model.State.IsLit ? "空闲调暗" : "空闲熄灯",
                Reason.Locked => "锁屏熄灯",
                Reason.ScheduledOff => "定时关灯",
                _ => Model.IsSwitchedOn ? "已开启" : "已关闭"
            };
            Title.Text = scene.Name;
            ColorCode.Text = scene.Color.ToString();
            ColorChip.Background = scene.Color.Brush();
            OutputLevel.Text = $"{Model.State.Level}%";
            EffectName.Text = Labels.EffectName(scene.Effect);
            Resume.Visibility = Model.Settings.OverrideUntil != null ? Visibility.Visible : Visibility.Collapsed;
            RefreshLabel();
            ShowFrame(Model.PreviewColor);
            PrimaryColor.Visibility = SecondColor.Visibility = scene.Effect == Core.Effect.Fade ? Visibility.Visible : Visibility.Collapsed;
            PrimaryColor.Background = _secondary ? Brushes.Transparent : Theme.Get("Highlight");
            SecondColor.Background = _secondary ? Theme.Get("Highlight") : Brushes.Transparent;
            PrimaryDot.Background = scene.Color.Brush();
            SecondDot.Background = scene.Secondary.Brush();
            Copy.Margin = scene.Effect == Core.Effect.Fade ? new(4, 0, -4, 0) : new(0, 0, -4, 0);
            _effects[(int)scene.Effect].IsChecked = true;
            Wheel.Color = Editing;
            UpdateInputs();
            foreach (var (ring, color) in _swatches)
                ring.BorderBrush = color == Editing ? Theme.Get("Accent") : Brushes.Transparent;
            Brightness.Value = scene.Brightness;
            BrightnessNumber.Text = $"{scene.Brightness}%";
            Speed.Value = scene.Speed;
            Speed.IsEnabled = scene.Effect != Core.Effect.Solid;
            SpeedNumber.Text = Speed.IsEnabled ? $"{scene.Speed}%" : "常亮无需调速";
            SpeedRow.Opacity = Speed.IsEnabled ? 1 : .66;
        }
        finally { _loading = false; }
    }

    internal void RefreshLabel()
    {
        var report = Model.Report;
        LiveDot.Fill = report.State switch
        {
            ConnectionState.Paused or ConnectionState.Unavailable => new Rgb(255, 200, 121).Brush(),
            _ when !Model.State.IsLit => Brushes.LightGray,
            ConnectionState.Ready => new Rgb(133, 240, 189).Brush(),
            _ => new Rgb(154, 210, 255).Brush()
        };
        LiveText.Text = Labels.StateLine(Model);
        ConnectionLink.ToolTip = report.Message + "\n查看设备";
        AutomationProperties.SetName(ConnectionLink, LiveText.Text + "，查看设备");
    }

    internal void ShowFrame(Rgb color) => Preview.Display(color, Model.State, Model.Settings.ReduceMotion);

    private void UpdateInputs(bool force = false)
    {
        var color = Editing;
        void Update(TextBox box, string text) { if (force || !box.IsKeyboardFocused) box.Text = text; }
        Update(Hex, color.ToString());
        Update(Red, color.R.ToString());
        Update(Green, color.G.ToString());
        Update(Blue, color.B.ToString());
    }

    private void SelectInput(object sender, KeyboardFocusChangedEventArgs e) => ((TextBox)sender).SelectAll();

    private void InputKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _discardEdit = true;
            UpdateInputs(true);
            Keyboard.ClearFocus();
            _discardEdit = false;
        }
        else if (e.Key == Key.Enter)
        {
            Commit((TextBox)sender);
            ((TextBox)sender).SelectAll();
        }
        else return;
        e.Handled = true;
    }

    private void CommitInput(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_discardEdit && !_loading) Commit((TextBox)sender);
    }

    private void Commit(TextBox input)
    {
        Rgb color;
        if (input == Hex && Rgb.TryParse(input.Text, out var hex)) color = hex;
        else if (input != Hex && byte.TryParse(Red.Text, out var r) && byte.TryParse(Green.Text, out var g)
            && byte.TryParse(Blue.Text, out var b)) color = new(r, g, b);
        else
        {
            Model.Inform(input == Hex ? "请输入 #RRGGBB 或 #RGB 色值。" : "RGB 分量应为 0 到 255 的整数。");
            UpdateInputs(true);
            return;
        }
        if (Editing != color) SetColor(color);
        UpdateInputs(true);
    }

    private void BrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loading) Edit(Scene with { Brightness = (int)Math.Round(e.NewValue) });
    }

    private void SpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loading) Edit(Scene with { Speed = (int)Math.Round(e.NewValue) });
    }

    private void SelectPrimary(object sender, RoutedEventArgs e) { _secondary = false; Refresh(); }
    private void SelectSecondary(object sender, RoutedEventArgs e) { _secondary = true; Refresh(); }
    private void PowerChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading && Power.IsChecked != Model.IsSwitchedOn) Model.TogglePower();
    }
    private void ResumeClicked(object sender, RoutedEventArgs e) => Model.RestoreSchedule();
    private void ChooseScene(object sender, RoutedEventArgs e) => _window.Go(1);
    private void ViewDevices(object sender, RoutedEventArgs e) => _window.Go(3);
    private void SaveClicked(object sender, RoutedEventArgs e) => SceneActions.Save(_window);
    private void CopyClicked(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Editing.ToString()); Model.Inform($"已复制 {Editing}"); }
        catch (System.Runtime.InteropServices.COMException) { Model.Inform("剪贴板正忙，请稍后重试。"); }
    }
}
