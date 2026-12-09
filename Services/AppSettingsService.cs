using System.Text.Json;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public AppSettingsService() : this(AppDataPaths.GetRoot())
    {
    }

    internal AppSettingsService(string directory)
    {
        _settingsPath = Path.Combine(directory, "settings.json");
    }

    internal string SettingsDirectory => Path.GetDirectoryName(_settingsPath)!;
    internal string SettingsFilePath => _settingsPath;

    public AppSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath), JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        AtomicFile.Write(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
    }

    internal AppSettings LoadForMigration()
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        ReadOnlySpan<byte> bytes = File.ReadAllBytes(_settingsPath);
        if (bytes.StartsWith("\uFEFF"u8))
        {
            bytes = bytes[3..];
        }

        return JsonSerializer.Deserialize<AppSettings>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Файл настроек пуст.");
    }

    internal bool EnsureLegacySnapshotOnStartup()
    {
        var backup = _settingsPath + ".v1.1.0.bak";
        if (!File.Exists(_settingsPath) || File.Exists(backup))
        {
            return false;
        }

        try
        {
            var previous = LoadForMigration();
            if (previous.SchemaVersion >= 2)
            {
                return false;
            }

            var bytes = File.ReadAllBytes(_settingsPath);
            AtomicFile.Write(backup, bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal void SaveMigrated(AppSettings settings)
    {
        var backup = _settingsPath + ".v1.1.0.bak";
        if (File.Exists(_settingsPath))
        {
            var previous = LoadForMigration();
            if (previous.SchemaVersion < 2 && !File.Exists(backup))
            {
                AtomicFile.Write(backup, File.ReadAllBytes(_settingsPath));
            }
        }
        settings.SchemaVersion = 2;
        Save(settings);
    }
}
