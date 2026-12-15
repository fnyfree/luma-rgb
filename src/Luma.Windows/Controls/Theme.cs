using Microsoft.Win32;

namespace Luma.Windows.Controls;

internal static class Theme
{
    public static bool Dark { get; private set; }
    internal static bool TrayOnly { get; set; }
    public static bool SystemDark => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme", 1) is 0;

    public static void Apply(Appearance preference)
    {
        Dark = preference == Appearance.Dark || (preference == Appearance.System && SystemDark);
        if (TrayOnly) return;
        var brushes = Application.Current.Resources;
        void Pair(string key, string light, string dark)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Dark ? dark : light));
            brush.Freeze();
            brushes[key] = brush;
        }

        Pair("Shell", "#EAF0F7", "#191C23");
        Pair("Surface", "#F4F7FB", "#20232B");
        Pair("Card", "#FFFFFF", "#292D36");
        Pair("CardHover", "#F9FBFE", "#303540");
        Pair("Border", "#DDE3EB", "#393D47");
        Pair("Line", "#E9EDF3", "#393D47");
        Pair("Text", "#182032", "#F4F6FC");
        Pair("Subtle", "#556379", "#B5BECE");
        Pair("Muted", "#657185", "#9FAABC");
        Pair("Field", "#F4F6FA", "#20242C");
        Pair("FieldHover", "#EDF1F7", "#353B47");
        Pair("Highlight", "#E1ECFB", "#33465C");
        Pair("Selection", "#DCE6F2", "#303640");
        Pair("Track", "#C5CDDA", "#535B68");
        Pair("Accent", "#146AC2", "#82C3FF");
        Pair("AccentHover", "#287BD0", "#9CD0FF");
        Pair("OnAccent", "#FFFFFF", "#092744");
        Pair("Positive", "#14784F", "#77DFB1");
        Pair("Warning", "#986114", "#F0BE72");
        Pair("WarningSurface", "#FFF8E9", "#343029");
        Pair("WarningBorder", "#EAD8AA", "#534635");
        Pair("Danger", "#B62539", "#FF97A5");
        Pair("Popup", "#FAFBFE", "#282D36");
        Pair("Thumb", "#FBFCFF", "#454C59");
        Pair("Hover", "#100E1933", "#10FFFFFF");
        Pair("Down", "#1B0E1933", "#1CFFFFFF");
        Pair("Caption", "#EBF1F8", "#1B1F27");
    }

    public static Brush Get(string key) => (Brush)Application.Current.FindResource(key);
}
