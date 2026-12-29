using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Luma.Windows.Services;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed class LibraryPage : UserControl, IPage
{
    private readonly MainWindow _window;
    private readonly UniformGrid _gallery = new() { Columns = 3, Margin = new(-7, 0, -7, 0) };
    private readonly Button _export;
    private readonly TextBlock _summary;
    private readonly Border _empty;
    private Preset[]? _rendered;
    private Scene? _current;

    public LibraryPage(MainWindow window)
    {
        _window = window;
        var stack = new StackPanel();
        Content = stack;
        _export = Button("全部导出", "Export", () => SceneActions.Export(window));
        var paste = Button("粘贴", "Paste", () => SceneActions.Paste(window));
        paste.ToolTip = "粘贴色值、JSON 或 SignalRGB 分享链接  (Ctrl+V)";
        var import = Button("导入参数", "Import", () => SceneActions.Import(window), "Primary");
        import.ToolTip = "支持 Luma、OpenRGB 和 WLED 的 JSON，也可拖入 ORP、HEX 或 TXT 文件  (Ctrl+I)";
        stack.Children.Add(Header("场景库", _export, paste, import));
        _summary = Text("", "Hint", new(0, -5, 0, 12));
        stack.Children.Add(_summary);
        stack.Children.Add(_gallery);
        _empty = Card(Row("Library", "还没有场景", null,
            Button("恢复初始场景", "Refresh", () => window.Session.Set(window.Session.Settings with
                { Presets = Preferences.FactoryPresets() }))));
        stack.Children.Add(_empty);
        SizeChanged += (_, _) => _gallery.Columns = ActualWidth < 742 ? 2 : ActualWidth >= 1150 ? 4 : 3;
    }

    public void Refresh()
    {
        var session = _window.Session;
        var presets = session.Settings.Presets;
        if (_rendered == presets && _current == session.State.Scene) return;
        _rendered = presets;
        _current = session.State.Scene;
        _gallery.Children.Clear();
        _export.IsEnabled = presets.Length > 0;
        _empty.Visibility = presets.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _summary.Visibility = presets.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _summary.Text = $"{presets.Length} 个场景";
        foreach (var preset in presets) _gallery.Children.Add(Tile(preset));
    }

    private Border Tile(Preset preset)
    {
        var scene = preset.Scene;
        var stack = new StackPanel();
        var tile = new Border
        {
            Style = Elements.Style("CardBox"), Padding = new(9, 9, 9, 8), Child = stack, Margin = new(7)
        };
        var grid = new Grid { Height = 112 };
        grid.Children.Add(new SceneCover(scene));
        if (_current == scene)
        {
            tile.SetResourceReference(Border.BorderBrushProperty, "Accent");
            grid.Children.Add(new Border
            {
                Background = new Rgb(21, 33, 51).Brush(200), CornerRadius = new(13), Width = 26, Height = 26,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new(8),
                Child = new Glyph { Kind = "Check", Width = 16, Height = 16, Foreground = Brushes.White }
            });
        }
        var choose = new Button
        {
            Content = grid, Style = Elements.Style("Quiet"), Padding = default, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = $"应用「{scene.Name}」  {scene.Color}"
        };
        AutomationProperties.SetName(choose, "应用 " + scene.Name);
        choose.Click += (_, _) =>
        {
            _window.Session.Edit(scene, true);
            _window.Go(0);
        };
        stack.Children.Add(choose);
        var details = new DockPanel { Margin = new(5, 9, 0, 1) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(IconButton($"重命名「{scene.Name}」", "Edit", () => SceneActions.Save(_window, preset)));
        actions.Children.Add(IconButton($"导出「{scene.Name}」", "Export", () => SceneActions.Export(_window, scene)));
        actions.Children.Add(IconButton($"删除「{scene.Name}」", "Remove", () => SceneActions.Delete(_window, preset)));
        DockPanel.SetDock(actions, Dock.Right);
        details.Children.Add(actions);
        var info = new StackPanel();
        info.Children.Add(new TextBlock
        {
            Text = scene.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold,
            ToolTip = scene.Name
        });
        info.Children.Add(Text($"{Labels.EffectName(scene.Effect)}  ·  {scene.Brightness}%", "Hint", new(0, 3, 0, 0)));
        details.Children.Add(info);
        stack.Children.Add(details);
        return tile;
    }
}
