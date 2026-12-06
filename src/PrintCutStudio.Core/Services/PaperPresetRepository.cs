using System.Text.Json;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Manages built-in paper presets (A4, A3), user-saved Custom paper sizes, and the startup Default Paper Preset
/// persisted in PaperPresets.json (fully backwards-compatible with legacy JSON-array files).
/// </summary>
public sealed class PaperPresetRepository
{
    public const string BuiltInA4Id = "builtin-a4";
    public const string BuiltInA3Id = "builtin-a3";

    private sealed class PaperPresetStoreData
    {
        public string? DefaultPresetId { get; set; }
        public List<PaperPreset> CustomPresets { get; set; } = new();
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string PresetsFilePath { get; }

    public PaperPresetRepository(string? presetsFilePath = null)
    {
        PresetsFilePath = string.IsNullOrWhiteSpace(presetsFilePath)
            ? Path.Combine(AppContext.BaseDirectory, "PaperPresets.json")
            : presetsFilePath;
    }

    public static IReadOnlyList<PaperPreset> GetBuiltInPresets() => new[]
    {
        new PaperPreset
        {
            Id = BuiltInA4Id,
            Name = "A4",
            WidthMm = 297.0,
            HeightMm = 210.0,
            IsBuiltIn = true,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        },
        new PaperPreset
        {
            Id = BuiltInA3Id,
            Name = "A3",
            WidthMm = 420.0,
            HeightMm = 297.0,
            IsBuiltIn = true,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        }
    };

    public IReadOnlyList<PaperPreset> LoadAll()
    {
        var store = LoadStore();
        var all = new List<PaperPreset>(GetBuiltInPresets());
        all.AddRange(store.CustomPresets);

        string effectiveDefaultId = ResolveEffectiveDefaultId(all, store.DefaultPresetId);
        foreach (var p in all)
        {
            p.IsDefault = string.Equals(p.Id, effectiveDefaultId, StringComparison.OrdinalIgnoreCase);
        }

        return all;
    }

    public List<PaperPreset> LoadCustomOnly() => LoadStore().CustomPresets;

    /// <summary>
    /// Returns the ID of the configured startup default paper preset (falls back to builtin-a4 if unset or deleted).
    /// </summary>
    public string GetDefaultPresetId()
    {
        var store = LoadStore();
        var all = new List<PaperPreset>(GetBuiltInPresets());
        all.AddRange(store.CustomPresets);
        return ResolveEffectiveDefaultId(all, store.DefaultPresetId);
    }

    /// <summary>
    /// Sets any built-in (A4/A3) or custom preset as the startup default paper preset and persists it to disk.
    /// </summary>
    public bool SetDefaultPreset(string presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId))
            return false;

        var store = LoadStore();
        var all = new List<PaperPreset>(GetBuiltInPresets());
        all.AddRange(store.CustomPresets);

        var match = all.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (match == null)
            return false;

        store.DefaultPresetId = match.Id;
        PersistStore(store);
        return true;
    }

    public PaperPreset SaveCustomPreset(PaperPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(preset.Name))
            throw new ArgumentException("Tên khổ giấy không được để trống.");
        if (preset.WidthMm <= 10 || preset.HeightMm <= 10)
            throw new ArgumentOutOfRangeException(nameof(preset), "Kích thước khổ giấy phải lớn hơn 10 mm.");

        var store = LoadStore();
        var custom = store.CustomPresets;
        var clean = preset.Clone();
        clean.IsBuiltIn = false;
        if (string.IsNullOrWhiteSpace(clean.Id) || clean.Id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase))
            clean.Id = Guid.NewGuid().ToString("N");

        int existingIdx = custom.FindIndex(p =>
            string.Equals(p.Id, clean.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Name, clean.Name, StringComparison.OrdinalIgnoreCase));

        if (existingIdx >= 0)
        {
            string oldId = custom[existingIdx].Id;
            custom[existingIdx] = clean;
            if (string.Equals(store.DefaultPresetId, oldId, StringComparison.OrdinalIgnoreCase))
                store.DefaultPresetId = clean.Id;
        }
        else
        {
            custom.Add(clean);
        }

        clean.IsDefault = string.Equals(store.DefaultPresetId, clean.Id, StringComparison.OrdinalIgnoreCase);
        PersistStore(store);
        return clean;
    }

    public bool DeleteCustomPreset(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
            return false;

        var store = LoadStore();
        var toRemove = store.CustomPresets
            .Where(p => string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (toRemove.Count == 0)
            return false;

        foreach (var item in toRemove)
        {
            store.CustomPresets.Remove(item);
            if (string.Equals(store.DefaultPresetId, item.Id, StringComparison.OrdinalIgnoreCase))
                store.DefaultPresetId = BuiltInA4Id;
        }

        PersistStore(store);
        return true;
    }

    private static string ResolveEffectiveDefaultId(List<PaperPreset> all, string? configuredId)
    {
        if (!string.IsNullOrWhiteSpace(configuredId) &&
            all.Any(p => string.Equals(p.Id, configuredId, StringComparison.OrdinalIgnoreCase)))
        {
            return configuredId;
        }

        return BuiltInA4Id;
    }

    private PaperPresetStoreData LoadStore()
    {
        if (!File.Exists(PresetsFilePath))
            return new PaperPresetStoreData { DefaultPresetId = BuiltInA4Id };

        try
        {
            string json = File.ReadAllText(PresetsFilePath).Trim();
            if (string.IsNullOrEmpty(json))
                return new PaperPresetStoreData { DefaultPresetId = BuiltInA4Id };

            // Backwards-compatible migration: legacy PaperPresets.json was a top-level JSON array [...]
            if (json.StartsWith('['))
            {
                var legacyList = JsonSerializer.Deserialize<List<PaperPreset>>(json, SerializerOptions) ?? new List<PaperPreset>();
                foreach (var p in legacyList)
                    p.IsBuiltIn = false;

                return new PaperPresetStoreData
                {
                    DefaultPresetId = BuiltInA4Id,
                    CustomPresets = legacyList
                };
            }

            var store = JsonSerializer.Deserialize<PaperPresetStoreData>(json, SerializerOptions)
                        ?? new PaperPresetStoreData { DefaultPresetId = BuiltInA4Id };
            store.CustomPresets ??= new List<PaperPreset>();
            foreach (var p in store.CustomPresets)
                p.IsBuiltIn = false;
            return store;
        }
        catch
        {
            return new PaperPresetStoreData { DefaultPresetId = BuiltInA4Id };
        }
    }

    private void PersistStore(PaperPresetStoreData store)
    {
        string? dir = Path.GetDirectoryName(PresetsFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(PresetsFilePath, JsonSerializer.Serialize(store, SerializerOptions));
    }
}
