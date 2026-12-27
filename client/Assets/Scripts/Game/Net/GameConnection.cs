using System;
using System.Collections.Generic;
using Google.Protobuf;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Net.Transport;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using UnityEngine;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 和游戏服务器的连接：发请求、收回复和推送，断线时自动重连。
    /// 从持有点 GameServices.Net 取。**只在主线程上用**；每帧由常驻的 GameConnectionRunner 调 Tick。
    /// - 发请求：Send(请求) 返回请求编号。没连着时自动开始连，请求先排着，握手后按顺序发出。回复带同样的编号，按消息类型交给 On 注册的处理函数；
    ///   服务器主动推送的编号是 0。请求没处理成时处理函数收到 RequestError（服务器回的；或者连接结束时客户端自己生成的 CONNECTION_LOST）。
    /// - 连接：第一次连发 Hello 拿会话令牌；连着时定时发心跳，太久没收到服务器的消息、请求太久没回都算断线。
    /// - 断线重连：马上重连，失败按 ReconnectDelays 的间隔再试，用令牌恢复会话（Resume），然后把还没收到结果的请求用**原来的编号**重发
    ///   （服务器按编号去重，处理过的直接回原来的结果）。从断线起 GiveUpSeconds 还没连上就放弃（GaveUp，会话和请求留着，Reconnect 接着试）。
    /// - 连接结束（不再自己重连）：被踢、需要更新、会话过期、第一次就连不上、自己 Close 的，先发 ConnectionEndedEvent，再把排着的请求按失败处理。
    ///   服务器只接受相同的协议版本：客户端旧是"需要更新"，客户端新（服务器还没更新）当成被踢、原因"服务器维护"。
    /// - 登录后服务器推一个新的会话令牌（SessionToken，带玩家号），之后恢复会话用它（服务器重启后也能恢复）。
    /// - 回到前台（GameConnectionRunner）：马上发一次心跳，ResumeCheckSeconds 内没回就当断线（所有平台同一个策略：后台期间不保证连着）。
    /// 状态变化发 ConnectionStateChangedEvent。日志打 [Net]。
    /// </summary>
    public sealed class GameConnection : IProtocolConnection, IDisposable
    {
        sealed class PendingRequest
        {
            public uint Id;
            public byte[] Bytes;
            public string Name;
            public double SentAt = double.NaN; // 这条连接上发出的时间；没发、重连后还没重发时是 NaN
        }

        sealed class Retiring
        {
            public IWebSocket Socket;
            public double Deadline;
        }

        const float RetireSeconds = 2f;

        readonly ConnectionSettings _settings;
        readonly EventBus _bus;
        readonly Func<string, IWebSocket> _openSocket;
        readonly Func<double> _now;
        readonly uint _protocolVersion;
        readonly Action<LogType, string> _log;
        readonly MessageRegistry _registry = ProtocolFiles.Registry;
        readonly List<PendingRequest> _pending = new List<PendingRequest>();
        readonly List<Retiring> _retiring = new List<Retiring>();
        readonly Dictionary<Type, List<Action<IMessage, uint>>> _handlers = new Dictionary<Type, List<Action<IMessage, uint>>>();
        readonly List<Action<IMessage, uint>> _dispatchBuffer = new List<Action<IMessage, uint>>();
        bool _dispatching;

        IWebSocket _socket;
        bool _handshaking;
        bool _handshakeSent;
        double _attemptStartedAt;
        double _lastReceivedAt;
        double _lastHeartbeatAt;
        double _lostAt;
        double _nextAttemptAt = double.NaN;
        double _checkDeadline = double.NaN;
        int _attempt;
        string _token;
        uint _nextRequestId = 1;
        bool _disposed;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        bool _devIgnoreNextReply;
#endif

        /// <param name="openSocket">开连接（测试可以换）；null 时用 WebSocketFactory.Open。</param>
        /// <param name="now">真实时间（秒）；null 时用 Time.realtimeSinceStartupAsDouble。</param>
        /// <param name="protocolVersion">握手时报的协议版本（测试"版本太旧""比服务器新"用）。</param>
        /// <param name="log">日志出口（测试里换成自己的，免得故意制造的断线算成意外的警告）；null 时打 GameLog。</param>
        public GameConnection(ConnectionSettings settings, EventBus bus, Func<string, IWebSocket> openSocket = null, Func<double> now = null,
            uint protocolVersion = ProtocolFiles.Version, Action<LogType, string> log = null)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (string.IsNullOrEmpty(settings.ServerUrl)) throw new ArgumentException("ServerUrl is empty", nameof(settings));
            _log = log ?? DefaultLog;
            // 运行时第二道门：直接 new 出来的设置也兜住会让连接立即断、永远不超时的坏值。
            _settings = ConnectionSettings.Sanitized(settings, message => _log(LogType.Error, $"[Net] Unusable connection setting: {message}"));
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _openSocket = openSocket ?? WebSocketFactory.Open;
            _now = now ?? (() => Time.realtimeSinceStartupAsDouble);
            _protocolVersion = protocolVersion;
        }

        static void DefaultLog(LogType type, string message)
        {
            if (type == LogType.Error) GameLog.Error(message);
            else if (type == LogType.Warning) GameLog.Warn(message);
            else GameLog.Info(message);
        }

        public string Url => _settings.ServerUrl;

        public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

        /// <summary>有会话（握过手、没结束）：断线后能用令牌恢复。</summary>
        public bool HasSession => _token != null;

        /// <summary>
        /// 第几次会话：服务器那边有过的会话被丢掉时加一——主动断开（Close：退出登录、回登录界面）、被踢、要更新、
        /// 会话过期、握手中途断开。断线重连、恢复会话、重连放弃（会话还留着）都不变；一直连不上、到时间放弃（GiveUp，没有过会话）也不变
        /// （那时没有这次会话的结果要作废，排着的请求照常按"连不上"失败）。业务服务发请求时（推送是收到时）记下它，
        /// 分发结果前对不上就是上一次登录的：结果作废，只做收尾（"忙"减一），不改状态、不发事件（EventBus.PostIf）。
        /// "回到登录界面，之前的操作都失效"靠它：回登录界面一定经过 Close。
        /// </summary>
        public int SessionEpoch { get; private set; }

        /// <summary>发出去还没收到结果的请求（含没连上、排着没发的）。</summary>
        public int PendingCount => _pending.Count;

        /// <summary>到现在为止用 Send 发过几个请求（测试用它确认"没有发请求"）。</summary>
        public int SentRequestCount => (int)(_nextRequestId - 1);

        /// <summary>最近一次心跳一来一回的毫秒数（没有时 -1）。</summary>
        public double LastRoundTripMs { get; private set; } = -1;

        /// <summary>最近一次连接出的问题（给开发者看）。</summary>
        public string LastError { get; private set; }

        /// <summary>
        /// 服务器时间 - 本机时间（毫秒，握手时算的，没算过是 0；只给开发者看）。服务器报的是它的业务时间（开发时能被开发指令拨；
        /// 拨了以后这个数不跟着变，下次握手（重连、恢复会话）才更新）；
        /// 按时间变的显示（倒计时）用模块数据里服务器算好的"还有多久"，不拿本机的钟换算。
        /// </summary>
        public long ServerTimeOffsetMs { get; private set; }

        // ---- 业务 ----

        /// <summary>发一个请求，返回请求编号。没连着时自动开始连，请求排着，握手后按顺序发出。连接控制的消息（Hello、Resume、Heartbeat）不能用它发。</summary>
        public uint Send(IMessage request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request is Hello || request is Resume || request is Heartbeat) throw new ArgumentException($"{request.Descriptor.Name} is sent by GameConnection itself.");
            if (_disposed) throw new ObjectDisposedException(nameof(GameConnection));
            uint id = _nextRequestId++;
            var pending = new PendingRequest { Id = id, Bytes = Envelope.Encode(_registry, id, request), Name = request.Descriptor.Name };
            _pending.Add(pending);
            if (State == ConnectionState.Connected) SendPending(pending);
            else if (State == ConnectionState.Disconnected) Connect();
            return id;
        }

        /// <summary>收到某种消息（回复或推送）时调 handler(消息, 请求编号；推送是 0)。主线程。返回的凭证 Dispose 后不再收。</summary>
        public IDisposable On<T>(Action<T, uint> handler) where T : class, IMessage
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!_handlers.TryGetValue(typeof(T), out var list)) _handlers[typeof(T)] = list = new List<Action<IMessage, uint>>();
            Action<IMessage, uint> wrapped = (message, requestId) => handler((T)message, requestId);
            list.Add(wrapped);
            return new Subscription(() => list.Remove(wrapped));
        }

        /// <summary>没连着时开始连（有会话就恢复会话）。Send 会自动调；放弃重连（GaveUp）后玩家点"重试"也调它。</summary>
        public void Connect()
        {
            if (_disposed || State != ConnectionState.Disconnected) return;
            _lostAt = _now();
            _attempt = 0;
            SetState(_token == null ? ConnectionState.Connecting : ConnectionState.Reconnecting);
            StartAttempt();
        }

        /// <summary>主动结束（退出登录、回到登录界面）：断开、忘掉会话，没回来的请求按失败处理（CONNECTION_LOST），发 ConnectionEndedEvent ClosedByClient。</summary>
        public void Close()
        {
            if (_disposed) return;
            SessionEpoch++;
            bool active = State != ConnectionState.Disconnected || _token != null || _pending.Count > 0;
            RetireSocket(graceful: true);
            _token = null;
            _nextAttemptAt = double.NaN;
            SetState(ConnectionState.Disconnected);
            if (active) End(ConnectionEndReason.ClosedByClient, ConnectionKickReason.Unspecified, null);
            FailPending("the connection was closed by the client");
        }

        /// <summary>回到前台时调：马上发一次心跳，ResumeCheckSeconds 内没收到服务器的消息就当断线（后台期间连接可能早就断了）。</summary>
        public void CheckNow()
        {
            if (_disposed || State != ConnectionState.Connected || _socket == null) return;
            SendHeartbeat(_now());
            _checkDeadline = _now() + _settings.ResumeCheckSeconds;
        }

        // ---- 每帧 ----

        public void Tick()
        {
            if (_disposed) return;
            double now = _now();
            TickRetiring(now);
            if (_socket != null)
            {
                Drain(now);
                if (_socket != null) TickSocket(now);
            }
            else if ((State == ConnectionState.Connecting || State == ConnectionState.Reconnecting) && !double.IsNaN(_nextAttemptAt) && now >= _nextAttemptAt)
            {
                _nextAttemptAt = double.NaN;
                StartAttempt();
            }
        }

        void TickSocket(double now)
        {
            var socketState = _socket.State;
            if (_handshaking)
            {
                if (socketState == WebSocketState.Open && !_handshakeSent)
                {
                    _handshakeSent = true;
                    IMessage hello = _token == null
                        ? new Hello { ProtocolVersion = _protocolVersion, ClientVersion = Application.version, Platform = Application.platform.ToString() }
                        : (IMessage)new Resume { SessionToken = _token, ProtocolVersion = _protocolVersion };
                    _socket.Send(Envelope.Encode(_registry, 0, hello));
                }
                else if (socketState == WebSocketState.Closed) OnAttemptFailed(_socket.Error ?? "closed during the handshake", now);
                else if (now - _attemptStartedAt > _settings.ConnectTimeoutSeconds) OnAttemptFailed($"no handshake within {_settings.ConnectTimeoutSeconds} s", now);
                return;
            }

            if (socketState == WebSocketState.Closed || socketState == WebSocketState.Closing)
            {
                OnLost(_socket.Error ?? "closed by the server", now);
                return;
            }
            if (now - _lastReceivedAt > _settings.HeartbeatTimeoutSeconds)
            {
                OnLost($"nothing from the server for {now - _lastReceivedAt:F0} s", now);
                return;
            }
            if (!double.IsNaN(_checkDeadline) && now > _checkDeadline)
            {
                OnLost($"no answer within {_settings.ResumeCheckSeconds} s after coming back to the foreground", now);
                return;
            }
            foreach (var pending in _pending)
            {
                if (double.IsNaN(pending.SentAt) || now - pending.SentAt <= _settings.RequestTimeoutSeconds) continue;
                OnLost($"request {pending.Id} ({pending.Name}) got no reply for {_settings.RequestTimeoutSeconds} s", now);
                return;
            }
            if (now - _lastHeartbeatAt >= _settings.HeartbeatIntervalSeconds) SendHeartbeat(now);
        }

        void Drain(double now)
        {
            var socket = _socket;
            while (_socket == socket && socket.TryReceive(out byte[] data))
            {
                _lastReceivedAt = now;
                _checkDeadline = double.NaN;
                if (!Envelope.TryDecode(_registry, data, out _, out uint requestId, out IMessage body, out string error))
                {
                    _log(LogType.Error, $"[Net] Bad message from the server: {error}");
                    OnLost("bad message from the server", now);
                    return;
                }
                switch (body)
                {
                    case HeartbeatReply:
                        LastRoundTripMs = (now - _lastHeartbeatAt) * 1000.0;
                        break;
                    case HelloReply hello:
                        OnHelloReply(hello, now);
                        break;
                    case ResumeReply resume:
                        OnResumeReply(resume, now);
                        break;
                    case SessionToken token:
                        if (_token != null && !string.IsNullOrEmpty(token.SessionToken_)) _token = token.SessionToken_; // 登录后服务器换了带玩家号的令牌
                        break;
                    case Kicked kicked:
                        _log(LogType.Warning, $"[Net] Kicked by the server: {kicked.Reason}");
                        EndSession(ConnectionEndReason.Kicked, ToKickReason(kicked.Reason), null);
                        return;
                    default:
                        OnMessage(requestId, body);
                        break;
                }
            }
        }

        void OnMessage(uint requestId, IMessage body)
        {
            if (requestId != 0)
            {
                int index = PendingIndex(requestId);
                if (index < 0)
                {
                    _log(LogType.Log, $"[Net] Reply to request {requestId} ({body.Descriptor.Name}) that is no longer waiting; ignored.");
                    return;
                }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (_devIgnoreNextReply)
                {
                    _devIgnoreNextReply = false;
                    _log(LogType.Log, $"[Net] Dev: ignored the reply to request {requestId} ({body.Descriptor.Name}).");
                    return;
                }
#endif
                _pending.RemoveAt(index);
            }
            Dispatch(body, requestId);
        }

        // ---- 握手 ----

        void OnHelloReply(HelloReply reply, double now)
        {
            if (!_handshaking || _token != null) return;
            switch (reply.Result)
            {
                case HelloResult.Ok:
                    _token = reply.SessionToken;
                    OnHandshakeDone(reply.ServerTimeMs, now, resumed: false);
                    break;
                case HelloResult.ServerMaintenance:
                    EndAsMaintenance($"the server runs protocol {reply.ServerProtocolVersion}, this client {_protocolVersion}: the server has not been updated yet");
                    break;
                default:
                    EndSession(ConnectionEndReason.NeedUpdate, ConnectionKickReason.Unspecified, $"the server runs protocol {reply.ServerProtocolVersion}, this client {_protocolVersion}");
                    break;
            }
        }

        /// <summary>
        /// 服务器比客户端旧（协议版本不同，服务器还没更新）：和服务器关闭前踢人（Kicked SERVER_MAINTENANCE）一样当成"服务器维护中"，
        /// 不再重连（docs/modules/network-and-login.md）。
        /// </summary>
        void EndAsMaintenance(string detail)
        {
            _log(LogType.Warning, $"[Net] The server is older than this client ({detail}); treating it as server maintenance.");
            EndSession(ConnectionEndReason.Kicked, ConnectionKickReason.ServerMaintenance, detail);
        }

        void OnResumeReply(ResumeReply reply, double now)
        {
            if (!_handshaking || _token == null) return;
            switch (reply.Result)
            {
                case ResumeResult.Ok:
                    _token = reply.SessionToken;
                    OnHandshakeDone(reply.ServerTimeMs, now, resumed: true);
                    break;
                case ResumeResult.NeedUpdate:
                    EndSession(ConnectionEndReason.NeedUpdate, ConnectionKickReason.Unspecified, $"the server refused to resume: this client's protocol {_protocolVersion} is older than the server's");
                    break;
                case ResumeResult.ServerMaintenance:
                    EndAsMaintenance($"the server refused to resume: this client's protocol {_protocolVersion} is newer than the server's");
                    break;
                default:
                    EndSession(ConnectionEndReason.SessionExpired, ConnectionKickReason.Unspecified, "the server no longer has this session");
                    break;
            }
        }

        void OnHandshakeDone(long serverTimeMs, double now, bool resumed)
        {
            _handshaking = false;
            _lastReceivedAt = now;
            _lastHeartbeatAt = now;
            ServerTimeOffsetMs = serverTimeMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            LastError = null;
            int resent = _pending.Count;
            foreach (var pending in _pending)
            {
                pending.SentAt = double.NaN;
                SendPending(pending);
            }
            _log(LogType.Log, $"[Net] Connected to {Url} ({(resumed ? "session resumed" : "new session")}{(resent > 0 ? $", {resent} request(s) sent" : "")}).");
            SetState(ConnectionState.Connected);
        }

        // ---- 连接的建立和丢失 ----

        void StartAttempt()
        {
            _handshaking = true;
            _handshakeSent = false;
            _attemptStartedAt = _now();
            _checkDeadline = double.NaN;
            try
            {
                _socket = _openSocket(Url);
            }
            catch (Exception e)
            {
                _socket = null;
                OnAttemptFailed($"cannot open {Url}: {e.Message}", _now());
            }
        }

        void OnAttemptFailed(string reason, double now)
        {
            RetireSocket(graceful: false);
            if (LastError != reason) _log(LogType.Warning, $"[Net] Connecting to {Url} failed: {reason}");
            LastError = reason;
            if (now - _lostAt >= _settings.GiveUpSeconds)
            {
                GiveUp(reason);
                return;
            }
            var delays = _settings.ReconnectDelays;
            float delay = delays == null || delays.Count == 0 ? 1f : delays[Math.Min(_attempt, delays.Count - 1)];
            _attempt++;
            _nextAttemptAt = now + delay;
        }

        void OnLost(string reason, double now)
        {
            _log(LogType.Warning, $"[Net] Connection lost: {reason}");
            LastError = reason;
            RetireSocket(graceful: false);
            if (_token == null)
            {
                EndSession(ConnectionEndReason.ConnectFailed, ConnectionKickReason.Unspecified, reason);
                return;
            }
            _lostAt = now;
            _attempt = 0;
            SetState(ConnectionState.Reconnecting);
            StartAttempt();
        }

        void GiveUp(string reason)
        {
            _nextAttemptAt = double.NaN;
            SetState(ConnectionState.Disconnected);
            if (_token == null)
            {
                End(ConnectionEndReason.ConnectFailed, ConnectionKickReason.Unspecified, reason);
                FailPending($"could not connect: {reason}");
            }
            else
            {
                _log(LogType.Warning, $"[Net] Gave up reconnecting after {_settings.GiveUpSeconds} s; {_pending.Count} request(s) kept for a retry.");
                End(ConnectionEndReason.GaveUp, ConnectionKickReason.Unspecified, reason);
            }
        }

        /// <summary>会话结束（被踢、需要更新、会话过期、第一次连不上）：断开、忘掉会话、排着的请求按失败处理、发 ConnectionEndedEvent。</summary>
        void EndSession(ConnectionEndReason reason, ConnectionKickReason kickReason, string detail)
        {
            SessionEpoch++;
            RetireSocket(graceful: true);
            _token = null;
            _nextAttemptAt = double.NaN;
            SetState(ConnectionState.Disconnected);
            // 先发连接结束的事件、再让排着的请求失败：业务服务据此知道是"要更新""被踢"还是普通的断线。
            End(reason, kickReason, detail);
            FailPending($"connection ended: {reason}{(reason == ConnectionEndReason.Kicked ? $" ({kickReason})" : "")}");
        }

        // ---- 工具 ----

        void SendPending(PendingRequest pending)
        {
            if (_socket != null && _socket.Send(pending.Bytes)) pending.SentAt = _now();
        }

        void SendHeartbeat(double now)
        {
            _lastHeartbeatAt = now;
            _socket?.Send(Envelope.Encode(_registry, 0, new Heartbeat { ClientTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        }

        void FailPending(string detail)
        {
            if (_pending.Count == 0) return;
            var failed = _pending.ToArray();
            _pending.Clear();
            foreach (var pending in failed)
                Dispatch(new RequestError { Code = RequestErrorCode.ConnectionLost, Message = detail }, pending.Id);
        }

        void Dispatch(IMessage message, uint requestId)
        {
            if (!_handlers.TryGetValue(message.GetType(), out var list) || list.Count == 0)
            {
                _log(LogType.Log, $"[Net] No handler for {message.Descriptor.Name} (request {requestId}).");
                return;
            }
            // 处理函数里可能增删订阅：先抄一份再调。抄进复用的缓冲（每条消息不分配）；处理函数里又分发（嵌套）时临时抄一份。
            bool nested = _dispatching;
            var snapshot = nested ? new List<Action<IMessage, uint>>(list) : _dispatchBuffer;
            if (!nested)
            {
                snapshot.Clear();
                snapshot.AddRange(list);
            }
            _dispatching = true;
            try
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    try
                    {
                        snapshot[i](message, requestId);
                    }
                    catch (Exception e)
                    {
                        _log(LogType.Error, $"[Net] Handler for {message.Descriptor.Name} threw: {e}");
                    }
                }
            }
            finally
            {
                _dispatching = nested;
                if (!nested) snapshot.Clear();
            }
        }

        /// <summary>这个编号的请求在等回复的列表里的位置，不在为 -1（按编号找，不用 FindIndex 的闭包：每条回复都要找一次）。</summary>
        int PendingIndex(uint requestId)
        {
            for (int i = 0; i < _pending.Count; i++)
                if (_pending[i].Id == requestId) return i;
            return -1;
        }

        /// <summary>不再用这条连接：正常关的发关闭帧、等它关好（最多 2 秒）再释放；不正常的直接释放。</summary>
        void RetireSocket(bool graceful)
        {
            _handshaking = false;
            var socket = _socket;
            _socket = null;
            if (socket == null) return;
            if (graceful && socket.State == WebSocketState.Open)
            {
                socket.Close();
                _retiring.Add(new Retiring { Socket = socket, Deadline = _now() + RetireSeconds });
            }
            else
            {
                socket.Dispose();
            }
        }

        void TickRetiring(double now)
        {
            for (int i = _retiring.Count - 1; i >= 0; i--)
            {
                var retiring = _retiring[i];
                while (retiring.Socket.TryReceive(out _)) { } // 关的过程中收到的不管
                if (retiring.Socket.State != WebSocketState.Closed && now < retiring.Deadline) continue;
                retiring.Socket.Dispose();
                _retiring.RemoveAt(i);
            }
        }

        void SetState(ConnectionState state)
        {
            if (State == state) return;
            var previous = State;
            State = state;
            _bus.Publish(new ConnectionStateChangedEvent(state, previous));
        }

        void End(ConnectionEndReason reason, ConnectionKickReason kickReason, string detail)
        {
            var e = new ConnectionEndedEvent(reason, kickReason, detail);
            if (reason == ConnectionEndReason.ClosedByClient) _log(LogType.Log, $"[Net] Connection ended: {e}");
            else _log(LogType.Warning, $"[Net] Connection ended: {e}");
            _bus.Publish(e);
        }

        static ConnectionKickReason ToKickReason(KickReason reason) => reason switch
        {
            KickReason.LoggedInElsewhere => ConnectionKickReason.LoggedInElsewhere,
            KickReason.ServerMaintenance => ConnectionKickReason.ServerMaintenance,
            KickReason.ProtocolError => ConnectionKickReason.ProtocolError,
            KickReason.ByDeveloper => ConnectionKickReason.ByDeveloper,
            _ => ConnectionKickReason.Unspecified,
        };

        /// <summary>立刻断开、不发事件（退出应用、测试清理用）。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _socket?.Dispose();
            _socket = null;
            foreach (var retiring in _retiring) retiring.Socket.Dispose();
            _retiring.Clear();
        }

        sealed class Subscription : IDisposable
        {
            Action _dispose;

            public Subscription(Action dispose) => _dispose = dispose;

            public void Dispose()
            {
                _dispose?.Invoke();
                _dispose = null;
            }
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发用：直接断开（不发关闭帧），模拟网络断了，走重连。</summary>
        public void DevDropConnection()
        {
            if (State == ConnectionState.Connected) OnLost("dev: connection dropped", _now());
        }

        /// <summary>开发用：下一条回复当作没收到（请求超时后重连、重发，服务器回原来的结果）。</summary>
        public void DevIgnoreNextReply() => _devIgnoreNextReply = true;

        /// <summary>
        /// 开发用：给服务器发开发指令（DevCommand，开发模式的服务器才认：echo、info、kick、drop、expire、stall 秒数，以及拨时间、改成长和签到、让下一次登录超时或被拒这些，全部指令见服务器仓库的 SERVER_GUIDE.md），结果回调 onReply(成功, 说明)。
        /// 没连着时会先连。返回请求编号。
        /// </summary>
        public uint DevServerCommand(string name, Action<bool, string> onReply, params string[] args)
        {
            var command = new DevCommand { Name = name };
            if (args != null) command.Args.Add(args);
            uint id = 0;
            IDisposable replies = null, errors = null;
            replies = On<DevCommandReply>((reply, requestId) =>
            {
                if (requestId != id) return;
                replies.Dispose();
                errors.Dispose();
                onReply?.Invoke(reply.Ok, reply.Message);
            });
            errors = On<RequestError>((error, requestId) =>
            {
                if (requestId != id) return;
                replies.Dispose();
                errors.Dispose();
                onReply?.Invoke(false, $"{error.Code}: {error.Message}");
            });
            id = Send(command);
            return id;
        }

        /// <summary>开发用：一段状态说明（开发者面板显示）。</summary>
        public string DevDescribe() =>
            $"{State}, {Url}\nsession: {(HasSession ? "yes" : "no")}, pending requests: {PendingCount}, next request id: {_nextRequestId}\n" +
            $"last heartbeat round trip: {(LastRoundTripMs < 0 ? "-" : $"{LastRoundTripMs:F0} ms")}, server time offset: {ServerTimeOffsetMs} ms\n" +
            $"last error: {LastError ?? "-"}";
#endif
    }
}
