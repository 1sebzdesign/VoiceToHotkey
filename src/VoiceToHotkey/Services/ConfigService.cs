using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceToHotkey.Models;

namespace VoiceToHotkey.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string DataDirectory { get; }
    public string ConfigFilePath { get; }

    public ConfigService(string? customDataDirectory = null)
    {
        DataDirectory = customDataDirectory ?? ResolveWritableDataDirectory();
        Directory.CreateDirectory(DataDirectory);
        ConfigFilePath = Path.Combine(DataDirectory, "config.json");
    }

    public AppConfig Load()
    {
        if (!File.Exists(ConfigFilePath))
        {
            var defaultConfig = AppConfig.CreateDefault();
            Save(defaultConfig);
            return defaultConfig;
        }

        try
        {
            var json = File.ReadAllText(ConfigFilePath);
            var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (loaded is null)
                return AppConfig.CreateDefault();

            bool migratedAny = false;
            foreach (var profile in loaded.Profiles)
            {
                foreach (var cmd in profile.Commands)
                {
                    if (!string.IsNullOrWhiteSpace(cmd.Phrases))
                    {
                        cmd.MigrateLegacyPhrasesIfNeeded();
                        migratedAny = true;
                    }
                }
            }

            loaded.GetOrCreateActiveProfile();
            if (migratedAny)
                Save(loaded);

            return loaded;
        }
        catch
        {
            return AppConfig.CreateDefault();
        }
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(DataDirectory);
        var tempPath = ConfigFilePath + ".tmp";
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }

    public void ExportProfile(VoiceProfile profile, string filePath)
    {
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        File.WriteAllText(filePath, json);
    }

    public VoiceProfile? ImportProfile(string filePath)
    {
        var json = File.ReadAllText(filePath);
        return JsonSerializer.Deserialize<VoiceProfile>(json, JsonOptions);
    }

    private static string ResolveWritableDataDirectory()
    {
        var localData = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(localData);
            var probe = Path.Combine(localData, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return localData;
        }
        catch
        {
            var appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoiceToHotkey");
            Directory.CreateDirectory(appData);
            return appData;
        }
    }
}
