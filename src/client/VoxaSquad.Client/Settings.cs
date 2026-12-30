using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VoxaSquad.Client;

public class Settings
{
    // DDNS-хост роутера (mhz.crabdance.com → WAN IP); в LAN тоже работает через NAT loopback.
    // Проверено живьём: DNS резолвится, TCP 56921 открыт, логин проходит.
    public string ServerAddress { get; set; } = "http://mhz.crabdance.com:56921";

    /// <summary>История адресов серверов (последний использованный — первый в списке).
    /// Выбирается комбобоксом в шапке; по умолчанию — ServerAddress.</summary>
    public List<string> ServerHistory { get; set; } = new();

    /// <summary>
    /// Access-токен. В файле хранится только в зашифрованном виде (DPAPI, текущий пользователь).
    /// </summary>
    [JsonIgnore]
    public string ApiToken { get; set; } = "";

    /// <summary>
    /// Refresh-токен (JWT, 90 дней) для молчаливого продления сессии.
    /// Пароль НЕ хранится — после первого входа клиент обновляет сессию сам.
    /// Роль здесь НЕ хранится — она приходит с сервера (users.role в БД).
    /// На диске шифруется DPAPI.
    /// </summary>
    [JsonIgnore]
    public string RefreshToken { get; set; } = "";

    public string Username { get; set; } = "";

    /// <summary>Шумодав (RNNoise): вкл/выкл. Дефолты модели оптимальны — процентного mix нет.</summary>
    public bool NoiseSuppression { get; set; } = true;

    /// <summary>Нативная голосовая цепочка (HP+гейт+компрессор+EQ после RNNoise). Вкл по умолчанию.
    /// Параметры зашиты в AudioPipeline под голос; переключатель — для экспериментов.</summary>
    public bool VoiceChain { get; set; } = true;

    /// <summary>Пресет цепочки под тип микрофона: dynamic / condenser / neutral.</summary>
    public string MicPreset { get; set; } = "neutral";

    /// <summary>Выбранные устройства WASAPI (MMDevice ID). Пусто = системное по умолчанию.
    /// Если устройство пропало — клиент фоллбечит на дефолт и пишет в статусбар.</summary>
    public string MicDeviceId { get; set; } = "";
    public string SpkDeviceId { get; set; } = "";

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

    private const string DpapiPrefix = "dpapi:";

    public static Settings Load() =>
        ReadFile(SettingsFile) ?? ReadFile(LegacySettingsFile) ?? new Settings();

    private static Settings? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node) return null;
            string? api = null, refresh = null;
            try { api = node["ApiToken"]?.GetValue<string>(); } catch { }
            try { refresh = node["RefreshToken"]?.GetValue<string>(); } catch { }
            node.Remove("ApiToken");
            node.Remove("RefreshToken");
            var s = node.Deserialize<Settings>() ?? new Settings();
            s.ApiToken = Unprotect(api);
            s.RefreshToken = Unprotect(refresh);
            return s;
        }
        catch { return null; }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var node = JsonSerializer.SerializeToNode(this)!;
            node["ApiToken"] = Protect(ApiToken);
            node["RefreshToken"] = Protect(RefreshToken);
            var tmp = SettingsFile + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, SettingsFile, true);
        }
        catch { } // settings must never break closing the app
    }

    // DPAPI (CurrentUser): another Windows account or a copied settings.json cannot read the tokens.
    // OS-level malware running as the same user still can — acceptable trade-off.
    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(bytes);
        }
        catch { return plain; } // keep the session working even if DPAPI is unavailable
    }

    private static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored; // legacy plaintext
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(stored[DpapiPrefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return ""; } // file copied from another user/PC -> need to log in again
    }
}
