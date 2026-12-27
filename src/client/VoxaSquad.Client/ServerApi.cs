using System.Net.Http.Headers;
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

    private record ErrorResponse(string Error);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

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

    /// <summary>WS URL carrying a one-time ticket (never the access token).</summary>
    public static Uri WsUri(string addr, string ticket)
    {
        var http = EnsureHttp(addr);
        var wsScheme = http.Scheme == "https" ? "wss" : "ws";
        return new Uri($"{wsScheme}://{http.Host}:{http.Port}/ws?ticket={Uri.EscapeDataString(ticket)}");
    }

    /// <summary>True when the address is plain http on a non-loopback host (traffic, passwords and tokens are readable).</summary>
    public static bool IsInsecure(string addr)
    {
        try
        {
            var http = EnsureHttp(addr);
            return http.Scheme == "http" && !http.IsLoopback;
        }
        catch { return false; }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string addr, string path, string? token, object? body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, BuildUri(addr, path));
        if (token != null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            req.Content = JsonContent.Create(body);
        return await Http.SendAsync(req, ct);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        string msg = $"HTTP {(int)res.StatusCode}";
        try
        {
            var err = await res.Content.ReadFromJsonAsync<ErrorResponse>(JsonOpts, ct);
            if (!string.IsNullOrWhiteSpace(err?.Error)) msg = err.Error;
        }
        catch { }
        throw new HttpRequestException(msg, null, res.StatusCode);
    }

    public static async Task RegisterAsync(string addr, string username, string password, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/register", null, new { username, password }, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public static async Task<LoginResult> LoginAsync(string addr, string username, string password, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/login", null, new { username, password }, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<LoginResult>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty login response");
    }

    public static async Task<LoginResult> RefreshAsync(string addr, string refreshToken, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/auth/refresh", null, new { refresh_token = refreshToken }, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<LoginResult>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty refresh response");
    }

    public static async Task<string> CreateWsTicketAsync(string addr, string token, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/ws-ticket", token, null, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<TicketResponse>(JsonOpts, ct);
        return body?.Ticket ?? throw new InvalidOperationException("Empty ws-ticket response");
    }

    /// <summary>Best-effort server-side revocation of the refresh token.</summary>
    public static async Task LogoutAsync(string addr, string refreshToken, CancellationToken ct = default)
    {
        try
        {
            using var res = await SendAsync(HttpMethod.Post, addr, "/auth/logout", null, new { refresh_token = refreshToken }, ct);
        }
        catch { }
    }

    public static async Task<UserInfo> GetMeAsync(string addr, string token, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Get, addr, "/me", token, null, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<UserInfo>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty /me response");
    }

    public static async Task<List<Channel>> GetChannelsAsync(string addr, string token, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Get, addr, "/channels", token, null, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<ChannelsResponse>(JsonOpts, ct);
        return body?.Channels ?? new List<Channel>();
    }

    public static async Task<Channel> RenameChannelAsync(string addr, string token, int channelId, string newName, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/admin/rename-channel", token, new { channel_id = channelId, name = newName }, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<Channel>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty rename response");
    }

    public static async Task<UserInfo> SetRoleAsync(string addr, string token, string targetUsername, string role, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/admin/set-role", token, new { username = targetUsername, role }, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<UserInfo>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty set-role response");
    }

    public static async Task DeleteChannelAsync(string addr, string token, int channelId, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/admin/delete-channel", token, new { channel_id = channelId }, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public static async Task<Channel> CreateChannelAsync(string addr, string token, string name, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Post, addr, "/admin/create-channel", token, new { name }, ct);
        await EnsureSuccessAsync(res, ct);
        var body = await res.Content.ReadFromJsonAsync<Channel>(JsonOpts, ct);
        return body ?? throw new InvalidOperationException("Empty create-channel response");
    }

    private record ChannelsResponse(List<Channel> Channels);
    private record TicketResponse(string Ticket);
}
