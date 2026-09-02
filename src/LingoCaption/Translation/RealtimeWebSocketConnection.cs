using System.Buffers;
using System.IO;
using System.Net.WebSockets;

namespace LingoCaption.Translation;

/// <summary>完整的 WebSocket 消息；连接实现负责拼接底层分片。</summary>
internal readonly record struct RealtimeWebSocketMessage(
    WebSocketMessageType MessageType,
    ReadOnlyMemory<byte> Payload,
    WebSocketCloseStatus? CloseStatus = null,
    string? CloseStatusDescription = null);

internal interface IRealtimeWebSocketConnection : IDisposable
{
    WebSocketState State { get; }

    Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken);

    ValueTask SendTextAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    Task<RealtimeWebSocketMessage> ReceiveAsync(CancellationToken cancellationToken);

    Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus,
        string statusDescription,
        CancellationToken cancellationToken);

    void Abort();
}

internal interface IRealtimeWebSocketConnectionFactory
{
    IRealtimeWebSocketConnection Create(
        string apiKey,
        TimeSpan keepAliveInterval,
        TimeSpan keepAliveTimeout);
}

internal sealed class RealtimeWebSocketConnectionFactory : IRealtimeWebSocketConnectionFactory
{
    public IRealtimeWebSocketConnection Create(
        string apiKey,
        TimeSpan keepAliveInterval,
        TimeSpan keepAliveTimeout)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = keepAliveInterval;
        socket.Options.KeepAliveTimeout = keepAliveTimeout;
        socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        return new RealtimeWebSocketConnection(socket);
    }
}

internal sealed class RealtimeWebSocketConnection : IRealtimeWebSocketConnection
{
    private readonly ClientWebSocket _socket;
    private readonly byte[] _receiveBuffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
    private bool _disposed;

    public RealtimeWebSocketConnection(ClientWebSocket socket)
    {
        _socket = socket;
    }

    public WebSocketState State => _socket.State;

    public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        return _socket.ConnectAsync(endpoint, cancellationToken);
    }

    public ValueTask SendTextAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        return _socket.SendAsync(
            payload,
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken);
    }

    public async Task<RealtimeWebSocketMessage> ReceiveAsync(
        CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await _socket.ReceiveAsync(
                _receiveBuffer.AsMemory(),
                cancellationToken);
            if (result.Count > 0)
            {
                message.Write(_receiveBuffer, 0, result.Count);
            }
        }
        while (!result.EndOfMessage);

        return new RealtimeWebSocketMessage(
            result.MessageType,
            message.GetBuffer().AsMemory(0, checked((int)message.Length)),
            _socket.CloseStatus,
            _socket.CloseStatusDescription);
    }

    public Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus,
        string statusDescription,
        CancellationToken cancellationToken)
    {
        return _socket.CloseOutputAsync(
            closeStatus,
            statusDescription,
            cancellationToken);
    }

    public void Abort()
    {
        _socket.Abort();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ArrayPool<byte>.Shared.Return(_receiveBuffer);
        _socket.Dispose();
    }
}
