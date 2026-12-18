using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VoxaSquad.Client;

public sealed class WsClient : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;

    public event Action<JsonElement>? OnMessage;
    public event Action<Exception>? OnError;
    public event Action? OnClosed;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public async Task ConnectAsync(string wsUri, CancellationToken ct = default)
    {
        Disconnect();
        _ws = new ClientWebSocket();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _ws.ConnectAsync(new Uri(wsUri), _cts.Token);
        _ = ReceiveLoopAsync();
    }

    private async Task ReceiveLoopAsync()
    {
        var token = _cts?.Token ?? CancellationToken.None;
        var buffer = new byte[8192 * 4];
        try
        {
            while (_ws != null && _ws.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                try
                {
                    var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        var payload = new byte[result.Count];
                        Buffer.BlockCopy(buffer, 0, payload, 0, result.Count);
                        OnBinary?.Invoke(payload);
                        continue;
                    }
                    var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    using var doc = JsonDocument.Parse(text);
                    OnMessage?.Invoke(doc.RootElement.Clone());
                }
                catch (WebSocketException)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            OnClosed?.Invoke();
        }
    }

    // voice frames are binary; text/control are JSON
    public event Action<byte[]>? OnBinary;

    public async Task SendJsonAsync(object obj)
    {
        if (_ws?.State != WebSocketState.Open) return;
        var json = JsonSerializer.Serialize(obj);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    public async Task SendBinaryAsync(byte[] payload)
    {
        if (_ws?.State != WebSocketState.Open) return;
        await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, CancellationToken.None);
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
