using System.IO;
using System.Text.Json;
using System.Windows;
using PrintCutStudio.Core.Services;

namespace PrintCutStudio.App.Services;

public static class ThemeManager
{
    private sealed record ThemeSettings(bool IsDark);

    public static bool IsDark { get; private set; } = true;

    public static bool LoadSavedIsDark(string? settingsFilePath = null)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(settingsFilePath)
                ? AppDataPaths.ResolveUserFilePath("ThemeSettings.json")
                : settingsFilePath;

            if (!File.Exists(path))
                return true;

            var saved = JsonSerializer.Deserialize<ThemeSettings>(File.ReadAllText(path));
            return saved?.IsDark ?? true;
        }
        catch
        {
            return true;
        }
    }

    public static void SaveIsDark(bool isDark, string? settingsFilePath = null)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(settingsFilePath)
                ? AppDataPaths.ResolveUserFilePath("ThemeSettings.json")
                : settingsFilePath;

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, JsonSerializer.Serialize(new ThemeSettings(isDark)));
        }
        catch
        {
            // Never fail theme toggling due to transient disk/permission issues
        }
    }

    public static void ApplyTheme(bool dark, bool persist = false)
    {
        IsDark = dark;
        if (persist)
            SaveIsDark(dark);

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
