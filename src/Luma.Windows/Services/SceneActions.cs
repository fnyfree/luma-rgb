using Microsoft.Win32;

namespace Luma.Windows.Services;

internal static class SceneActions
{
    public static void Save(MainWindow window, Preset? existing = null)
    {
        var model = window.Session;
        var source = existing?.Scene ?? model.State.Scene;
        var title = existing == null ? "保存场景" : "重命名场景";
        var dialog = new Prompt(window, title, "保存");
        var value = existing != null ? source.Name : source.Name == "自定义" ? "" : source.Name;
        var input = Elements.Input("场景名称", value);
        dialog.Body.Children.Add(Preview(source));
        Elements.AddField(dialog.Body, "场景名称", input);
        var hint = Elements.Text("", "Hint", new(0, 6, 0, 0));
        dialog.Body.Children.Add(hint);
        dialog.InitialFocus = input;
        Preset? Match() => model.Settings.Presets.FirstOrDefault(x =>
            string.Equals(x.Scene.Name, input.Text.Trim(), StringComparison.OrdinalIgnoreCase) && x.Id != existing?.Id);
        void Update()
        {
            var duplicate = Match() != null;
            hint.Text = duplicate && existing == null ? "同名场景将被更新，引用它的定时规则也会同步更新。" : "最多 32 个字符。";
            dialog.Accept.Content = duplicate && existing == null ? "更新场景" : "保存";
        }
        input.TextChanged += (_, _) => Update();
        Update();
        dialog.Validate = () =>
        {
            if (!Scene.ValidName(input.Text.Trim())) return "请输入有效的场景名称。";
            if (existing != null && Match() != null) return "已有同名场景，请换一个名称。";
            if (existing == null && Match() == null && model.Settings.Presets.Length >= Preferences.MaxPresets)
                return "场景库已满，请先删除不用的场景。";
            return null;
        };
        if (dialog.ShowDialog() != true) return;
        var old = existing ?? Match();
        var scene = source with { Name = input.Text.Trim() };
        var entry = new Preset(old?.Id ?? Guid.NewGuid(), scene);
        var settings = model.Settings;
        var presets = old == null ? [entry, .. settings.Presets] :
            settings.Presets.Select(item => item.Id == entry.Id ? entry : item).ToArray();
        var current = settings.Current == source ? scene : settings.Current;
        model.Set(settings with { Presets = presets, Current = current });
        model.Inform($"已保存「{scene.Name}」");
    }

    public static void Delete(MainWindow window, Preset preset)
    {
        var session = window.Session;
        if (session.Settings.Rules.Any(r => r.PresetId == preset.Id))
        {
            session.Inform("这个场景正被定时规则使用，请先在「自动化」中更改规则。");
            return;
        }
        if (!Prompt.Ask(window, "删除场景", $"要从场景库移除「{preset.Scene.Name}」吗？当前灯光会保留。", "删除")) return;
        var settings = session.Settings;
        session.Set(settings with { Presets = settings.Presets.Where(p => p.Id != preset.Id).ToArray() });
        session.Inform("已移除场景。");
    }

