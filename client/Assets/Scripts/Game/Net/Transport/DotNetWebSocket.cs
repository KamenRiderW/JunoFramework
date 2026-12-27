#if !UNITY_WEBGL || UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using SystemSocketState = System.Net.WebSockets.WebSocketState;

namespace JunoFramework.Game.Net.Transport
{
    /// <summary>
    /// Editor、Windows、安卓、iOS 上用的 WebSocket 连接：用 .NET 自带的那份，在后台线程收发。
    /// 就是 .NET 的 ClientWebSocket。连接、收、发都在后台线程，
    /// 和主线程之间只通过线程安全的队列和 volatile 字段打交道，所以主线程卡住时收发照常、消息在队列里等着。
    /// 收、发各一个循环（ClientWebSocket 允许同时各有一个）；关闭帧也由发送循环发，不会和正在发的消息重叠。
    /// 收发和发送循环的等待都不带取消令牌：这个 Mono 的 ClientWebSocket、SemaphoreSlim 带着能取消的令牌时，
    /// 每次收、发、等都要登记取消、建链接的取消源和计时任务（一条消息约 1–2 KB 的垃圾）。要中断挂着的收发（关闭超时、Dispose），
    /// 连接建好时对取消源只登记一次 Abort；发送循环靠 Release 唤醒，醒来先看是不是已经取消。
    /// </summary>
    sealed class DotNetWebSocket : IWebSocket
    {
        const int ReceiveChunkBytes = 16 * 1024;
        const int CloseTimeoutMs = 2000;

        readonly ClientWebSocket _socket = new ClientWebSocket();
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        readonly ConcurrentQueue<byte[]> _received = new ConcurrentQueue<byte[]>();
        readonly ConcurrentQueue<byte[]> _outgoing = new ConcurrentQueue<byte[]>();
        readonly SemaphoreSlim _outgoingSignal = new SemaphoreSlim(0);
        readonly int _maxMessageBytes;
        volatile int _state = (int)WebSocketState.Connecting;
        string _error;
        volatile bool _peerClosed;
        int _closeRequested;
        int _disposed;
        CancellationTokenRegistration _abortOnCancel;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static int _devRunningLoops;
        int _devLoops;

        /// <summary>开发包、测试用：所有连接里还在跑的收、发循环一共几个（关掉、Dispose、断开以后应该回到 0）。</summary>
        public static int DevRunningLoops => Volatile.Read(ref _devRunningLoops);

        /// <summary>开发包、测试用：这条连接还在跑的收、发循环几个。</summary>
        public int DevLoops => Volatile.Read(ref _devLoops);

        void DevLoopStarted()
        {
            Interlocked.Increment(ref _devRunningLoops);
            Interlocked.Increment(ref _devLoops);
        }

        void DevLoopEnded()
        {
            Interlocked.Decrement(ref _devRunningLoops);
            Interlocked.Decrement(ref _devLoops);
        }
#endif

        public DotNetWebSocket(string url, int maxMessageBytes)
        {
            Url = url;
            _maxMessageBytes = maxMessageBytes;
            Task.Run(RunAsync);
        }

        public string Url { get; }

        public WebSocketState State => (WebSocketState)_state;

        public string Error => Volatile.Read(ref _error);

        bool CloseRequested => Volatile.Read(ref _closeRequested) != 0;

        public bool Send(byte[] message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (State != WebSocketState.Open || CloseRequested) return false;
            _outgoing.Enqueue(message);
            _outgoingSignal.Release();
            return true;
        }

        public bool TryReceive(out byte[] message) => _received.TryDequeue(out message);

