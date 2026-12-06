using System.Text.Json;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Profiles;

/// <summary>
/// Persists and discovers MachineProfile JSON files in the Profiles/*.json directory.
/// Starts empty by design — machine profiles are created dynamically by importing customer .plt files.
/// </summary>
public sealed class ProfileRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ProfilesDirectory { get; }

    public ProfileRepository(string? profilesDirectory = null)
    {
        ProfilesDirectory = string.IsNullOrWhiteSpace(profilesDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "Profiles")
            : profilesDirectory;
    }

    public void EnsureDirectory()
    {
        Directory.CreateDirectory(ProfilesDirectory);
    }

    public IReadOnlyList<MachineProfile> LoadAll()
    {
        EnsureDirectory();

        var profiles = new List<MachineProfile>();
        foreach (var file in Directory.GetFiles(ProfilesDirectory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var json = File.ReadAllText(file);
                var profile = JsonSerializer.Deserialize<MachineProfile>(json, SerializerOptions);
                if (profile != null)
                {
                    if (string.IsNullOrWhiteSpace(profile.ProfileName))
                        profile.ProfileName = Path.GetFileNameWithoutExtension(file);
                    profiles.Add(profile);
                }
            }
            catch
            {
                // Skip malformed JSON files so one broken profile never blocks app startup
            }
        }

        return profiles;
    }

    /// <summary>
    /// Returns the ProfileName of the configured startup default cutter, or null if none is marked default.
    /// </summary>
    public string? GetDefaultProfileName()
    {
        var all = LoadAll();
        return all.FirstOrDefault(p => p.IsDefault)?.ProfileName;
    }

    /// <summary>
    /// Marks the specified machine profile as the single startup default cutter and clears IsDefault on all others.
    /// </summary>
    public bool SetDefaultProfile(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            return false;

        var all = LoadAll();
        var target = all.FirstOrDefault(p => string.Equals(p.ProfileName, profileName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target == null)
            return false;

        foreach (var profile in all)
        {
            bool shouldBeDefault = ReferenceEquals(profile, target);
            if (profile.IsDefault != shouldBeDefault)
            {
                profile.IsDefault = shouldBeDefault;
                Save(profile);
            }
        }

        return true;
    }

    public string Save(MachineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.ProfileName))
            throw new ArgumentException("ProfileName không được để trống.", nameof(profile));

        EnsureDirectory();
        string path = GetFilePath(profile.ProfileName);
        string json = JsonSerializer.Serialize(profile, SerializerOptions);
        File.WriteAllText(path, json);
        return path;
    }

    public bool Delete(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            return false;

        string path = GetFilePath(profileName);
        if (!File.Exists(path))
            return false;

        File.Delete(path);
        return true;
    }

    public void DeleteAll()
    {
        if (!Directory.Exists(ProfilesDirectory))
            return;

        foreach (var file in Directory.GetFiles(ProfilesDirectory, "*.json"))
        {
            File.Delete(file);
        }
    }

    public string GetFilePath(string profileName)
    {
        string safeName = SanitizeFileName(profileName);
        return Path.Combine(ProfilesDirectory, $"{safeName}.json");
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars);
        return string.IsNullOrWhiteSpace(cleaned) ? "Unnamed_Profile" : cleaned;
    }
}
