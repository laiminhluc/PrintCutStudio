namespace PrintCutStudio.Core.Services;

/// <summary>
/// Resolves writable per-user configuration paths under %AppData%\PrintCutStudio so settings,
/// paper presets, and cutter profiles survive Program Files installations, upgrades, and dotnet clean,
/// while transparently migrating any legacy files found next to the executable on first launch.
/// </summary>
public static class AppDataPaths
{
    public static string UserDataDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PrintCutStudio");

    public static string ProfilesDirectory
        => Path.Combine(UserDataDirectory, "Profiles");

    public static string BundledDefaultProfilesDirectory
        => Path.Combine(AppContext.BaseDirectory, "DefaultProfiles");

    public static string ResolveUserFilePath(string fileName)
    {
        Directory.CreateDirectory(UserDataDirectory);
        string target = Path.Combine(UserDataDirectory, fileName);
        if (!File.Exists(target))
        {
            string legacy = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(legacy))
            {
                try { File.Copy(legacy, target, overwrite: false); }
                catch { /* Non-fatal: fall back to defaults if legacy file is unreadable */ }
            }
        }
        return target;
    }

    public static string ResolveProfilesDirectory()
    {
        Directory.CreateDirectory(ProfilesDirectory);
        string markerPath = Path.Combine(ProfilesDirectory, ".seeded_profiles.json");
        bool hasAnyUserProfiles = Directory.EnumerateFiles(ProfilesDirectory, "*.json")
            .Any(f => !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal));

        if (!hasAnyUserProfiles && !File.Exists(markerPath))
        {
            string legacyDir = Path.Combine(AppContext.BaseDirectory, "Profiles");
            if (Directory.Exists(legacyDir))
            {
                foreach (string src in Directory.EnumerateFiles(legacyDir, "*.json"))
                {
                    string name = Path.GetFileName(src);
                    if (name.StartsWith(".", StringComparison.Ordinal))
                        continue;

                    string dst = Path.Combine(ProfilesDirectory, name);
                    if (!File.Exists(dst))
                    {
                        try { File.Copy(src, dst, overwrite: false); }
                        catch { /* Non-fatal */ }
                    }
                }
            }
        }

        return ProfilesDirectory;
    }
}
