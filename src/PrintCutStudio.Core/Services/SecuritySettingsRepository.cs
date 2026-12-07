using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintCutStudio.Core.Services;

public sealed class SecuritySettings
{
    public string? PasswordHashBase64 { get; set; }
    public string? PasswordSaltBase64 { get; set; }
    public int PasswordIterations { get; set; } = SecuritySettingsRepository.DefaultIterations;
    public bool AutoLockAfterPdfExport { get; set; } = true;

    [JsonIgnore]
    public bool HasPassword =>
        !string.IsNullOrWhiteSpace(PasswordHashBase64) &&
        !string.IsNullOrWhiteSpace(PasswordSaltBase64);
}

/// <summary>
/// Manages shop-floor layout-lock security preferences and PBKDF2-HMAC-SHA256 password hashing/verification
/// in %AppData%\PrintCutStudio\SecuritySettings.json. Plaintext passwords are NEVER persisted anywhere.
/// </summary>
public sealed class SecuritySettingsRepository
{
    public const int MinPasswordLength = 6;
    public const int MaxPasswordLength = 16;
    public const int DefaultIterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string SettingsFilePath { get; }

    public SecuritySettingsRepository(string? settingsFilePath = null)
    {
        SettingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? AppDataPaths.ResolveUserFilePath("SecuritySettings.json")
            : settingsFilePath;
    }

    public static bool ValidatePasswordFormat(string? password, out string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            errorMessage = $"Mật khẩu không được để trống (yêu cầu từ {MinPasswordLength} đến {MaxPasswordLength} ký tự).";
            return false;
        }

        if (password.Length < MinPasswordLength || password.Length > MaxPasswordLength)
        {
            errorMessage = $"Mật khẩu phải dài từ {MinPasswordLength} đến {MaxPasswordLength} ký tự (hiện tại: {password.Length} ký tự).";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    public static (string HashBase64, string SaltBase64, int Iterations) HashPassword(string password)
    {
        if (!ValidatePasswordFormat(password, out string error))
            throw new ArgumentException(error, nameof(password));

        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            HashBytes);

        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt), DefaultIterations);
    }

    public static bool VerifyPassword(string? candidate, string? expectedHashBase64, string? saltBase64, int iterations)
    {
        if (string.IsNullOrEmpty(candidate) ||
            string.IsNullOrWhiteSpace(expectedHashBase64) ||
            string.IsNullOrWhiteSpace(saltBase64))
            return false;

        try
        {
            byte[] expectedHash = Convert.FromBase64String(expectedHashBase64);
            byte[] salt = Convert.FromBase64String(saltBase64);
            int iter = iterations >= 10_000 ? iterations : DefaultIterations;

            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(candidate),
                salt,
                iter,
                HashAlgorithmName.SHA256,
                expectedHash.Length);

            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    public SecuritySettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<SecuritySettings>(File.ReadAllText(SettingsFilePath), JsonOptions);
                if (loaded != null)
                {
                    if (loaded.PasswordIterations < 10_000)
                        loaded.PasswordIterations = DefaultIterations;
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back cleanly to defaults if settings file is corrupted
        }

        return new SecuritySettings();
    }

    public void Save(SecuritySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(settings, JsonOptions));
    }
}
