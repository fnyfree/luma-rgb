using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using Microsoft.Win32;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed class ScreenPage : UserControl, IPage
{
    private static readonly int[] Seconds = [1, 2, 3, 5, 10];
    private static readonly int[] Speeds = [50, 75, 100, 125, 150, 200];
    private readonly MainWindow _window;
    private readonly StackPanel _stack = new();
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
    private readonly TextBlock _status = Text("", "Hint", new(0, 3, 0, 0));
    private readonly TextBlock _source = Text("", "Hint", new(2, 2, 2, 0));
    private readonly TextBlock _transfer = Text("", "Hint");
    private readonly TextBlock _time = Text("", "Hint");
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true };
    private Button? _pick, _cancel, _play;
    private ScreenPreview? _painted;
    private byte[]? _buffer;
    private bool _painting, _editing;
    private Session Model => _window.Session;
    private ScreenSettings Options => Model.Settings.Screen;

    internal ScreenPage(MainWindow window)
    {
        _window = window;
        Content = _stack;
        AutomationProperties.SetName(_seek, "播放进度");
        AutomationProperties.SetName(_preview, "水冷屏预览");
        _seek.ValueChanged += (_, _) =>
        {
            if (!_painting && Model.Screen.Clip != null) Model.SeekClip((int)_seek.Value);
        };
    }

    internal static bool IsMedia(string path) => ScreenClip.IsGif(path) || ScreenClip.IsVideo(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp";

    private async void Browse(ScreenFace? kind = null)
    {
        if (Model.IsPreviewSession || Model.ImportProgress != null) return;
        const string images = "*.png;*.jpg;*.jpeg;*.bmp";
        const string motion = "*.gif;*.mp4;*.m4v;*.mov;*.avi;*.wmv;*.mkv;*.webm";
        var dialog = new OpenFileDialog
        {
            CheckFileExists = true, Multiselect = false, Title = "选择水冷屏画面",
            Filter = kind == ScreenFace.Picture ? $"图片|{images}" : kind == ScreenFace.Motion ?
                $"视频和 GIF|{motion}" : $"所有画面|{images};{motion}|图片|{images}|视频和 GIF|{motion}"
        };
        if (dialog.ShowDialog(_window) == true) await Model.ImportScreenAsync(dialog.FileName);
        if (IsLoaded) Refresh();
    }

    private void Edit(ScreenSettings next) => Model.Set(Model.Settings with { Screen = next });

    private static Border Separator(bool compact)
    {
        var line = Line();
        if (compact) line.Margin = new(0, 6, 0, 6);
        return line;
    }

    public void Refresh()
    {
        if (_editing) return;
        _stack.Children.Clear();
        var check = Button("重新连接", "Refresh", Model.ReconnectScreen, "Quiet");
        check.IsEnabled = !Model.IsPreviewSession;
        _pick = Button("导入画面", "Folder", () => Browse(), "Primary");
        _pick.ToolTip = "可拖入图片、GIF 或视频";
        _stack.Children.Add(Header("水冷屏", check, _pick));
        var enabled = Switch("开启水冷屏", Options.Enabled, value => Edit(Options with { Enabled = value }));
        enabled.IsEnabled = !Model.IsPreviewSession && Model.Settings.Output != OutputKind.Preview;
        var title = new DockPanel();
        var panel = new Glyph { Kind = "Panel", Foreground = Theme.Get("Subtle"), Width = 23, Height = 23,
            Margin = new(1, 0, 16, 0) };
        DockPanel.SetDock(panel, Dock.Left);
        title.Children.Add(panel);
        DockPanel.SetDock(enabled, Dock.Right);
        enabled.Margin = new(12, 0, 0, 0);
        enabled.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(enabled);
        var description = new StackPanel();
        description.Children.Add(Text("利民水冷屏  ·  TRCC"));
        MoveTo(_status, description);
        title.Children.Add(description);
        bool media = Options.Face is ScreenFace.Picture or ScreenFace.Motion;
        _stack.Children.Add(Card(title, new(18, 12, 18, 12)));

        var center = new Grid();
        center.ColumnDefinitions.Add(new ColumnDefinition { Width = new(46, GridUnitType.Star), MaxWidth = 348 });
        center.ColumnDefinitions.Add(new ColumnDefinition { Width = new(54, GridUnitType.Star) });
        if (_preview.Parent is Border previous) previous.Child = null;
        var vertical = Options.Angle is 90 or 270;
        var frame = new Border
        {
            Child = _preview, Background = Brushes.Black, CornerRadius = new(10), Padding = new(7),
            BorderThickness = new(1), BorderBrush = Theme.Get("Border"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Width = vertical ? 184 : 336, Height = vertical ? 240 : 256
        };
        center.Children.Add(new Viewbox
        {
            Child = frame, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            MaxHeight = 256
        });

        var controls = new StackPanel { Margin = new(22, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(controls, 1);
        center.Children.Add(controls);
        var modes = Combo("显示内容", ["监控面板", "简约时钟", "自定义图片", "视频和 GIF"], (int)Options.Face, 154);
        modes.SelectionChanged += (_, _) =>
        {
            if (modes.SelectedIndex < 0) return;
            var face = (ScreenFace)modes.SelectedIndex;
            if (face == ScreenFace.Picture && Options.ImageHash == null ||
                face == ScreenFace.Motion && Options.ClipHash == null)
            {
                if (!Model.IsPreviewSession) Browse(face);
                else { Model.Inform("预览会话无法导入文件。"); Refresh(); }
            }
            else Edit(Options with { Face = face });
        };
        controls.Children.Add(Row("", "显示内容", null, modes));
        controls.Children.Add(Separator(media && Options.Overlay));
        var rotate = Combo("屏幕方向", ["0°", "90°", "180°", "270°"], Options.Angle / 90, 118);
        rotate.SelectionChanged += (_, _) =>
        {
            if (rotate.SelectedIndex >= 0) Edit(Options with { Angle = rotate.SelectedIndex * 90 });
        };
        controls.Children.Add(Row("", "屏幕方向", null, rotate));
        if (Options.Face == ScreenFace.Monitor || Options.Overlay && Options.Face != ScreenFace.Clock)
        {
            controls.Children.Add(Separator(media));
            var speed = Combo("数据刷新", Seconds.Select(n => $"每 {n} 秒"), Array.IndexOf(Seconds, Options.UpdateSeconds), 118);
            speed.SelectionChanged += (_, _) =>
            {
                if (speed.SelectedIndex >= 0) Edit(Options with { UpdateSeconds = Seconds[speed.SelectedIndex] });
            };
            controls.Children.Add(Row("", "数据刷新", null, speed));
            if (!Model.IsPackaged)
            {
                controls.Children.Add(Separator(media));
                controls.Children.Add(Row("", "直读 CPU 温度", "需要管理员权限和已运行的 PawnIO",
                    Switch("直读 CPU 温度", Options.DirectCpu, v => Edit(Options with { DirectCpu = v }))));
            }
        }
        if (Options.Face is ScreenFace.Picture or ScreenFace.Motion)
        {
            controls.Children.Add(Separator(Options.Overlay));
            var fit = Combo("画面适配", ["填充裁切", "完整显示"], Options.FitImage ? 1 : 0, 118);
            fit.SelectionChanged += (_, _) =>
            {
                if (fit.SelectedIndex >= 0) Edit(Options with { FitImage = fit.SelectedIndex == 1 });
            };
            controls.Children.Add(Row("", "画面适配", null, fit));
        }
        controls.Children.Add(Separator(media && Options.Overlay));
        var brightness = new Slider { Minimum = 0, Maximum = 100, Value = Options.Brightness, TickFrequency = 1,
            IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, Margin = new(0, 2, 0, 0) };
        AutomationProperties.SetName(brightness, "屏幕亮度");
        var level = Text(Options.Brightness + "%", "Hint");
        var caption = new DockPanel();
        DockPanel.SetDock(level, Dock.Right);
        caption.Children.Add(level);
        caption.Children.Add(Text("画面亮度"));
        brightness.ValueChanged += (_, _) =>
        {
            _editing = true;
            try
            {
                level.Text = (int)brightness.Value + "%";
                _preview.Opacity = brightness.Value / 100;
                Edit(Options with { Brightness = (int)brightness.Value });
            }
            finally { _editing = false; }
        };
        _preview.Opacity = Options.Brightness / 100d;
        controls.Children.Add(caption);
        controls.Children.Add(brightness);
        _stack.Children.Add(Card(center, new(18, 13, 18, 13)));

        if (_transfer.Parent is DockPanel old) old.Children.Remove(_transfer);
        var progress = new DockPanel { Margin = new(2, 0, 2, 10) };
        _cancel = Button("取消导入", "", Model.CancelScreenImport);
        DockPanel.SetDock(_cancel, Dock.Right);
        progress.Children.Add(_cancel);
        _transfer.VerticalAlignment = VerticalAlignment.Center;
        progress.Children.Add(_transfer);
        _stack.Children.Add(progress);
        _play = null;
        if (Options.Face == ScreenFace.Motion) AddPlayback();
        var link = new StackPanel();
        if (Options.Face is ScreenFace.Picture or ScreenFace.Motion)
        {
            link.Children.Add(Row("Clock", "叠加温度和时钟", null,
                Switch("叠加温度和时钟", Options.Overlay, v => Edit(Options with { Overlay = v }))));
            link.Children.Add(Separator(true));
        }
        link.Children.Add(Row("Power", "跟随灯光开关", null,
            Switch("跟随灯光开关", Options.FollowPower, v => Edit(Options with { FollowPower = v }))));
        _stack.Children.Add(Card(link, new(18, 10, 18, 10)));
        MoveTo(_source, _stack);
        if (Model.IsPreviewSession)
        {
            var (w, h) = TrccProtocol.Canvas(Options.Angle);
            // Keep the demonstration frame independent of the test machine's time.
            using var art = ScreenRenderer.Draw(Options, MonitorSample.Example, new DateTime(2026, 9, 12, 14, 36, 0), null);
            var bytes = new byte[TrccProtocol.PixelBytes];
            ScreenRenderer.Pixels(art, bytes);
            _preview.Source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bytes, w * 4);
        }
        RefreshFrame();
    }

    private static void MoveTo(FrameworkElement item, Panel parent)
    {
        if (item.Parent is Panel previous) previous.Children.Remove(item);
        parent.Children.Add(item);
    }

    private void AddPlayback()
    {
        var row = new DockPanel();
        _play = Button("暂停", "Pause", Model.ToggleClip);
        DockPanel.SetDock(_play, Dock.Left);
        row.Children.Add(_play);
        var speed = Combo("播放速度", Speeds.Select(x => $"{x / 100d:0.##}×"), Array.IndexOf(Speeds, Options.SpeedPercent), 86);
        speed.SelectionChanged += (_, _) =>
        {
            if (speed.SelectedIndex >= 0) Edit(Options with { SpeedPercent = Speeds[speed.SelectedIndex] });
        };
        var side = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        side.Children.Add(speed);
        side.Children.Add(Text("循环", "Hint", new(14, 7, 8, 0)));
        side.Children.Add(Switch("循环播放", Options.Loop, v => Edit(Options with { Loop = v })));
        DockPanel.SetDock(side, Dock.Right);
        row.Children.Add(side);
        _time.VerticalAlignment = VerticalAlignment.Center;
        _time.Margin = new(4, 0, 14, 0);
        DockPanel.SetDock(_time, Dock.Right);
        MoveTo(_time, row);
        _seek.Margin = new(14, 0, 5, 0);
        _seek.VerticalAlignment = VerticalAlignment.Center;
        MoveTo(_seek, row);
        _stack.Children.Add(Card(row, new(16, 10, 16, 10)));
    }

    private static string Stamp(int ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}";

    public void RefreshFrame()
    {
        var report = Model.Screen;
        var stats = report.Sensors;
        if (_pick == null || _cancel == null) return;
        _pick.IsEnabled = !Model.IsPreviewSession && Model.ImportProgress == null;
        _cancel.Visibility = Model.ImportProgress.HasValue ? Visibility.Visible : Visibility.Collapsed;
        _transfer.Text = Model.ImportProgress is int percent ? $"正在导入  ·  {percent}%" : Model.ImportIssue ?? "";
        if (_transfer.Parent is DockPanel progress)
            progress.Visibility = _transfer.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _status.Text = Model.IsPreviewSession ? "仅预览" : report.Message;
        // Keep the last still while a visible panel has yielded focus, e.g. to a file picker.
        bool pausedView = _window.IsVisible && !_window.IsActive && report.Found &&
            report.Preview == null && _painted != null && _window.ActivePage == this;
        if (!Model.IsPreviewSession && !pausedView && report.Preview != _painted)
        {
            _painted = report.Preview;
            if (_painted == null) _preview.Source = null;
            else
            {
                var (w, h) = (_painted.PixelWidth, _painted.PixelHeight);
                if (_preview.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != w)
                    _preview.Source = bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                _buffer ??= new byte[TrccProtocol.PixelBytes];
                _painted.CopyTo(_buffer);
                bitmap.WritePixels(new Int32Rect(0, 0, w, h), _buffer, w * 4, 0);
            }
        }
        var showSources = !Model.IsPreviewSession && (report.Preview != null || stats != default) &&
            (Options.Face == ScreenFace.Monitor || Options.Overlay && Options.Face != ScreenFace.Clock);
        _source.Visibility = showSources ? Visibility.Visible : Visibility.Collapsed;
        if (showSources)
            _source.Text = (stats.Afterburner ? "MSI Afterburner" : "Windows 与显卡驱动") +
                (stats.Adl ? "  ·  AMD ADL" : "") +
                (stats.HwInfo ? "  ·  HWiNFO" : "") +
                (stats.CoreTemp ? "  ·  Core Temp 核心峰值" : "") +
                (stats.CpuDirect switch
                {
                    MemoryChipset.Amd => "  ·  AMD Tctl",
                    MemoryChipset.Intel => "  ·  Intel 封装温度",
                    _ => ""
                }) +
                (stats.Graphics == null ? "" : $"  ·  {stats.Graphics}") +
                (stats.CpuTemp.HasValue ? "" : "  ·  CPU 温度不可用");
        if (_play == null) return;
        _play.ToolTip = report.Clip is { IsGif: false } ? "视频静音播放" : null;
        _painting = true;
        try
        {
            int duration = report.Clip?.Duration ?? 1;
            _play.IsEnabled = _seek.IsEnabled = report.Clip != null;
            if (!_seek.IsMouseCaptureWithin)
            {
                _seek.Maximum = duration;
                _seek.Value = report.Position;
            }
            _time.Text = Stamp(report.Position) + " / " + Stamp(duration);
            if (_play.Content is StackPanel panel)
            {
                string text = report.Ended ? "重播" : Model.ClipPaused ? "播放" : "暂停";
                var label = panel.Children.OfType<TextBlock>().First();
                if (label.Text != text)
                {
                    label.Text = text;
                    panel.Children.OfType<Glyph>().First().Kind = text == "暂停" ? "Pause" : "Start";
                    AutomationProperties.SetName(_play, text);
                }
            }
        }
        finally { _painting = false; }
    }
}