    public static void Export(MainWindow window, Scene? single = null)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出灯光参数", Filter = "Luma RGB 场景 (*.json)|*.json", DefaultExt = ".json",
            FileName = single == null ? "Luma RGB 场景库.json" :
                new string(single.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()) + ".json"
        };
        if (dialog.ShowDialog(window) != true) return;
        try
        {
            var scenes = single != null ? [single] : window.Session.Settings.Presets.Select(p => p.Scene).ToArray();
            JsonFormat.WriteAtomic(dialog.FileName, SceneFile.Export(scenes));
            window.ToastMessage($"已导出 {scenes.Length} 个场景。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { window.ToastMessage($"导出失败。{e.Message}"); }
    }

    public static void Import(MainWindow window, string? path = null)
    {
        if (path == null)
        {
            var picker = new OpenFileDialog
            {
                Title = "导入灯光参数", CheckFileExists = true,
                Filter = "灯光参数 (*.json;*.orp;*.txt;*.hex;*.luma)|*.json;*.orp;*.txt;*.hex;*.luma|所有文件 (*.*)|*.*"
            };
            if (picker.ShowDialog(window) != true) return;
            path = picker.FileName;
        }
        ConfirmImport(window, () => SceneFile.Read(path));
    }

    public static void Paste(MainWindow window)
    {
        ConfirmImport(window, () =>
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("请先复制色值、JSON 参数或 SignalRGB 分享链接。");
            if (text.Length > JsonFormat.MaxFileSize)
                throw new InvalidDataException("粘贴的参数不能超过 1 MB。");
            return SceneFile.Parse(System.Text.Encoding.UTF8.GetBytes(text));
        });
    }

    private static void ConfirmImport(MainWindow window, Func<ImportedScenes> read)
    {
        var session = window.Session;
        try
        {
            var result = read();
            if (session.Settings.Presets.Length + result.Scenes.Length > Preferences.MaxPresets)
            {
                session.Inform($"场景库最多容纳 {Preferences.MaxPresets} 个场景，剩余空间不足。");
                return;
            }
            var prompt = new Prompt(window, "导入灯光参数", $"导入 {result.Scenes.Length} 个场景", 471);
            prompt.Body.Children.Add(Elements.Text($"{result.Source}  ·  同名场景会自动改名，保留原有场景。", "Hint", new(0, 4, 0, 12)));
            if (result.Note != null) prompt.Body.Children.Add(Elements.Text(result.Note, "Hint", new(0, 0, 0, 12)));
            var entries = NewPresets(session.Settings.Presets, result.Scenes);
            var list = new StackPanel();
            foreach (var preset in entries) list.Children.Add(Preview(preset.Scene));
            prompt.Body.Children.Add(new ScrollViewer
            {
                Content = list, MaxHeight = 310, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            });
            if (prompt.ShowDialog() != true) return;
            session.Set(session.Settings with { Presets = [.. entries, .. session.Settings.Presets] });
            window.Go(1);
            session.Inform($"已导入 {entries.Length} 个场景，点选即可应用。");
        }
        catch (InvalidDataException e) { session.Inform(e.Message); }
        catch (System.Runtime.InteropServices.COMException) { session.Inform("剪贴板正忙，请稍后重试。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { session.Inform($"读取文件失败。{e.Message}"); }
    }

    internal static Preset[] NewPresets(IEnumerable<Preset> existing, IEnumerable<Scene> scenes)
    {
        var used = existing.Select(x => x.Scene.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<Preset>();
        foreach (var scene in scenes)
        {
            var name = scene.Name;
            for (int n = 2; !used.Add(name); n++)
            {
                var suffix = $" ({n})";
                var length = Math.Min(scene.Name.Length, Scene.MaxName - suffix.Length);
                if (char.IsHighSurrogate(scene.Name[length - 1])) length--;
                name = scene.Name[..length] + suffix;
            }
            entries.Add(new(Guid.NewGuid(), scene with { Name = name }));
        }
        return entries.ToArray();
    }

    private static DockPanel Preview(Scene scene)
    {
        var swatch = new Border
        {
            Background = Artwork.Blend(scene.Color, scene.Effect == Effect.Fade ? scene.Secondary : scene.Color, 22),
            Width = 38, Height = 38, CornerRadius = new(9), Margin = new(0, 0, 11, 0),
            BorderThickness = new(1), BorderBrush = Theme.Get("Border")
        };
        var row = new DockPanel { Margin = new(0, 6, 0, 6) };
        row.Children.Add(swatch);
        row.Children.Add(Elements.Row("", scene.Name,
            $"{scene.Color}   ·   {Labels.EffectName(scene.Effect)}   ·   {scene.Brightness}%"));
        return row;
    }
}
