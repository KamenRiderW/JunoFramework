using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 游戏服务器的业务核心。**只在一个线程上调用**（宿主的逻辑线程；单机版是客户端的主线程），所以业务代码不用加锁。
    /// 宿主在连接建立、收到消息、连接断开时调 OnConnected / OnMessage / OnDisconnected，定时调 Tick；要发的消息、要关的连接走 IConnectionSink。
    /// - 连接控制的消息（请求编号 0）：Hello 建会话、给令牌；Resume 用令牌把会话接到新连接上（会话没了回"过期"）。
    ///   只接受和自己相同的协议版本（ProtocolFiles.Version）：客户端旧回"需要更新"，客户端新（服务器还没更新）回"服务器维护中"，然后断开；
    ///   Heartbeat 回 HeartbeatReply。还没握手就发别的、数据坏了、请求编号用错了：踢掉（Kicked PROTOCOL_ERROR）。
    /// - 业务请求（请求编号从 1 起）：按消息类型分给 Handle 注册的处理函数，回复带同样的编号。编号不大于处理过的最大编号的是重发：
    ///   有缓存的回复就原样再发一次，不再处理。没人处理的回 RequestError UNKNOWN_REQUEST；处理函数（含开发指令）抛异常回 SERVER_ERROR，
    ///   并让 Journal 撤销它已经改在内存里的数值（Rollback）；撤销本身也失败时内存里的数值不可信，踢掉这个会话（重新登录时从存储读）。
    /// - 等外部结果再回复（RequestContext.ReplyAfter）：结果排回逻辑线程（Scheduler）再交给第二段，之后和普通请求一样记去重、保存、
    ///   发到会话当时的连接。等的期间这个会话后面的请求排着（按编号的顺序，最多 ReplyCacheSize − 1 个，多了按协议错误踢掉：在等的和排着的回复要都放得进去重的缓存，
    ///  断线时一起处理完、客户端重发时才都拿得到）；在等的、排着的请求被重发时不再收。
    ///   最多等 ExternalWaitSeconds 秒，到了按超时交给第二段；等的时候断线照常（结果留着，恢复会话后重发拿缓存）；会话没了时结果丢掉。
    /// - 找卡顿用：业务核心记着现在在做什么（处理哪个会话的哪个请求、第几段），宿主发现逻辑线程上一件事做得太久时
    ///   用 DescribeActivity 打进日志（ClearActivity 在每件事开始前清掉）。
    /// - Tick：这么久（HeartbeatTimeoutSeconds）没收到消息的连接断开；断线太久（SessionKeepSeconds）的会话删掉；等外部结果到时限的按超时处理；
    ///   最后看业务时间到没到模块登记的切换时刻（Time.Check，比一个数）。
    /// - 业务时间（Time = ServerTime）：时钟 + 开发偏移。请求里的 context.NowMs、握手 / 恢复会话 / 心跳回复里的 ServerTimeMs 都是它；
    ///   框架自己的计时（心跳超时、会话保留、令牌、stall、等外部结果的时限、delay）用真的时钟，拨时间不会把连接都断掉。
    /// - 开发指令（DevCommand，DevMode 才认）：echo、kick（踢掉自己）、drop（断开连接、不踢，测重连）、stall 秒数（这段时间这个会话什么都不回，重连也不回，测超时；别的会话照常）、
    ///   delay 毫秒（这个会话的回复晚一点发，0 关掉）、expire（删掉会话再断开，测"会话过期"）、info、
    ///   next-external slow 毫秒 | fail | hang | off（这个会话下一次外部调用的结果晚一点交 / 当成出错 / 不管它一直等到时限）、
    ///   time / time-skip 秒数 / time-to-switch 秒数 / time-reset（拨全服的业务时间，ServerTime）；模块还可以加自己的（HandleDev）。
    /// </summary>
    public sealed class GameLogic
    {
        sealed class Connection
        {
            public long Id;
            public string Remote;
            public long LastReceivedMs;
            public Session Session;
            public bool Closing;
        }

        readonly LogicOptions _options;
        readonly IConnectionSink _sink;
        readonly IClock _clock;
        readonly ILogicLog _log;
        readonly SessionTokens _tokens;
        readonly MessageRegistry _registry = ProtocolFiles.Registry;
        readonly Dictionary<long, Connection> _connections = new Dictionary<long, Connection>();
        readonly Dictionary<string, Session> _sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
        readonly Dictionary<Type, Func<RequestContext, IMessage, IMessage>> _handlers = new Dictionary<Type, Func<RequestContext, IMessage, IMessage>>();
        readonly Dictionary<string, Func<RequestContext, IList<string>, DevCommandReply>> _devCommands =
            new Dictionary<string, Func<RequestContext, IList<string>, DevCommandReply>>(StringComparer.Ordinal);
        // 被踢、开发指令 expire 删掉的会话 → 到这个时间为止它的令牌可能还有效：这期间不按令牌恢复（只在内存里，服务器重启后就没了）
        readonly Dictionary<string, long> _endedSessions = new Dictionary<string, long>(StringComparer.Ordinal);
        long _nextEndedPruneMs;
        readonly List<(long connectionId, byte[] bytes, long dueMs, Action after)> _delayed = new List<(long, byte[], long, Action)>();
        readonly HashSet<Session> _waiting = new HashSet<Session>();
        readonly List<Connection> _silentScratch = new List<Connection>(); // Tick 里复用（每 100 毫秒一次，不分配）
        readonly List<Session> _expiredScratch = new List<Session>();
        int _runningExternalCalls;

        // 现在在做什么（找卡顿用，只在逻辑线程上读写；记字段不拼字符串，平时不分配）
        string _activity;
        Session _activitySession;
        uint _activityRequestId;
        string _activityName;

        public GameLogic(LogicOptions options, IConnectionSink sink, IClock clock, ILogicLog log)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _tokens = new SessionTokens(options.TokenKey, options.TokenLifetimeHours);
            Time = new ServerTime(clock, options, log);
        }

        /// <summary>业务时间：换天、模块登记的切换时刻、拨时间的开发指令。</summary>
        public ServerTime Time { get; }

        public int ConnectionCount => _connections.Count;

        public int SessionCount => _sessions.Count;

        /// <summary>记着的"被踢的会话"（令牌还没过期、不能凭它恢复的）有几个（测试用）。</summary>
        public int EndedSessionCount => _endedSessions.Count;

        public IEnumerable<Session> Sessions => _sessions.Values;

        public LogicOptions Options => _options;

        /// <summary>把外部调用的结果排回逻辑线程用（宿主设；没设时请求不能等外部结果，ReplyAfter 抛异常）。</summary>
        public ILogicScheduler Scheduler { get; set; }

        /// <summary>在等外部结果的会话有几个（测试用）。</summary>
        public int WaitingCount => _waiting.Count;

        /// <summary>发起了、结果还没排回逻辑线程的外部调用有几个（含会话已经没了、结果会被丢掉的；测试等它们用）。</summary>
        public int RunningExternalCalls => _runningExternalCalls;

        /// <summary>请求处理完以后的保存（玩家模块）；null 时不保存（只有内存里的去重）。</summary>
        public IRequestJournal Journal { get; set; }

        /// <summary>
        /// 服务器重启后（或会话已经从内存里删掉）恢复会话：令牌有效、带着玩家号、内存里没有这个会话时调 RestoreSession(会话号, 玩家号)，
        /// 返回恢复好的会话（用 CreateSession 建、LoadReplies 恢复去重的记录），不能恢复时返回 null（客户端收到"过期"）。
        /// </summary>
        public Func<string, long, Session> RestoreSession { get; set; }

        /// <summary>会话接上了新连接（恢复会话之后；玩家模块推全量）。</summary>
        public event Action<Session> SessionResumed;

        /// <summary>
        /// 重发的请求回了缓存的原回复之后。原回复里带的是当时的数值，可能比恢复会话时推的全量旧
        /// （回复丢了之后又有一次不靠回复送达的变化，比如开发指令、以后的邮件和定时奖励）；玩家模块在这里再推一次全量，客户端最后看到的是最新的。
        /// </summary>
        public event Action<Session> ReplyReplayed;

        /// <summary>会话没了（被踢、断线太久、开发指令删的）。</summary>
        public event Action<Session> SessionRemoved;

        /// <summary>给恢复会话用：建一个会话对象（RestoreSession 返回后由业务核心放进来）。</summary>
        public Session CreateSession(string id) => new Session(id, _clock.NowMs);

        /// <summary>会话登录了这个玩家：之后发的令牌带着玩家号，现在就推一个新的令牌（客户端以后恢复会话用它）。</summary>
        public void SetPlayer(Session session, long playerId)
        {
            session.PlayerId = playerId;
            if (session.ConnectionId is long id && _connections.TryGetValue(id, out var connection))
                Send(connection, 0, new SessionToken { SessionToken_ = _tokens.Create(session.Id, playerId, _clock.NowMs) });
        }

        /// <summary>模块加开发指令（DevCommand 的 name；开发模式才认）。</summary>
        public void HandleDev(string name, Func<RequestContext, IList<string>, DevCommandReply> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _devCommands.Add(name, handler);
        }

        /// <summary>注册一种业务请求的处理函数：返回回复（带同样的请求编号发回去）。同一种请求只能有一个处理函数。</summary>
        public void Handle<TRequest>(Func<RequestContext, TRequest, IMessage> handler) where TRequest : class, IMessage
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!_registry.TryGetId(typeof(TRequest), out _)) throw new ArgumentException($"{typeof(TRequest).Name} has no msg_id, so it cannot be a request.");
            if (_handlers.ContainsKey(typeof(TRequest))) throw new InvalidOperationException($"{typeof(TRequest).Name} already has a handler.");
            _handlers.Add(typeof(TRequest), (context, message) => handler(context, (TRequest)message));
        }

        // ---- 宿主调用 ----

        public void OnConnected(long connectionId, string remote)
        {
            Note("a new connection");
            _connections[connectionId] = new Connection { Id = connectionId, Remote = remote, LastReceivedMs = _clock.NowMs };
        }

        public void OnDisconnected(long connectionId, string reason)
        {
            Note("a closed connection");
            if (!_connections.TryGetValue(connectionId, out var connection)) return;
            _connections.Remove(connectionId);
            var session = connection.Session;
            if (session == null || session.ConnectionId != connectionId) return;
            session.ConnectionId = null;
            session.DisconnectedAtMs = _clock.NowMs;
            _log.Info($"[Net] session {session} lost its connection ({connection.Remote}: {reason}); kept for {_options.SessionKeepSeconds} s");
        }

        public void OnMessage(long connectionId, byte[] data)
        {
            Note("a message");
            if (!_connections.TryGetValue(connectionId, out var connection) || connection.Closing) return;
            long now = _clock.NowMs;
            connection.LastReceivedMs = now;
            if (!Envelope.TryDecode(_registry, data, out _, out uint requestId, out IMessage body, out string error))
            {
                Kick(connection, KickReason.ProtocolError, $"bad message: {error}");
                return;
            }
            Note("a message", connection.Session, requestId, body.Descriptor.Name);
            if (connection.Session != null && now < connection.Session.StallUntilMs) return; // 开发指令 stall：对这个会话当作服务器卡住，什么都不回

            switch (body)
            {
                case Heartbeat heartbeat:
                    Send(connection, 0, new HeartbeatReply { ClientTimeMs = heartbeat.ClientTimeMs, ServerTimeMs = Time.NowMs, Payload = heartbeat.Payload });
                    return;
                case Hello hello:
                    OnHello(connection, hello, now);
                    return;
                case Resume resume:
                    OnResume(connection, resume, now);
                    return;
            }
            if (connection.Session == null)
            {
                Kick(connection, KickReason.ProtocolError, $"{body.Descriptor.Name} before Hello / Resume");
                return;
            }
            if (requestId == 0)
            {
                Kick(connection, KickReason.ProtocolError, $"{body.Descriptor.Name} with request id 0 (only connection messages use 0)");
                return;
            }
            OnRequest(connection, connection.Session, requestId, body, now);
        }

        /// <summary>
        /// 定时调（宿主每 100 毫秒左右一次）：发到时间的延迟回复（开发指令 delay），断开心跳超时的连接，删掉断线太久的会话，清掉令牌已经过期的"被踢的会话"。
        /// 平时什么都不分配：用到闭包的放在单独的方法里（闭包捕获的变量在它所在的方法一开始就分配），挑出来的放复用的列表。
        /// </summary>
        public void Tick()
        {
            Note("the tick");
            long now = _clock.NowMs;
            if (_delayed.Count > 0) SendDelayed(now);
            long silentLimit = _options.HeartbeatTimeoutSeconds * 1000L;
            foreach (var connection in _connections.Values)
                if (!connection.Closing && now - connection.LastReceivedMs > silentLimit) _silentScratch.Add(connection);
            if (_silentScratch.Count > 0)
            {
                try
                {
                    foreach (var connection in _silentScratch)
                    {
                        _log.Info($"[Net] {connection.Remote}: nothing received for {(now - connection.LastReceivedMs) / 1000} s, closing");
                        Close(connection, "heartbeat timeout");
                    }
                }
                finally
                {
                    _silentScratch.Clear();
                }
            }
            long keepLimit = _options.SessionKeepSeconds * 1000L;
            foreach (var session in _sessions.Values)
                if (!session.IsConnected && now - session.DisconnectedAtMs > keepLimit) _expiredScratch.Add(session);
            if (_expiredScratch.Count > 0)
            {
                try
                {
                    foreach (var session in _expiredScratch)
                    {
                        RemoveSession(session); // 登录了的还能凭令牌恢复（RestoreSession）
                        _log.Info($"[Net] session {session} dropped (disconnected for {(now - session.DisconnectedAtMs) / 1000} s)");
                    }
                }
                finally
                {
                    _expiredScratch.Clear();
                }
            }
            if (_waiting.Count > 0)
            {
                foreach (var session in _waiting.ToList())
                {
                    var pending = session.Waiting;
                    if (pending == null) continue;
                    if (pending.Held && now >= pending.StartedMs + pending.DevSlowMs && now < pending.DeadlineMs) FinishWait(session, pending, false, null, now);
                    else if (now >= pending.DeadlineMs) FinishWait(session, pending, true, null, now);
                }
            }
            if (_endedSessions.Count > 0 && now >= _nextEndedPruneMs) PruneEndedSessions(now);
            Time.Check(); // 没到时只比一个数；到了时推全量（卡顿警告里算在 "the tick" 里）
        }

        void SendDelayed(long now)
        {
            var due = _delayed.Where(d => d.dueMs <= now).ToList();
            _delayed.RemoveAll(d => d.dueMs <= now);
            foreach (var (connectionId, bytes, _, after) in due)
            {
                if (!_connections.ContainsKey(connectionId)) continue; // 连接已经断了：客户端重连后重发，会拿到缓存的回复
                _sink.Send(connectionId, bytes);
                after?.Invoke();
            }
        }

        void PruneEndedSessions(long now)
        {
            _nextEndedPruneMs = now + 60_000;
            foreach (string id in _endedSessions.Where(e => e.Value < now).Select(e => e.Key).ToList()) _endedSessions.Remove(id);
        }

        // ---- 给业务模块用 ----

        /// <summary>主动推送（请求编号 0）。会话没连着时丢掉：客户端重连后会拿到全量同步。</summary>
        public void Push(Session session, IMessage message)
        {
            if (session?.ConnectionId is long id && _connections.TryGetValue(id, out var connection)) Send(connection, 0, message);
        }

        /// <summary>
        /// 踢掉一个会话：发 Kicked、断开、删掉会话（客户端不会再重连）。令牌到期之前也不能再凭它恢复这个会话
        /// （只记在内存里；服务器重启后，登录了的会话照样能凭令牌恢复，除非这个玩家已经在别处登录过）。
        /// </summary>
        public void Kick(Session session, KickReason reason, string detail)
        {
            if (session == null) return;
            if (session.ConnectionId is long id && _connections.TryGetValue(id, out var connection))
            {
                Kick(connection, reason, detail);
                return;
            }
            EndSession(session);
            _log.Info($"[Net] session {session} removed ({reason}: {detail})");
        }

        /// <summary>踢掉所有连着的会话（服务器关闭前，原因"维护"）。</summary>
        public void KickAll(KickReason reason, string detail)
        {
            Note("kicking everyone");
            foreach (var connection in _connections.Values.Where(c => !c.Closing).ToList()) Kick(connection, reason, detail);
        }

        // ---- 连接控制 ----

        void OnHello(Connection connection, Hello hello, long now)
        {
            if (connection.Session != null)
            {
                Kick(connection, KickReason.ProtocolError, "Hello on a connection that already has a session");
                return;
            }
            if (hello.ProtocolVersion != ProtocolFiles.Version)
            {
                bool older = hello.ProtocolVersion < ProtocolFiles.Version;
                _log.Info($"[Net] {connection.Remote}: protocol {hello.ProtocolVersion}, this server {ProtocolFiles.Version}: {VersionMismatch(older)} (client {hello.ClientVersion}, {hello.Platform})");
                Send(connection, 0, new HelloReply
                {
                    Result = older ? HelloResult.NeedUpdate : HelloResult.ServerMaintenance,
                    ServerTimeMs = Time.NowMs,
                    ServerProtocolVersion = ProtocolFiles.Version,
                });
                Close(connection, VersionMismatch(older));
                return;
            }
            var session = new Session(SessionTokens.NewSessionId(), now);
            _sessions.Add(session.Id, session);
            Bind(connection, session);
            Send(connection, 0, new HelloReply
            {
                Result = HelloResult.Ok,
                SessionToken = _tokens.Create(session.Id, 0, now),
                ServerTimeMs = Time.NowMs,
                ServerProtocolVersion = ProtocolFiles.Version,
            });
            _log.Info($"[Net] {connection.Remote}: new session {session} (protocol {hello.ProtocolVersion}, client {hello.ClientVersion}, {hello.Platform})");
        }

        void OnResume(Connection connection, Resume resume, long now)
        {
            if (resume.ProtocolVersion != ProtocolFiles.Version)
            {
                bool older = resume.ProtocolVersion < ProtocolFiles.Version;
                _log.Info($"[Net] {connection.Remote}: resume with protocol {resume.ProtocolVersion}, this server {ProtocolFiles.Version}: {VersionMismatch(older)}");
                Send(connection, 0, new ResumeReply { Result = older ? ResumeResult.NeedUpdate : ResumeResult.ServerMaintenance, ServerTimeMs = Time.NowMs });
                Close(connection, VersionMismatch(older));
                return;
            }
            Session session = null;
            bool valid = _tokens.TryRead(resume.SessionToken, now, out string sessionId, out long playerId);
            if (valid && !_sessions.TryGetValue(sessionId, out session) && playerId != 0 && RestoreSession != null && !_endedSessions.ContainsKey(sessionId))
            {
                session = RestoreSession(sessionId, playerId);
                if (session != null)
                {
                    session.PlayerId = playerId;
                    _sessions.Add(session.Id, session);
                    _log.Info($"[Net] {connection.Remote}: restored session {session} of player {playerId} (last request {session.LastRequestId})");
                }
            }
            if (!valid || session == null)
            {
                _log.Info($"[Net] {connection.Remote}: resume refused (token invalid or expired, or the session is gone)");
                Send(connection, 0, new ResumeReply { Result = ResumeResult.Expired, ServerTimeMs = Time.NowMs });
                return;
            }
            if (now < session.StallUntilMs) return; // 被开发指令 stall 卡住的会话：重连也不回
            if (connection.Session != null && connection.Session != session)
            {
                Kick(connection, KickReason.ProtocolError, "Resume of another session on a connection that already has one");
                return;
            }
            if (session.ConnectionId is long old && old != connection.Id && _connections.TryGetValue(old, out var oldConnection))
            {
                oldConnection.Session = null;
                Close(oldConnection, "session resumed on another connection");
            }
            Bind(connection, session);
            Send(connection, 0, new ResumeReply
            {
                Result = ResumeResult.Ok,
                SessionToken = _tokens.Create(session.Id, session.PlayerId, now),
                ServerTimeMs = Time.NowMs,
                LastRequestId = session.LastRequestId,
            });
            _log.Info($"[Net] {connection.Remote}: resumed session {session} (last request {session.LastRequestId})");
            SessionResumed?.Invoke(session);
        }

        void Bind(Connection connection, Session session)
        {
            connection.Session = session;
            session.ConnectionId = connection.Id;
            session.DisconnectedAtMs = 0;
        }

        // ---- 业务请求 ----

        void OnRequest(Connection connection, Session session, uint requestId, IMessage body, long now)
        {
            if (requestId <= session.LastRequestId)
            {
                if (session.TryGetReply(requestId, out byte[] cached))
                {
                    _sink.Send(connection.Id, cached);
                    _log.Info($"[Net] session {session}: request {requestId} ({body.Descriptor.Name}) was already handled, sent the same reply again");
                    ReplyReplayed?.Invoke(session);
                }
                else
                {
                    _log.Warn($"[Net] session {session}: request {requestId} ({body.Descriptor.Name}) was already handled and its reply is no longer kept; ignored");
                }
                return;
            }
            if (requestId <= session.LastAcceptedRequestId)
            {
                // 在等外部结果、或者排着：结果出来时发到会话当时的连接
                _log.Info($"[Net] session {session}: request {requestId} ({body.Descriptor.Name}) is already waiting or queued; its reply is sent when it is done");
                return;
            }
            if (session.Waiting != null || session.Queued.Count > 0)
            {
                // 在等的和排着的回复要都放得进去重的缓存（ReplyCacheSize 条）：断线时它们一起处理完，客户端重发时才都拿得到
                int queueLimit = _options.ReplyCacheSize - 1;
                if (session.Queued.Count >= queueLimit)
                {
                    Kick(connection, KickReason.ProtocolError, $"more than {queueLimit} requests queued behind request {session.Waiting?.RequestId} that waits for an external result");
                    return;
                }
                session.LastAcceptedRequestId = requestId;
                session.Queued.Enqueue((requestId, body));
                _log.Info($"[Net] session {session}: request {requestId} ({body.Descriptor.Name}) queued behind request {session.Waiting?.RequestId}");
                return;
            }
            session.LastAcceptedRequestId = requestId;
            Process(session, requestId, body, now, false);
        }

        /// <summary>处理一个收下的请求：调处理函数，当场回复或者开始等外部结果。queued：排过队的（回复的发送和等过外部结果的一样）。</summary>
        void Process(Session session, uint requestId, IMessage body, long now, bool queued)
        {
            Note(queued ? "a queued request" : "a request", session, requestId, body.Descriptor.Name);
            var context = new RequestContext(this, session, requestId, Time.NowMs);
            IMessage reply;
            try
            {
                if (body is DevCommand command)
                    reply = OnDevCommand(CurrentConnection(session), context, command);
                else if (!_handlers.TryGetValue(body.GetType(), out var handler))
                    reply = new RequestError { Code = RequestErrorCode.UnknownRequest, Message = $"the server does not handle {body.Descriptor.FullName}" };
                else
                {
                    reply = handler(context, body);
                    CheckHandlerResult(context, reply);
                }
            }
            catch (Exception e)
            {
                _log.Error($"[Net] session {session}: request {requestId} ({body.Descriptor.Name}) failed: {e}");
                reply = new RequestError { Code = RequestErrorCode.ServerError, Message = e.Message };
                context.NoReply = false;
                context.AfterReply = null;
                context.Pending = null;
                if (!RollbackOrKick(session, requestId)) return; // 处理到一半的改动不能留在内存里（下一个请求保存时会一起存进去）
            }
            if (context.Pending != null)
            {
                StartWaiting(session, requestId, body.Descriptor.Name, context.Pending, now);
                return;
            }
            Complete(session, requestId, body.Descriptor.Name, context, reply, now, queued);
        }

        static void CheckHandlerResult(RequestContext context, IMessage reply)
        {
            if (context.Pending != null)
            {
                if (reply != null) throw new InvalidOperationException("the handler both waits for an external result and returns a reply (return context.ReplyAfter(...) itself)");
            }
            else if (reply == null && !context.NoReply) throw new InvalidOperationException("the handler returned no reply");
        }

        /// <summary>
        /// 有了回复：记去重、保存、发到会话当时的连接。deferred：等过外部结果或者排过队的——没连着时只记着（客户端恢复会话后重发时拿缓存），
        /// 会话被开发指令 stall 卡着时也不发。
        /// </summary>
        void Complete(Session session, uint requestId, string name, RequestContext context, IMessage reply, long now, bool deferred)
        {
            if (context.NoReply)
            {
                _log.Info($"[Net] session {session}: request {requestId} ({name}) deliberately not answered");
                RecomputeAccepted(session); // 当作没收到：重发时照常处理
                return;
            }
            byte[] bytes = Envelope.Encode(_registry, requestId, reply);
            uint previous = session.LastRequestId;
            session.Remember(requestId, bytes, _options.ReplyCacheSize);
            session.LastRequestId = requestId;
            if (Journal != null && !(reply is RequestError))
            {
                try
                {
                    Journal.Commit(session, requestId);
                }
                catch (Exception e)
                {
                    _log.Error($"[Net] session {session}: saving request {requestId} ({name}) failed: {e}");
                    session.Forget(requestId);
                    session.LastRequestId = previous;
                    RecomputeAccepted(session);
                    if (!RollbackOrKick(session, requestId)) return;
                    bytes = Envelope.Encode(_registry, requestId, new RequestError { Code = RequestErrorCode.ServerError, Message = "the server could not save the result" });
                    context.AfterReply = null;
                }
            }
            var connection = CurrentConnection(session);
            if (connection == null || deferred && now < session.StallUntilMs)
            {
                if (deferred) _log.Info($"[Net] session {session}: reply to request {requestId} ({name}) is kept for when the client resends it (not connected now)");
                context.AfterReply?.Invoke();
                return;
            }
            if (session.DelayRepliesMs > 0)
            {
                _delayed.Add((connection.Id, bytes, now + session.DelayRepliesMs, context.AfterReply));
                return;
            }
            _sink.Send(connection.Id, bytes);
            context.AfterReply?.Invoke();
        }

        // ---- 等外部结果 ----

        void StartWaiting(Session session, uint requestId, string name, PendingExternal pending, long now)
        {
            pending.RequestId = requestId;
            pending.Name = name;
            pending.StartedMs = now;
            pending.DeadlineMs = now + _options.ExternalWaitSeconds * 1000L;
            pending.Dev = session.NextExternal;
            pending.DevSlowMs = session.NextExternalSlowMs;
            session.NextExternal = ExternalDevMode.None;
            session.Waiting = pending;
            _waiting.Add(session);
            _runningExternalCalls++;
            string dev = pending.Dev == ExternalDevMode.None ? "" : $" (dev: {pending.Dev}{(pending.Dev == ExternalDevMode.Slow ? $" {pending.DevSlowMs} ms" : "")})";
            _log.Info($"[Net] session {session}: request {requestId} ({name}) waits for an external result (up to {_options.ExternalWaitSeconds} s){dev}");
            var scheduler = Scheduler;
            Task task = pending.Start();
            // 结果一律排回逻辑线程（当场完成的也一样），不在完成它的线程上碰业务数据
            task.ContinueWith(_ => scheduler.Post(() => OnExternalDone(session, pending)), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>外部调用的结果排回了逻辑线程。</summary>
        void OnExternalDone(Session session, PendingExternal pending)
        {
            Note("an external result", session, pending.RequestId, pending.Name);
            if (!pending.Reported)
            {
                pending.Reported = true;
                _runningExternalCalls--;
            }
            if (pending.Finished) return; // 已经超时，或者会话没了
            long now = _clock.NowMs;
            switch (pending.Dev)
            {
                case ExternalDevMode.Hang:
                    _log.Info($"[Dev] session {session}: ignoring the external result of request {pending.RequestId} ({pending.Name}); waiting until the time limit");
                    return;
                case ExternalDevMode.Fail:
                    FinishWait(session, pending, false, new InvalidOperationException("simulated external failure (dev command next-external fail)"), now);
                    return;
                case ExternalDevMode.Slow when now < pending.StartedMs + pending.DevSlowMs:
                    pending.Held = true; // Tick 到时间再交
                    return;
                default:
                    FinishWait(session, pending, false, null, now);
                    return;
            }
        }

        /// <summary>等完了（结果回来、超时）：交给第二段、回复，再按顺序处理排着的请求。</summary>
        void FinishWait(Session session, PendingExternal pending, bool timedOut, Exception forcedError, long now)
        {
            Note("the second stage of a request", session, pending.RequestId, pending.Name);
            pending.Finished = true;
            session.Waiting = null;
            _waiting.Remove(session);
            if (timedOut)
            {
                pending.Cancel();
                _log.Warn($"[Net] session {session}: request {pending.RequestId} ({pending.Name}) got no external result within {_options.ExternalWaitSeconds} s");
            }
            else _log.Info($"[Net] session {session}: request {pending.RequestId} ({pending.Name}) got its external result after {now - pending.StartedMs} ms");

            var context = new RequestContext(this, session, pending.RequestId, Time.NowMs);
            IMessage reply;
            try
            {
                reply = pending.Then(context, timedOut, forcedError);
                CheckHandlerResult(context, reply);
            }
            catch (Exception e)
            {
                _log.Error($"[Net] session {session}: request {pending.RequestId} ({pending.Name}) failed after its external result: {e}");
                reply = new RequestError { Code = RequestErrorCode.ServerError, Message = e.Message };
                context.NoReply = false;
                context.AfterReply = null;
                context.Pending = null;
                if (!RollbackOrKick(session, pending.RequestId)) return;
            }
            if (context.Pending != null)
            {
                StartWaiting(session, pending.RequestId, pending.Name, context.Pending, now); // 接着等下一个外部结果
                return;
            }
            Complete(session, pending.RequestId, pending.Name, context, reply, now, true);
            while (session.Waiting == null && session.Queued.Count > 0 && !session.Ended)
            {
                var (requestId, body) = session.Queued.Dequeue();
                Process(session, requestId, body, now, true);
            }
        }

        /// <summary>收下的最大编号重新算（有请求当作没收到时）：处理过的、在等的、排着的里最大的。</summary>
        static void RecomputeAccepted(Session session)
        {
            uint max = session.LastRequestId;
            if (session.Waiting != null && session.Waiting.RequestId > max) max = session.Waiting.RequestId;
            foreach (var (requestId, _) in session.Queued)
                if (requestId > max) max = requestId;
            session.LastAcceptedRequestId = max;
        }

        /// <summary>会话现在连着的连接（没连着时为 null）。</summary>
        Connection CurrentConnection(Session session) =>
            session.ConnectionId is long id && _connections.TryGetValue(id, out var connection) && connection.Session == session ? connection : null;

        IMessage OnDevCommand(Connection connection, RequestContext context, DevCommand command)
        {
            if (!_options.DevMode) return new DevCommandReply { Ok = false, Message = "dev commands are disabled on this server" };
            var session = context.Session;
            _log.Info($"[Dev] session {session}: {command.Name} {string.Join(" ", command.Args)}");
            switch (command.Name)
            {
                case "echo":
                    return new DevCommandReply { Ok = true, Message = string.Join(" ", command.Args) };
                case "info":
                    return new DevCommandReply { Ok = true, Message = $"connections {ConnectionCount}, sessions {SessionCount}, this session {session}, last request {session.LastRequestId}" };
                case "kick":
                    context.AfterReply = () => Kick(session, KickReason.ByDeveloper, "dev command");
                    return new DevCommandReply { Ok = true, Message = "kicking" };
                case "drop":
                    context.AfterReply = () =>
                    {
                        if (connection != null) Close(connection, "dev command drop");
                    };
                    return new DevCommandReply { Ok = true, Message = "dropping the connection" };
                case "expire":
                    context.AfterReply = () =>
                    {
                        EndSession(session); // 登录后的令牌带着玩家号，不挡住的话会被当成"服务器重启"恢复回来
                        if (connection != null) Close(connection, "dev command expire");
                    };
                    return new DevCommandReply { Ok = true, Message = "session removed" };
                case "delay":
                    if (command.Args.Count != 1 || !int.TryParse(command.Args[0], out int ms) || ms < 0 || ms > 60000)
                        return new DevCommandReply { Ok = false, Message = "usage: delay <milliseconds 0-60000> (0 = off)" };
                    session.DelayRepliesMs = ms;
                    return new DevCommandReply { Ok = true, Message = ms == 0 ? "replies are no longer delayed" : $"replies to this session are delayed by {ms} ms" };
                case "next-external":
                    return OnNextExternal(session, command.Args);
                case "stall":
                    if (command.Args.Count != 1 || !int.TryParse(command.Args[0], out int seconds) || seconds <= 0 || seconds > 600)
                        return new DevCommandReply { Ok = false, Message = "usage: stall <seconds 1-600>" };
                    session.StallUntilMs = _clock.NowMs + seconds * 1000L; // 框架的计时用真的时钟（context.NowMs 是业务时间，会被拨）
                    return new DevCommandReply { Ok = true, Message = $"not answering this session for {seconds} s" };
                default:
                    var timeReply = Time.OnDevCommand(context, command.Name, command.Args);
                    if (timeReply != null) return timeReply;
                    if (_devCommands.TryGetValue(command.Name, out var handler)) return handler(context, command.Args);
                    return new DevCommandReply
                    {
                        Ok = false,
                        Message = $"unknown dev command '{command.Name}' (echo, info, kick, drop, expire, stall <seconds>, delay <ms>, next-external slow <ms> | fail | hang | off, time, time-skip <seconds>, time-to-switch <seconds>, time-reset{string.Concat(_devCommands.Keys.Select(k => ", " + k))})",
                    };
            }
        }

        static DevCommandReply OnNextExternal(Session session, IList<string> args)
        {
            const string usage = "usage: next-external slow <milliseconds 1-60000> | fail | hang | off";
            string mode = args.Count > 0 ? args[0] : "";
            if (mode == "slow")
            {
                if (args.Count != 2 || !int.TryParse(args[1], out int ms) || ms < 1 || ms > 60000) return new DevCommandReply { Ok = false, Message = usage };
                session.NextExternal = ExternalDevMode.Slow;
                session.NextExternalSlowMs = ms;
                return new DevCommandReply { Ok = true, Message = $"the next external result of this session comes after {ms} ms" };
            }
            if (args.Count != 1) return new DevCommandReply { Ok = false, Message = usage };
            switch (mode)
            {
                case "fail":
                    session.NextExternal = ExternalDevMode.Fail;
                    return new DevCommandReply { Ok = true, Message = "the next external call of this session fails" };
                case "hang":
                    session.NextExternal = ExternalDevMode.Hang;
                    return new DevCommandReply { Ok = true, Message = "the next external call of this session gets no result until the time limit" };
                case "off":
                    session.NextExternal = ExternalDevMode.None;
                    return new DevCommandReply { Ok = true, Message = "external calls of this session are no longer simulated" };
                default:
                    return new DevCommandReply { Ok = false, Message = usage };
            }
        }

        // ---- 找卡顿用 ----

        /// <summary>宿主在逻辑线程上每件事开始前调：清掉上一件事记下的"在做什么"。</summary>
        public void ClearActivity() => Note(null);

        /// <summary>
        /// 这件事里业务核心最后在做什么（宿主发现逻辑线程上一件事做得太久时打进日志）：比如 "the second stage of a request: request 21 (SdkLogin)
        /// of session edcec782"。业务核心没碰过这件事时是 "not in the game logic"。只在逻辑线程上调。
        /// </summary>
        public string DescribeActivity()
        {
            if (_activity == null) return "not in the game logic";
            if (_activityName == null) return _activity;
            string session = _activitySession != null ? $" of session {_activitySession}" : " before a session";
            return _activityRequestId != 0 ? $"{_activity}: request {_activityRequestId} ({_activityName}){session}" : $"{_activity}: {_activityName}{session}";
        }

        void Note(string activity, Session session = null, uint requestId = 0, string name = null)
        {
            _activity = activity;
            _activitySession = session;
            _activityRequestId = requestId;
            _activityName = name;
        }

        // ---- 工具 ----

        void Send(Connection connection, uint requestId, IMessage message) => _sink.Send(connection.Id, Envelope.Encode(_registry, requestId, message));

        static string VersionMismatch(bool clientIsOlder) => clientIsOlder ? "the client needs an update" : "the client is newer than this server (server maintenance)";

        /// <summary>
        /// 让 Journal 丢掉这个请求改在内存里、没存上的数值。撤销本身也失败时（多半是存储读不了）内存里的数值不可信：
        /// 踢掉这个会话（玩家回到登录，再登录时从存储读；不然客户端重发这个请求时会在没撤销的数值上再做一次），返回 false。
        /// </summary>
        bool RollbackOrKick(Session session, uint requestId)
        {
            if (Journal == null) return true;
            try
            {
                Journal.Rollback(session);
                return true;
            }
            catch (Exception e)
            {
                _log.Error($"[Net] session {session}: rolling back request {requestId} failed, kicking the session so that the unsaved changes are dropped: {e}");
                Kick(session, KickReason.Unspecified, "the server could not undo a failed request");
                return false;
            }
        }

        void Close(Connection connection, string reason)
        {
            if (connection.Closing) return;
            connection.Closing = true;
            _sink.Close(connection.Id, reason);
        }

        void Kick(Connection connection, KickReason reason, string detail)
        {
            _log.Warn($"[Net] kicking {connection.Remote}{(connection.Session != null ? $" (session {connection.Session})" : "")}: {reason} — {detail}");
            if (!connection.Closing) Send(connection, 0, new Kicked { Reason = reason });
            if (connection.Session != null)
            {
                var session = connection.Session;
                session.ConnectionId = null;
                connection.Session = null;
                EndSession(session);
            }
            Close(connection, $"kicked: {reason}");
        }

        void RemoveSession(Session session)
        {
            if (!_sessions.Remove(session.Id)) return;
            session.Ended = true;
            if (session.Waiting is PendingExternal pending)
            {
                // 结果回来时丢掉（不进第二段）；外部那边已经做了的不撤销
                pending.Finished = true;
                pending.Cancel();
                session.Waiting = null;
                _waiting.Remove(session);
                _log.Info($"[Net] session {session} is gone: the external result of request {pending.RequestId} ({pending.Name}) will be dropped");
            }
            session.Queued.Clear();
            SessionRemoved?.Invoke(session);
        }

        /// <summary>删掉会话，令牌到期之前也不再凭它恢复（被踢、开发指令 expire）。</summary>
        void EndSession(Session session)
        {
            _endedSessions[session.Id] = _clock.NowMs + _options.TokenLifetimeHours * 3600_000L;
            RemoveSession(session);
        }
    }
}
