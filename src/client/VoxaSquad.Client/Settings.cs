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

    /// <summary>Шумодав (RNNoise): вкл/выкл. Дефолты модели оптимальны — процентного mix нет.</summary>
    public bool NoiseSuppression { get; set; } = true;

    // Геометрия окна и раскладка колонок: сохраняются при закрытии,
    // восстанавливаются при старте с клампами (см. MainForm.RestoreGeometry).
    public int WindowWidth { get; set; } = 920;
    public int WindowHeight { get; set; } = 720;
    public int WindowX { get; set; } = -1;   // -1 = центрировать на экране
    public int WindowY { get; set; } = -1;
    public bool WindowMaximized { get; set; } = false;
    public int LeftSplit { get; set; } = 210;   // px, колонка каналов (140-500)
    public int RightSplit { get; set; } = 180;  // px, колонка участников (140-420)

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