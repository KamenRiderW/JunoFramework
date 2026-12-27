using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 一个客户端会话：握手（Hello）时建，断线后在内存里留一阵（LogicOptions.SessionKeepSeconds），这期间能用令牌接回新连接。
    /// 记着处理过的最大请求编号和最近的回复：客户端断线重连后用原来的编号重发没收到结果的请求，处理过的直接回原来的结果，不会处理两次。
    /// （早期实现只在内存里；现在跟玩家数据一起存，服务器重启也不会处理两次。）
    /// 一个请求在等外部结果时，这个会话后面的请求排着，等它回复了再按顺序处理。
    /// </summary>
    public sealed class Session
    {
        readonly Dictionary<uint, byte[]> _replies = new Dictionary<uint, byte[]>();
        readonly Queue<uint> _replyOrder = new Queue<uint>();

        internal Session(string id, long createdMs)
        {
            Id = id;
            CreatedMs = createdMs;
        }

        public string Id { get; }

        public long CreatedMs { get; }

        public bool IsConnected => ConnectionId.HasValue;

        /// <summary>处理过的最大请求编号。</summary>
        public uint LastRequestId { get; internal set; }

        /// <summary>收下的最大请求编号：处理过的、在等外部结果的、排着的。不大于它、又没处理完的请求被重发时不再收。</summary>
        internal uint LastAcceptedRequestId;

        /// <summary>在等外部结果的请求（没有时为 null）。</summary>
        internal PendingExternal Waiting;

        /// <summary>排在等外部结果的请求后面的请求（按编号的顺序）。</summary>
        internal readonly Queue<(uint requestId, IMessage body)> Queued = new Queue<(uint, IMessage)>();

        /// <summary>开发指令 next-external：这个会话下一次外部调用怎么模拟。</summary>
        internal ExternalDevMode NextExternal;

        internal int NextExternalSlowMs;

        /// <summary>会话已经删掉了（被踢、过期、断线太久）。</summary>
        internal bool Ended;

        /// <summary>登录的玩家号（0 = 还没登录）。之后发的会话令牌带着它：服务器重启后凭令牌恢复会话（GameLogic.RestoreSession）。</summary>
        public long PlayerId { get; internal set; }

        /// <summary>业务模块挂在会话上的数据（第 3 步：登录后的玩家）。</summary>
        public IDictionary<string, object> Items { get; } = new Dictionary<string, object>();

        internal long? ConnectionId;
        internal long DisconnectedAtMs;

        /// <summary>开发指令 delay：这个会话的回复晚这么多毫秒再发（测客户端"请求在路上"时的界面）。</summary>
        internal int DelayRepliesMs;

        /// <summary>开发指令 stall：到这个时间之前，这个会话的消息（心跳、请求、重连）都当没收到（测客户端的超时；别的会话不受影响）。</summary>
        internal long StallUntilMs;

        internal void Remember(uint requestId, byte[] reply, int capacity)
        {
            if (_replies.ContainsKey(requestId)) return;
            _replies.Add(requestId, reply);
            _replyOrder.Enqueue(requestId);
            while (_replyOrder.Count > capacity) _replies.Remove(_replyOrder.Dequeue());
        }

        internal bool TryGetReply(uint requestId, out byte[] reply) => _replies.TryGetValue(requestId, out reply);

        internal void Forget(uint requestId)
        {
            if (!_replies.Remove(requestId)) return;
            var kept = new Queue<uint>();
            foreach (uint id in _replyOrder)
                if (id != requestId) kept.Enqueue(id);
            _replyOrder.Clear();
            foreach (uint id in kept) _replyOrder.Enqueue(id);
        }

        /// <summary>去重的记录里最近的回复，存进玩家数据用。格式：数量，再每条 [编号][长度][回复]。</summary>
        public byte[] SaveReplies()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(_replyOrder.Count);
                foreach (uint id in _replyOrder)
                {
                    writer.Write(id);
                    writer.Write(_replies[id].Length);
                    writer.Write(_replies[id]);
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        /// <summary>从存下来的记录恢复（服务器重启后恢复会话时）。数据坏了就当没有最近的回复。</summary>
        public void LoadReplies(uint lastRequestId, byte[] data, int capacity)
        {
            LastRequestId = lastRequestId;
            LastAcceptedRequestId = lastRequestId;
            _replies.Clear();
            _replyOrder.Clear();
            if (data == null || data.Length == 0) return;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(data)))
                {
                    int count = reader.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        uint id = reader.ReadUInt32();
                        int length = reader.ReadInt32();
                        byte[] reply = reader.ReadBytes(length);
                        if (reply.Length != length) throw new EndOfStreamException("truncated reply"); // ReadBytes 到末尾时不抛异常、只返回读到的
                        Remember(id, reply, capacity);
                    }
                }
            }
            catch (Exception)
            {
                _replies.Clear();
                _replyOrder.Clear();
            }
        }

        public override string ToString() => Id.Substring(0, 8);
    }

    /// <summary>业务模块处理一个请求时拿到的上下文。</summary>
    public sealed class RequestContext
    {
        internal RequestContext(GameLogic logic, Session session, uint requestId, long nowMs)
        {
            Logic = logic;
            Session = session;
            RequestId = requestId;
            NowMs = nowMs;
        }

        public GameLogic Logic { get; }

        public Session Session { get; }

        public uint RequestId { get; }

        /// <summary>业务时间（请求开始时取的一次，同一个请求里一致；开发时能被拨，ServerTime）。按时间变的规则、记录的时刻都用它。</summary>
        public long NowMs { get; }

        /// <summary>处理完、回复发出以后要做的事（比如开发指令里的"踢掉"：先让客户端收到回复）。</summary>
        public System.Action AfterReply { get; set; }

        /// <summary>
        /// 不回复（处理函数返回 null 之前设它）：这个请求当作没收到，不记进去重，客户端等不到回复会自己超时重连、重发。
        /// 只给开发指令模拟"服务器不回"用。
        /// </summary>
        public bool NoReply { get; set; }

        /// <summary>处理函数调了 ReplyAfter：回复等外部结果回来再给。</summary>
        internal PendingExternal Pending;

        /// <summary>
        /// 等外部结果再回复（用法见服务器仓库 SERVER_GUIDE.md 第 7 节）。处理函数里先做同步的检查，要等外部结果时
        /// <c>return context.ReplyAfter(开始, 结果回来后);</c>（它返回 null，表示回复以后再给）：
        /// - start 在逻辑线程上马上调，**只发起**外部调用（HTTP、线程池上的活），返回它的 Task；不要在逻辑线程上等，也不要在这里改玩家数据。
        ///   参数是取消标记：到时限或者会话没了时取消。
        /// - then 在结果回来后（或者到 LogicOptions.ExternalWaitSeconds 还没结果时，TimedOut）在逻辑线程上调，和普通的处理函数一样：
        ///   改数值、返回回复；之后照常记去重、保存、发到会话当时的连接，抛异常照常回 SERVER_ERROR 并撤销。
        ///   **等的期间什么都可能变了**（别的会话登录、玩家数据被别的请求改过），要用的状态在 then 里重新查。then 里还能再 ReplyAfter（接着等）。
        /// - 结果一律排回逻辑线程再处理（哪怕 Task 当场就完成了）。等的期间这个会话后面的请求排着；会话没了时结果丢掉、不调 then。
        /// </summary>
        public IMessage ReplyAfter<T>(Func<CancellationToken, Task<T>> start, Func<RequestContext, ExternalResult<T>, IMessage> then)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            if (then == null) throw new ArgumentNullException(nameof(then));
            if (Pending != null) throw new InvalidOperationException("this request already waits for an external result");
            if (Logic.Scheduler == null)
                throw new InvalidOperationException("the host set no GameLogic.Scheduler (ILogicScheduler), so a request cannot wait for an external result");
            Pending = new PendingExternal<T>(start, then);
            return null;
        }
    }
}
