using System.Windows.Automation;

namespace Luma.Windows.Controls;

internal static class Elements
{
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    public static TextBlock Text(string text, string? style = null, Thickness margin = default)
    {
        var result = new TextBlock { Text = text, Margin = margin, TextWrapping = TextWrapping.Wrap };
        if (style != null) result.Style = Style(style);
        return result;
    }

    public static Button Button(string label, string icon, Action click, string? style = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon.Length > 0) panel.Children.Add(new Glyph { Kind = icon, Width = 17, Height = 17, Margin = new(0, 0, 7, 0) });
        panel.Children.Add(new TextBlock { Text = label });
        var button = new Button { Content = panel, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, label);
        if (style != null) button.Style = Style(style);
        button.Click += (_, _) => click();
        return button;
    }

    public static Button IconButton(string label, string icon, Action click)
    {
        var button = new Button
        {
            Style = Style("IconButton"), Content = new Glyph { Kind = icon, Width = 16, Height = 16 },
            ToolTip = label
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    public static CheckBox Switch(string label, bool value, Action<bool> change)
    {
        var check = new CheckBox { Style = Style("Switch"), IsChecked = value };
        AutomationProperties.SetName(check, label);
        check.Checked += (_, _) => change(true);
        check.Unchecked += (_, _) => change(false);
        return check;
    }

    public static DockPanel Header(string title, params UIElement[] controls)
    {
        var panel = new DockPanel { Height = 80 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in controls)
        {
            if (control is FrameworkElement element) element.Margin = new(10, 0, 0, 0);
            actions.Children.Add(control);
        }
        DockPanel.SetDock(actions, Dock.Right);
        panel.Children.Add(actions);
        panel.Children.Add(Text(title, "PageTitle"));
        return panel;
    }

    public static Border Card(UIElement content, Thickness? padding = null) => new()
    {
        Style = Style("CardBox"), Child = content, Margin = new(0, 0, 0, 12),
        Padding = padding ?? new Thickness(20, 17, 20, 17)
    };

    public static DockPanel Row(string icon, string title, string? hint, FrameworkElement? control = null) =>
        Row(icon, title, hint, control, out _);

    public static DockPanel Row(string icon, string title, string? hint, FrameworkElement? control, out TextBlock? caption)
    {
        var row = new DockPanel { MinHeight = 39 };
        if (control != null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            control.Margin = new(16, 0, 0, 0);
            DockPanel.SetDock(control, Dock.Right);
            row.Children.Add(control);
        }
        if (icon.Length != 0)
        {
            var glyph = new Glyph { Kind = icon, Width = 21, Height = 21, Margin = new(1, 0, 16, 0) };
            glyph.SetResourceReference(Glyph.ForegroundProperty, icon == "Warning" ? "Warning" : "Subtle");
            row.Children.Add(glyph);
        }
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Text(title));
        caption = string.IsNullOrWhiteSpace(hint) ? null : Text(hint, "Hint", new(0, 3, 0, 0));
        if (caption != null) stack.Children.Add(caption);
        row.Children.Add(stack);
        return row;
    }

    public static TextBlock Section(string label) => Text(label, "Heading", new(0, 12, 0, 12));
    public static Border Line() => new() { Style = Style("Hairline") };
    public static TextBox Input(string name, string value, int limit = 32, double width = double.NaN)
    {
        var input = new TextBox { Text = value, MaxLength = limit, Width = width };
        AutomationProperties.SetName(input, name);
        input.GotKeyboardFocus += (_, _) => input.SelectAll();
        return input;
    }

    public static ComboBox Combo(string name, IEnumerable<string> labels, int index, double width = double.NaN)
    {
        var combo = new ComboBox { ItemsSource = labels.ToArray(), SelectedIndex = index, Width = width, MinHeight = 35 };
        AutomationProperties.SetName(combo, name);
        return combo;
    }

    public static void AddField(Panel panel, string label, UIElement input)
    {
        panel.Children.Add(Text(label, "Hint", new(0, 11, 0, 6)));
        panel.Children.Add(input);
    }
}
