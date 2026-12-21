using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoxaSquad.Client;

public static class ServerApi
{
    public record UserInfo(int Id, string Username, string Role, int Protected = 0);
    public record LoginResult(
        string Token,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        string Username,
        string Role,
        int Id,
        int Protected = 0);
    public record Channel(int Id, string Name);

    private static JsonSerializerOptions JsonOpts => new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static string NormalizeBase(string addr)
    {
        var s = addr.Trim();
        if (!s.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s;
        return s.TrimEnd('/');
    }

    private static Uri BuildUri(string addr, string path) => new(NormalizeBase(addr) + path);

    private static Uri EnsureHttp(string addr) => new(NormalizeBase(addr));

    public static Uri WsUri(string addr, string token)
    {
        var http = EnsureHttp(addr);
        var wsScheme = http.Scheme == "https" ? "wss" : "ws";
        return new Uri($"{wsScheme}://{http.Host}:{http.Port}/ws?token={Uri.EscapeDataString(token)}");
    }

    public static async Task<HttpResponseMessage> RegisterAsync(string addr, string username, string password, CancellationToken ct = default)
    {
        using var http = new HttpClient();
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/register"), new { username, password }, ct);
        return res;
    }

    public static async Task<LoginResult> LoginAsync(string addr, string username, string password, CancellationToken ct = default)
    {
        using var http = new HttpClient();
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/login"), new { username, password }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<LoginResult>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty login response");
    }

    public static async Task<LoginResult> RefreshAsync(string addr, string refreshToken, CancellationToken ct = default)
    {
        using var http = new HttpClient();
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/auth/refresh"), new { refresh_token = refreshToken }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<LoginResult>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty refresh response");
    }

    public static async Task<UserInfo> GetMeAsync(string addr, string token, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var body = await http.GetFromJsonAsync<UserInfo>(BuildUri(addr, "/me"), JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty /me response");
    }

    public static async Task<List<Channel>> GetChannelsAsync(string addr, string token, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var body = await http.GetFromJsonAsync<ChannelsResponse>(BuildUri(addr, "/channels"), JsonOpts, ct);
        return body?.Channels ?? new List<Channel>();
    }

    public static async Task<UserInfo> PromoteAsync(string addr, string token, string targetUsername, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/admin/promote"), new { username = targetUsername }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<UserInfo>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty promote response");
    }

    public static async Task<Channel> RenameChannelAsync(string addr, string token, int channelId, string newName, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/admin/rename-channel"), new { channel_id = channelId, name = newName }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<Channel>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty rename response");
    }

    public static async Task<UserInfo> SetRoleAsync(string addr, string token, string targetUsername, string role, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/admin/set-role"), new { username = targetUsername, role }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<UserInfo>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty set-role response");
    }

    public static async Task DeleteChannelAsync(string addr, string token, int channelId, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/admin/delete-channel"), new { channel_id = channelId }, ct);
        res.EnsureSuccessStatusCode();
    }

    public static async Task<Channel> CreateChannelAsync(string addr, string token, string name, CancellationToken ct = default)
    {
        using var http = new HttpClient { DefaultRequestHeaders = { { "Authorization", $"Bearer {token}" } } };
        var res = await http.PostAsJsonAsync(BuildUri(addr, "/admin/create-channel"), new { name }, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<Channel>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty create-channel response");
    }

    private record ChannelsResponse(List<Channel> Channels);
}
