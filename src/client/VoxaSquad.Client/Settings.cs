using System.Text.Json;

namespace VoxaSquad.Client;

public class Settings
{
    public string ServerAddress { get; set; } = "http://31.130.39.63:56921";
    public string ApiToken { get; set; } = "";

    /// <summary>
    /// Refresh-токен (JWT, 90 дней) для молчего продления сессии.
    /// Пароль НЕ хранится — после первого входа клиент обновляет сессию сам.
    /// Роль здесь НЕ хранится — она приходит с сервера (users.role в БД).
    /// </summary>
    public string RefreshToken { get; set; } = "";

    public string Username { get; set; } = "";

    /// <summary>Шумодав (RNNoise): вкл/выкл.</summary>
    public bool NoiseSuppression { get; set; } = true;

    /// <summary>Уровень подавления 0-100%: wet/dry mix между очищенным и исходным сигналом.</summary>
    public int NoiseSuppressionPercent { get; set; } = 100;

    // Настройки живут в %APPDATA%\VoxaSquad — одна сессия на пользователя,
    // независимо от того, откуда запущен exe (как у аналогов).
    private static string SettingsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VoxaSquad");

    private static string SettingsFile => Path.Combine(SettingsDir, "settings.json");

    // Legacy: рядом с exe (старые сборки) — мигрируется при первом Load.
    private static string LegacySettingsFile => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile));
                if (s != null) return s;
            }
            // миграция со старых настроек рядом с exe
            if (File.Exists(LegacySettingsFile))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(LegacySettingsFile));
                if (s != null) return s; // следующий Save() создаст файл в %APPDATA%
            }
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(SettingsDir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsFile, json);
    }
}