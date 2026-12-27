using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Net;

/// <summary>
/// WebSocket 连接（宿主这一层）：每条连接一个收循环（收到的消息交给逻辑线程）和一个发循环（逻辑线程排进来的消息按顺序发出去）。
/// 实现 IConnectionSink：Send 只是排队，Close 先发完排着的再发关闭帧。一条消息最大 1 MB（和客户端一样），超过就断开。
/// </summary>
public sealed class ConnectionHub(ILogger<ConnectionHub> logger) : IConnectionSink
{
    const int ReceiveChunkBytes = 16 * 1024;
    const int MaxMessageBytes = 1 << 20;
    static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    sealed class Client(long id, WebSocket socket, string remote)
    {
        public readonly long Id = id;
        public readonly WebSocket Socket = socket;
        public readonly string Remote = remote;
        public readonly Channel<byte[]> Outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        public readonly CancellationTokenSource Cancel = new();
        public volatile string? CloseReason;
    }

    readonly ConcurrentDictionary<long, Client> _clients = new();
    long _nextId;

    public int Count => _clients.Count;

    public void Send(long connectionId, byte[] message)
    {
        if (_clients.TryGetValue(connectionId, out var client)) client.Outgoing.Writer.TryWrite(message);
    }

    public void Close(long connectionId, string reason)
    {
        if (!_clients.TryGetValue(connectionId, out var client)) return;
        client.CloseReason ??= reason;
        client.Outgoing.Writer.TryComplete();
    }

    /// <summary>接一条 WebSocket 连接，直到它断开。</summary>
    public async Task RunAsync(WebSocket socket, string remote, LogicLoop loop, CancellationToken aborted)
    {
        var client = new Client(Interlocked.Increment(ref _nextId), socket, remote);
        _clients[client.Id] = client;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, client.Cancel.Token);
        string reason = "aborted";
        try
        {
            loop.Post(logic => logic.OnConnected(client.Id, remote));
            var writer = WriteLoopAsync(client, linked.Token);
            try
            {
                reason = await ReadLoopAsync(client, loop, linked.Token);
            }
            catch (OperationCanceledException)
            {
                reason = client.CloseReason ?? "aborted";
            }
            catch (WebSocketException e)
            {
                reason = $"connection lost: {e.Message}";
            }
            catch (Exception e)
            {
                reason = $"receive failed: {e.GetType().Name}: {e.Message}";
                logger.LogError(e, "[Net] {Remote} (#{Id}) receive loop failed", remote, client.Id);
            }
            client.Outgoing.Writer.TryComplete();
            await Task.WhenAny(writer, Task.Delay(CloseTimeout));
        }
        finally
        {
            // 收尾一定要做：不然这条连接一直留在两边的表里，会话一直当作连着、永远不过期
            client.Cancel.Cancel();
            _clients.TryRemove(client.Id, out _);
            loop.Post(logic => logic.OnDisconnected(client.Id, reason));
            logger.LogInformation("[Net] {Remote} (#{Id}) disconnected: {Reason}", remote, client.Id, reason);
        }
    }

    async Task<string> ReadLoopAsync(Client client, LogicLoop loop, CancellationToken ct)
    {
        var buffer = new byte[ReceiveChunkBytes];
        MemoryStream? assembling = null;
        while (true)
        {
            var result = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (client.Socket.State == WebSocketState.CloseReceived)
                {
                    // 客户端先关的：发完排着的消息，由发循环回关闭帧
                    client.CloseReason ??= "closed by client";
                    client.Outgoing.Writer.TryComplete();
                }
                return client.CloseReason == "closed by client" ? $"closed by client ({(int?)result.CloseStatus})" : client.CloseReason ?? "closed";
            }
            if (result.MessageType != WebSocketMessageType.Binary)
                return CloseNow(client, "text message (binary only)");
            byte[] message;
            if (assembling == null && result.EndOfMessage)
            {
                message = buffer.AsSpan(0, result.Count).ToArray();
            }
            else
            {
                assembling ??= new MemoryStream();
                assembling.Write(buffer, 0, result.Count);
                if (assembling.Length > MaxMessageBytes) return CloseNow(client, "message too large");
                if (!result.EndOfMessage) continue;
                message = assembling.ToArray();
                assembling = null;
            }
            long id = client.Id;
            loop.Post(logic => logic.OnMessage(id, message));
        }
    }

    async Task WriteLoopAsync(Client client, CancellationToken ct)
    {
        try
        {
            await foreach (var message in client.Outgoing.Reader.ReadAllAsync(ct))
                await client.Socket.SendAsync(message, WebSocketMessageType.Binary, true, ct);
            var state = client.Socket.State;
            if (state == WebSocketState.Open || state == WebSocketState.CloseReceived)
            {
                string reason = client.CloseReason ?? "closing";
                if (reason.Length > 100) reason = reason[..100];
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, ct);
                // 对方回关闭帧后收循环会结束；一直不回就超时断开
                client.Cancel.CancelAfter(CloseTimeout);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException e)
        {
            logger.LogInformation("[Net] {Remote} (#{Id}) send failed: {Message}", client.Remote, client.Id, e.Message);
            client.Cancel.Cancel();
        }
    }

    string CloseNow(Client client, string reason)
    {
        client.CloseReason ??= reason;
        client.Outgoing.Writer.TryComplete();
        return reason;
    }
}
