using System.IO;
using System.Text.Json;

namespace VoxaSquad.Client;

public class Settings
{
    public string ServerAddress { get; set; } = "http://127.0.0.1:56921";
    public string ApiToken { get; set; } = "";
    public string Username { get; set; } = "";
    public string Role { get; set; } = "";

    private static string SettingsFile => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var json = File.ReadAllText(SettingsFile);
                var s = JsonSerializer.Deserialize<Settings>(json);
                if (s != null) return s;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsFile, json);
    }
}
