using System.Text.Json;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Profiles;

/// <summary>
/// Persists and discovers MachineProfile JSON files in the writable per-user %AppData%\PrintCutStudio\Profiles
/// directory, seeding bundled DefaultProfiles/*.json once per shipped profile without ever overwriting user edits
/// or respawning deleted profiles.
/// </summary>
public sealed class ProfileRepository
{
    private const string SeedMarkerFileName = ".seeded_profiles.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _bundledDefaultsDirectory;

    public string ProfilesDirectory { get; }
    public bool HasBundledDefaults => !string.IsNullOrWhiteSpace(_bundledDefaultsDirectory) && Directory.Exists(_bundledDefaultsDirectory);

    public ProfileRepository(string? profilesDirectory = null, string? bundledDefaultsDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(profilesDirectory))
        {
            ProfilesDirectory = AppDataPaths.ResolveProfilesDirectory();
            _bundledDefaultsDirectory = string.IsNullOrWhiteSpace(bundledDefaultsDirectory)
                ? AppDataPaths.BundledDefaultProfilesDirectory
                : bundledDefaultsDirectory;
            SeedDefaultProfilesIfNeeded();
        }
        else
        {
            ProfilesDirectory = profilesDirectory;
            _bundledDefaultsDirectory = bundledDefaultsDirectory;
            if (!string.IsNullOrWhiteSpace(_bundledDefaultsDirectory))
                SeedDefaultProfilesIfNeeded();
        }
    }

    public void EnsureDirectory()
    {
        Directory.CreateDirectory(ProfilesDirectory);
    }

    /// <summary>
    /// Seeds each shipped DefaultProfiles/*.json file at most once per user machine.
    /// Existing user files (including migrated custom IPs) are never overwritten, and deleted profiles never respawn.
    /// </summary>
    public void SeedDefaultProfilesIfNeeded()
    {
        if (!HasBundledDefaults)
            return;

        EnsureDirectory();
        string markerPath = Path.Combine(ProfilesDirectory, SeedMarkerFileName);
        var seeded = LoadSeededFileSet(markerPath);
        bool markerChanged = false;

        foreach (string src in Directory.EnumerateFiles(_bundledDefaultsDirectory!, "*.json"))
        {
            string fileName = Path.GetFileName(src);
            if (fileName.StartsWith(".", StringComparison.Ordinal))
                continue;

            if (!seeded.Add(fileName))
                continue;

            markerChanged = true;
            string dst = Path.Combine(ProfilesDirectory, fileName);
            if (!File.Exists(dst))
            {
                try { File.Copy(src, dst, overwrite: false); }
                catch { /* Non-fatal */ }
            }
        }

        if (markerChanged)
            SaveSeededFileSet(markerPath, seeded);
    }

    /// <summary>
    /// Restores bundled starter machine profiles (e.g., K8 Pro, B13 Plus) into the user's Profiles directory.
    /// </summary>
    public (int RestoredCount, int ExistingCount) RestoreDefaultProfiles(bool overwriteExisting = false)
    {
        if (!HasBundledDefaults)
            return (0, 0);

        EnsureDirectory();
        string markerPath = Path.Combine(ProfilesDirectory, SeedMarkerFileName);
        var seeded = LoadSeededFileSet(markerPath);
        int restored = 0;
        int existing = 0;

        foreach (string src in Directory.EnumerateFiles(_bundledDefaultsDirectory!, "*.json"))
        {
            string fileName = Path.GetFileName(src);
            if (fileName.StartsWith(".", StringComparison.Ordinal))
                continue;

            seeded.Add(fileName);
            string dst = Path.Combine(ProfilesDirectory, fileName);
            if (File.Exists(dst) && !overwriteExisting)
            {
                existing++;
                continue;
            }

            File.Copy(src, dst, overwrite: true);
            restored++;
        }

        SaveSeededFileSet(markerPath, seeded);
        return (restored, existing);
    }

    private static HashSet<string> LoadSeededFileSet(string markerPath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(markerPath))
            {
                var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(markerPath), SerializerOptions);
                if (list != null)
                {
                    foreach (var item in list)
                        if (!string.IsNullOrWhiteSpace(item))
                            set.Add(item);
                }
            }
        }
        catch
        {
            // Treat unreadable marker as empty
        }
        return set;
    }

    private static void SaveSeededFileSet(string markerPath, HashSet<string> seeded)
    {
        try
        {
            var sorted = seeded.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            File.WriteAllText(markerPath, JsonSerializer.Serialize(sorted, SerializerOptions));
        }
        catch
        {
            // Non-fatal
        }
    }

    public IReadOnlyList<MachineProfile> LoadAll()
    {
        EnsureDirectory();

        var profiles = new List<MachineProfile>();
        foreach (var file in Directory.GetFiles(ProfilesDirectory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal))
                continue;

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
