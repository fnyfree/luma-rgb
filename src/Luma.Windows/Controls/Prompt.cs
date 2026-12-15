using System.Windows.Input;
using System.Windows.Shell;
using Luma.Windows.Services;

namespace Luma.Windows.Controls;

internal sealed class Prompt : Window
{
    private readonly TextBlock _error;
    public StackPanel Body { get; } = new();
    public Func<string?>? Validate { get; set; }
    public FrameworkElement? InitialFocus { get; set; }
    public Button Accept { get; }

    public Prompt(Window parent, string title, string action, double width = 432)
    {
        Owner = parent;
        Title = title;
        Width = width;
        MaxHeight = Math.Min(Math.Max(parent.ActualHeight - 12, 490), SystemParameters.WorkArea.Height - 28);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = parent.FontFamily;
        Foreground = Theme.Get("Text");
        Background = Theme.Get("Popup");
        FontSize = 14;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 50, GlassFrameThickness = new(0), ResizeBorderThickness = new(0),
            CornerRadius = new(0), UseAeroCaptionButtons = false
        });
        SourceInitialized += (_, _) => Native.Decorate(this);
        var panel = new DockPanel();
        Content = new Border
        {
            Child = panel, BorderBrush = Theme.Get("Border"), BorderThickness = new(1), CornerRadius = new(8)
        };
        var label = Elements.Text(title, "Heading", new(24, 20, 24, 6));
        label.FontSize = 20;
        DockPanel.SetDock(label, Dock.Top);
        panel.Children.Add(label);
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(bottom);
        _error = Elements.Text("", "Hint", new(24, 4, 24, 12));
        _error.Visibility = Visibility.Collapsed;
        _error.Foreground = Theme.Get("Danger");
        bottom.Children.Add(_error);
        var footer = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new(18, 15, 18, 16) };
        var cancel = Elements.Button("取消", "", () => DialogResult = false);
        cancel.IsCancel = true;
        cancel.Margin = new(5, 0, 5, 0);
        Accept = Elements.Button(action, "", Confirm, "Primary");
        Accept.IsDefault = true;
        Accept.Margin = cancel.Margin;
        footer.Children.Add(cancel);
        footer.Children.Add(Accept);
        bottom.Children.Add(new Border
        {
            Child = footer, Background = Theme.Get("Field"), BorderBrush = Theme.Get("Border"),
            BorderThickness = new(0, 1, 0, 0)
        });
        Body.Margin = new(24, 5, 24, 20);
        panel.Children.Add(new ScrollViewer
        {
            Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false
        });
        Loaded += (_, _) => (InitialFocus ?? Accept).Focus();
    }

    private void Confirm()
    {
        var error = Validate?.Invoke();
        if (error == null) DialogResult = true;
        else
        {
            _error.Text = error;
            _error.Visibility = Visibility.Visible;
        }
    }

    internal static bool Ask(Window owner, string title, string text, string accept)
    {
        var prompt = new Prompt(owner, title, accept);
        prompt.Body.Children.Add(Elements.Text(text, null, new(0, 7, 0, 0)));
        return prompt.ShowDialog() == true;
    }
}