        public void Close()
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _closeRequested, 1) != 0) return;
            if (State == WebSocketState.Closed) return;
            if (State == WebSocketState.Open) _state = (int)WebSocketState.Closing;
            _outgoingSignal.Release(); // 发送循环发完排着的消息后发关闭帧
            _cts.CancelAfter(CloseTimeoutMs); // 对方一直不回关闭帧时不等下去（取消时中断 socket，挂着的收发出错返回）
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Exchange(ref _closeRequested, 1);
            _cts.Cancel();
            try
            {
                _socket.Abort();
                _socket.Dispose(); // 每次重连都会建一个新的，不留给 GC 收
            }
            catch (Exception)
            {
                // 已经关了、还没连上时 Abort 也可能抛，不用管
            }
            _outgoingSignal.Release(); // 叫醒发送循环：它看到已经取消就退出
            _state = (int)WebSocketState.Closed;
        }

        async Task RunAsync()
        {
            Task sendLoop = null;
            try
            {
                await _socket.ConnectAsync(new Uri(Url), _cts.Token).ConfigureAwait(false);
                _abortOnCancel = _cts.Token.Register(state => AbortQuietly(((DotNetWebSocket)state)._socket), this);
                _state = (int)(CloseRequested ? WebSocketState.Closing : WebSocketState.Open);
                sendLoop = SendLoopAsync();
                await ReceiveLoopAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (IsCancellation(e))
            {
                if (!CloseRequested) Fail("connection cancelled");
            }
            catch (Exception e)
            {
                Fail((State == WebSocketState.Connecting ? "connection failed: " : "connection lost: ") + Describe(e));
            }
            finally
            {
                if (sendLoop != null)
                {
                    _outgoingSignal.Release();
                    await Task.WhenAny(sendLoop, Task.Delay(CloseTimeoutMs)).ConfigureAwait(false);
                }
                _state = (int)WebSocketState.Closed;
                _cts.Cancel();
                _abortOnCancel.Dispose();
                if (Volatile.Read(ref _disposed) == 0) AbortQuietly(_socket);
            }
        }

        static void AbortQuietly(ClientWebSocket socket)
        {
            try
            {
                socket.Abort();
            }
            catch (Exception)
            {
                // 已经关了、已经 Dispose、还没连上时 Abort 也可能抛，不用管
            }
        }

        async Task ReceiveLoopAsync()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevLoopStarted();
            try
            {
                await ReceiveLoopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                DevLoopEnded();
            }
        }

        async Task ReceiveLoopCoreAsync()
        {
#endif
            var buffer = new byte[ReceiveChunkBytes];
            MemoryStream assembling = null;
            while (true)
            {
                var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false); // 不带令牌：见类的注释
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (!CloseRequested) Fail($"closed by server ({(int?)result.CloseStatus} {result.CloseStatusDescription})".TrimEnd());
                    _peerClosed = true;
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    Fail("received a text message; only binary messages are expected");
                    return;
                }
                if (assembling == null && result.EndOfMessage)
                {
                    var message = new byte[result.Count];
                    Buffer.BlockCopy(buffer, 0, message, 0, result.Count);
                    _received.Enqueue(message);
                    continue;
                }
                if (assembling == null) assembling = new MemoryStream();
                assembling.Write(buffer, 0, result.Count);
                if (assembling.Length > _maxMessageBytes)
                {
                    Fail($"message too large (over {_maxMessageBytes} bytes)");
                    return;
                }
                if (result.EndOfMessage)
                {
                    _received.Enqueue(assembling.ToArray());
                    assembling = null;
                }
            }
        }

        async Task SendLoopAsync()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevLoopStarted();
#endif
            try
            {
                while (true)
                {
                    await _outgoingSignal.WaitAsync().ConfigureAwait(false); // 不带令牌：见类的注释
                    if (_cts.IsCancellationRequested) return; // Dispose、连接结束时 Release 叫醒的
                    while (!_peerClosed && _outgoing.TryDequeue(out var message))
                        await _socket.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
                    if (!CloseRequested && !_peerClosed && Volatile.Read(ref _error) == null) continue;
                    var state = _socket.State;
                    if (state == SystemSocketState.Open || state == SystemSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, _cts.Token).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception e) when (IsCancellation(e))
            {
                // 关闭、Dispose 时取消的，不算错
            }
            catch (Exception e)
            {
                Fail("send failed: " + Describe(e));
                _cts.Cancel();
            }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            finally
            {
                DevLoopEnded();
            }
#endif
        }

        void Fail(string message)
        {
            if (CloseRequested) return;
            Interlocked.CompareExchange(ref _error, message, null);
        }

        bool IsCancellation(Exception e) => e is OperationCanceledException || _cts.IsCancellationRequested && (e is WebSocketException || e is ObjectDisposedException);

        static string Describe(Exception e)
        {
            var inner = e.InnerException;
            return inner != null ? $"{Clean(e.Message)} ({Clean(inner.Message)})" : Clean(e.Message);
        }

        /// <summary>Windows 上 Mono 的套接字错误信息后面带着一大串 \0 和换行（系统消息的缓冲区），去掉。</summary>
        static string Clean(string message) => message?.Replace("\0", "").Trim();
    }
}
#endif
