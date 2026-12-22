using System.Text.Json;
using System.Text.Json.Serialization;
using ProxyManager.Core.Models;
using ProxyManager.Core.Security;

namespace ProxyManager.Core.Storage;

public sealed class ProxyProfileStore
{
    private const string ProfilesFileName = "profiles.json";
    private const string SettingsFileName = "settings.json";
    private const string BackupFileName = "original-proxy-backup.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _baseDirectory;
    private readonly ISecretProtector _secretProtector;

    public ProxyProfileStore(string baseDirectory, ISecretProtector secretProtector)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? throw new ArgumentException("Base directory must not be empty.", nameof(baseDirectory))
            : baseDirectory;
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
    }

    public string BaseDirectory => _baseDirectory;
    public string ProfilesFilePath => Path.Combine(_baseDirectory, ProfilesFileName);
    public string SettingsFilePath => Path.Combine(_baseDirectory, SettingsFileName);
    public string BackupFilePath => Path.Combine(_baseDirectory, BackupFileName);

    public event Action<string>? WarningOccurred;

    public List<ProxyProfile> LoadProfiles()
    {
        if (!File.Exists(ProfilesFilePath))
        {
            return new List<ProxyProfile>();
        }

        try
        {
            var json = File.ReadAllText(ProfilesFilePath);
            var profiles = JsonSerializer.Deserialize<List<ProxyProfile>>(json, JsonOptions) ?? new List<ProxyProfile>();
            foreach (var profile in profiles)
            {
                if (!string.IsNullOrEmpty(profile.EncryptedPassword))
                {
                    try
                    {
                        profile.Password = _secretProtector.Unprotect(profile.EncryptedPassword);
                    }
                    catch (Exception ex)
                    {
                        profile.Password = null;
                        WarningOccurred?.Invoke(
                            $"Не удалось расшифровать пароль для профиля \"{profile.Name}\" ({profile.DisplayEndpoint}): {ex.Message}");
                    }
                }
                else
                {
                    profile.Password = null;
                }
            }

            return profiles;
        }
        catch (Exception ex)
        {
            WarningOccurred?.Invoke($"Не удалось загрузить profiles.json: {ex.Message}");
            return new List<ProxyProfile>();
        }
    }

    public void SaveProfiles(IEnumerable<ProxyProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var snapshots = new List<ProxyProfile>();
        foreach (var profile in profiles)
        {
            var copy = profile.Clone();
            if (!string.IsNullOrEmpty(copy.Password))
            {
                copy.EncryptedPassword = _secretProtector.Protect(copy.Password);
            }
            else if (string.IsNullOrEmpty(profile.Password))
            {
                copy.EncryptedPassword = null;
            }
            // Password has [JsonIgnore], so plaintext password is never written to disk.
            copy.Password = null;
            snapshots.Add(copy);
        }

        var json = JsonSerializer.Serialize(snapshots, JsonOptions);
        WriteAtomic(ProfilesFilePath, json);
    }

    public AppSettings LoadSettings()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(SettingsFilePath);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            WarningOccurred?.Invoke($"Не удалось загрузить settings.json, применены настройки по умолчанию: {ex.Message}");
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        WriteAtomic(SettingsFilePath, json);
    }

    public void SaveOriginalProxySnapshot(SystemProxySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        WriteAtomic(BackupFilePath, json);
    }

    public SystemProxySnapshot? LoadOriginalProxySnapshot()
    {
        if (!File.Exists(BackupFilePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(BackupFilePath);
            return JsonSerializer.Deserialize<SystemProxySnapshot>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            WarningOccurred?.Invoke($"Не удалось прочитать резервную копию системного прокси: {ex.Message}");
            return null;
        }
    }

    public void DeleteOriginalProxySnapshot()
    {
        try
        {
            if (File.Exists(BackupFilePath))
            {
                File.Delete(BackupFilePath);
            }
        }
        catch (Exception ex)
        {
            WarningOccurred?.Invoke($"Не удалось удалить резервную копию системного прокси: {ex.Message}");
        }
    }

    private void WriteAtomic(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }
}
