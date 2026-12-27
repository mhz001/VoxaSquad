// Dependency-free self-check for the client's pure logic:
// URL scheme selection and WsClient framing/sending (fragments, bad JSON, concurrent sends).
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VoxaSquad.Client;

int failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
    if (!ok) failures++;
}

// --- URL helpers ---
Check(ServerApi.IsInsecure("http://example.com:56921"), "http is insecure off loopback");
Check(ServerApi.IsInsecure("example.com:56921"), "bare host defaults to http -> insecure");
Check(!ServerApi.IsInsecure("https://example.com"), "https is secure");
Check(!ServerApi.IsInsecure("http://127.0.0.1:56921"), "http loopback is allowed");
Check(!ServerApi.IsInsecure("http://localhost:56921"), "http localhost is allowed");
Check(ServerApi.WsUri("http://example.com:56921", "a b").AbsoluteUri.StartsWith("ws://example.com:56921/ws?ticket=a%20b"), "http -> ws with ticket");
Check(ServerApi.WsUri("https://example.com:56921", "t").AbsoluteUri.StartsWith("wss://example.com:56921/ws?ticket=t"), "https -> wss with ticket");
Check(ServerApi.WsUri("https://example.com", "t").AbsoluteUri.StartsWith("wss://example.com"), "https default port -> wss");

// --- WsClient over a minimal RFC6455 server ---
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;

// 40 KB > the 16 KB receive buffer, split into fragments smaller than it.
string pad = new('x', 40_000);
string welcomeJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["type"] = "welcome", ["pad"] = pad });
byte[] textBytes = Encoding.UTF8.GetBytes(welcomeJson);
int cut1 = 10_000, cut2 = 30_000;

using var ws = new WsClient();
var welcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var binary = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
var extraText = new ConcurrentQueue<string>();
ws.OnMessage += el =>
{
    var type = el.TryGetProperty("type", out var t) ? t.GetString() : null;
    if (type == "welcome" && el.TryGetProperty("pad", out var p)) welcome.TrySetResult(p.GetString() ?? "");
    else extraText.Enqueue(type ?? "");
};
ws.OnBinary += payload => binary.TrySetResult(payload);

var serverTask = Task.Run(async () =>
{
    using var tcp = await listener.AcceptTcpClientAsync();
    await using var mini = await MiniWs.AcceptAsync(tcp);

    // Fragmented text message (must be reassembled, > 16 KB buffer).
    await mini.SendFrameAsync(false, 1, textBytes[..cut1]);
    await mini.SendFrameAsync(false, 0, textBytes[cut1..cut2]);
    await mini.SendFrameAsync(true, 0, textBytes[cut2..]);
    // Malformed JSON must be ignored without killing the receive loop.
    await mini.SendFrameAsync(true, 1, Encoding.UTF8.GetBytes("not json"));
    // Fragmented binary message.
    await mini.SendFrameAsync(false, 2, new byte[] { 1, 2 });
    await mini.SendFrameAsync(true, 0, new byte[] { 3, 4, 5 });
    // Small text after the bad frame proves the loop is still alive.
    await mini.SendFrameAsync(true, 1, Encoding.UTF8.GetBytes("{\"type\":\"after\"}"));

    // Read all client sends (masked frames) and validate they are intact JSON pings.
    int pings = 0, bad = 0;
    while (pings + bad < 50)
    {
        var (opcode, payload) = await mini.ReadFrameAsync();
        if (opcode != 1) continue;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.GetProperty("type").GetString() == "ping") pings++;
            else bad++;
        }
        catch { bad++; }
    }
    return (pings, bad);
});

await ws.ConnectAsync($"ws://127.0.0.1:{port}/ws?ticket=x");
var sends = Enumerable.Range(0, 50).Select(i => ws.SendJsonAsync(new { type = "ping", i })).ToArray();

var done = await Task.WhenAny(welcome.Task, Task.Delay(5000));
Check(done == welcome.Task, "fragmented 40 KB text reassembled");
if (done == welcome.Task) Check(welcome.Task.Result == pad, "fragmented text content intact");

var binDone = await Task.WhenAny(binary.Task, Task.Delay(5000));
Check(binDone == binary.Task, "fragmented binary reassembled");
if (binDone == binary.Task) Check(binary.Task.Result.SequenceEqual(new byte[] { 1, 2, 3, 4, 5 }), "binary content intact");

// Wait briefly for the trailing text frame.
for (int i = 0; i < 50 && extraText.IsEmpty; i++) await Task.Delay(20);
Check(extraText.TryDequeue(out var after) && after == "after", "receive loop survives malformed JSON");

await Task.WhenAll(sends);
var (pings, bad) = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
Check(pings == 50 && bad == 0, $"50 concurrent sends arrived intact (got {pings}, bad {bad})");

ws.Disconnect();
ws.Dispose();
listener.Stop();

Console.WriteLine(failures == 0 ? "CLIENT SELF-CHECK PASSED" : $"CLIENT SELF-CHECK FAILED ({failures})");
return failures == 0 ? 0 : 1;

sealed class MiniWs : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    private MiniWs(TcpClient client, NetworkStream stream)
    {
        _client = client;
        _stream = stream;
    }

    public static async Task<MiniWs> AcceptAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains("\r\n\r\n"))
        {
            int n = await stream.ReadAsync(buf);
            if (n <= 0) throw new IOException("closed during handshake");
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
        }
        string? key = null;
        foreach (var line in sb.ToString().Split("\r\n"))
        {
            int i = line.IndexOf(':');
            if (i > 0 && line[..i].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                key = line[(i + 1)..].Trim();
        }
        if (key == null) throw new InvalidOperationException("no Sec-WebSocket-Key");
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var resp = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(resp);
        return new MiniWs(client, stream);
    }

    public Task SendFrameAsync(bool fin, byte opcode, byte[] payload)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)((fin ? 0x80 : 0) | opcode));
        if (payload.Length < 126) ms.WriteByte((byte)payload.Length);
        else if (payload.Length <= 0xFFFF)
        {
            ms.WriteByte(126);
            ms.WriteByte((byte)(payload.Length >> 8));
            ms.WriteByte((byte)payload.Length);
        }
        else
        {
            ms.WriteByte(127);
            var len = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(len, payload.Length);
            ms.Write(len);
        }
        ms.Write(payload);
        return _stream.WriteAsync(ms.ToArray()).AsTask();
    }

    public async Task<(byte Opcode, byte[] Payload)> ReadFrameAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task<byte[]> Exact(int count)
        {
            var b = new byte[count];
            int off = 0;
            while (off < count)
            {
                int r = await _stream.ReadAsync(b.AsMemory(off, count - off), cts.Token);
                if (r <= 0) throw new EndOfStreamException();
                off += r;
            }
            return b;
        }
        var h = await Exact(2);
        bool fin = (h[0] & 0x80) != 0;
        bool masked = (h[1] & 0x80) != 0;
        long len = h[1] & 0x7F;
        if (len == 126) { var e = await Exact(2); len = (e[0] << 8) | e[1]; }
        else if (len == 127) { var e = await Exact(8); len = BinaryPrimitives.ReadInt64BigEndian(e); }
        var mask = masked ? await Exact(4) : null;
        var payload = await Exact((int)len);
        if (mask != null)
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(payload[i] ^ mask[i & 3]);
        if (!fin) throw new InvalidOperationException("test expected unfragmented client frames");
        return ((byte)(h[0] & 0x0F), payload);
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
