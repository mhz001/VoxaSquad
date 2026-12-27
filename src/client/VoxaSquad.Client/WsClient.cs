using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VoxaSquad.Client;

public sealed class WsClient : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public event Action<JsonElement>? OnMessage;
    public event Action? OnClosed;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public async Task ConnectAsync(string wsUri, CancellationToken ct = default)
    {
        Disconnect();
        var socket = new ClientWebSocket();
        _ws = socket;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await socket.ConnectAsync(new Uri(wsUri), _cts.Token);
        _ = ReceiveLoopAsync(socket, _cts.Token);
    }

    private const int MaxMessageBytes = 2 * 1024 * 1024;

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                }
                catch (WebSocketException) { break; }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                if (result.MessageType == WebSocketMessageType.Close) break;

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes) break;
                if (!result.EndOfMessage) continue;

                var payload = message.ToArray();
                message.SetLength(0);
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    try { OnBinary?.Invoke(payload); } catch { }
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    OnMessage?.Invoke(doc.RootElement.Clone());
                }
                catch (JsonException) { } // bad frame must not kill the receive loop
            }
        }
        finally
        {
            // Old receive loops from a replaced socket must not tear down the new one.
            if (ReferenceEquals(_ws, socket)) OnClosed?.Invoke();
        }
    }

    // voice frames are binary; text/control are JSON
    public event Action<byte[]>? OnBinary;

    public async Task SendJsonAsync(object obj)
    {
        if (_ws?.State != WebSocketState.Open) return;
        var json = JsonSerializer.Serialize(obj);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync();
        try
        {
            if (_ws?.State != WebSocketState.Open) return;
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally { _sendLock.Release(); }
    }

    public async Task SendBinaryAsync(byte[] payload)
    {
        if (_ws?.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync();
        try
        {
            if (_ws?.State != WebSocketState.Open) return;
            await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        finally { _sendLock.Release(); }
    }

    public void Disconnect()
    {
        try { _cts?.Cancel(); } catch { }
        if (_ws != null)
        {
            try { _ws.Dispose(); } catch { }
            _ws = null;
        }
    }

    public void Dispose() => Disconnect();
}
