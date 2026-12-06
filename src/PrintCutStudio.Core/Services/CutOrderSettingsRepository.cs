using System.Text.Json;
using System.Text.Json.Serialization;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Persists the shop's cut-order &amp; simulation preferences in CutOrderSettings.json.
/// </summary>
public sealed class CutOrderSettingsRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsFilePath { get; }

    public CutOrderSettingsRepository(string? settingsFilePath = null)
    {
        SettingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(AppContext.BaseDirectory, "CutOrderSettings.json")
            : settingsFilePath;
    }

    public CutOrderOptions Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<CutOrderOptions>(File.ReadAllText(SettingsFilePath), JsonOptions);
                if (loaded != null)
                {
                    loaded.StripWidthMm = Math.Clamp(loaded.StripWidthMm, 20.0, 250.0);
                    loaded.CutPasses = Math.Clamp(loaded.CutPasses, 1, 3);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back safely to defaults
        }

        return new CutOrderOptions();
    }

    public void Save(CutOrderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var clean = options.Clone();
        clean.StripWidthMm = Math.Clamp(clean.StripWidthMm, 20.0, 250.0);
        clean.CutPasses = Math.Clamp(clean.CutPasses, 1, 3);

        string? dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(clean, JsonOptions));
    }
}
