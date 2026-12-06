using System.Text.Json;
using System.Text.Json.Serialization;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Persists the user's most recent PDF export preferences in PdfExportSettings.json.
/// </summary>
public sealed class PdfExportSettingsRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsFilePath { get; }

    public PdfExportSettingsRepository(string? settingsFilePath = null)
    {
        SettingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(AppContext.BaseDirectory, "PdfExportSettings.json")
            : settingsFilePath;
    }

    public PdfExportOptions Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var parsed = JsonSerializer.Deserialize<PdfExportOptions>(json, SerializerOptions);
                if (parsed != null)
                {
                    if (parsed.Dpi != 300 && parsed.Dpi != 600)
                        parsed.Dpi = 300;
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall back cleanly to commercial defaults if file is malformed
        }

        return new PdfExportOptions();
    }

    public void Save(PdfExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string? dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(options, SerializerOptions);
        File.WriteAllText(SettingsFilePath, json);
    }
}
