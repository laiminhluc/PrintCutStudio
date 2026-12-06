using System.Windows;

namespace PrintCutStudio.App.Services;

public static class ThemeManager
{
    public static bool IsDark { get; private set; } = true;

    public static void ApplyTheme(bool dark)
    {
        IsDark = dark;
        var app = Application.Current;
        if (app == null)
            return;

        string targetUri = dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";
        var merged = app.Resources.MergedDictionaries;

        var existingTheme = merged.FirstOrDefault(d =>
            d.Source != null &&
            (d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = new Uri(targetUri, UriKind.Relative) };

        if (existingTheme != null)
        {
            int idx = merged.IndexOf(existingTheme);
            merged[idx] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }
    }
}
