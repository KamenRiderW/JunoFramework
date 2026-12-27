using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Core.Events
{
    /// <summary>
    /// 全局事件系统：代码之间通知"发生了什么"，按事件的类型订阅、发布，订阅到期自动取消。
    /// 这个文件里还有一次分发的记录 EventRecord。事件按类型区分：每种事件一个类，Subscribe&lt;T&gt; 订阅、Publish&lt;T&gt; / Post&lt;T&gt; 发布。
    /// 客户端内部的事件和以后服务器推送的消息走同一套：网络层把收到的协议解码成事件对象，用 Post 交给主线程分发。
    /// 规矩：
    /// - 订阅要有明确的结束时机：传 lifetime（MonoBehaviour 的 destroyCancellationToken、AssetScope.Token 等），到期自动注销；
    ///   或者保存返回的凭证，结束时 Dispose。忘了注销的处理函数，如果它的对象（UnityEngine.Object）已经销毁，分发时会被移除并打 [Events] 警告。
    /// - Publish 在主线程立即依次调用处理函数（按订阅顺序）；Post 任何线程都能调用，排队到之后的帧在主线程分发
    ///   （在主线程上 Post 的，最早下一帧分发，不会在同一帧；按 Post 的顺序）。Post(e, beforeDispatch)：分发 e 之前先调 beforeDispatch，
    ///  服务用它让自己状态的变化和结果事件同一时刻生效；PostIf(e, beforeDispatch)：beforeDispatch 返回 false 时这条作废、不分发
    ///  （过时的结果）。
    /// - **排进去的一定会处理、只处理一次**：没有清空队列的口子，没人订阅也照样调 beforeDispatch（服务靠它配对"忙"的计数）；
    ///   只有退出 Play / 换新的 Global 时整个实例连同队列一起扔掉。改队列（加清空、"没人订阅就跳过"之类）时要保住这一条。
    /// - 一个处理函数抛异常只打 [Events] 错误日志，不影响其他处理函数，也不会抛给发布方。
    /// - 分发中可以订阅、注销：新加的订阅不收这一次；注销立刻生效（这一次还没轮到它就不再调用）。
    /// - 处理函数里可以再发布（嵌套分发）；嵌套超过 MaxDispatchDepth 层的发布被丢弃并报错（防止事件互相触发、无限递归）。
    /// - 事件对象发布后不要再改：所有处理函数看到的是同一个对象。
    /// - 追踪：Describe() 列出每种事件的订阅数（含处理函数名）、发布次数和最近发布的事件（开发者面板的 "Event Bus" 按钮显示它）。
    /// 全局实例是 Global；测试可以自己建实例。线程：只有 Post（三种写法，含 PostIf）可以在任何线程调用，其余（含凭证的 Dispose、lifetime 的取消）都在主线程。
    /// </summary>
    public sealed class EventBus
    {
        /// <summary>嵌套分发（处理函数里再发布）的最大层数，超过的发布被丢弃并打 [Events] 错误日志。</summary>
        public const int MaxDispatchDepth = 32;

        /// <summary>最近发布的事件保留多少条（Describe / Recent）。</summary>
        public const int RecentCapacity = 32;

        const int MaxHandlerNamesShown = 5;

        static int _mainThreadId = Thread.CurrentThread.ManagedThreadId;

        /// <summary>全局实例，任何地方都能用。每次进入 Play 前换成新的（关闭 Domain Reload 时上一次的订阅也不会残留）。</summary>
        public static EventBus Global { get; private set; } = new EventBus("Global");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            Global = new EventBus("Global");
        }

        readonly Dictionary<Type, Channel> _channels = new Dictionary<Type, Channel>();
        readonly EventRecord[] _recent = new EventRecord[RecentCapacity];
        int _recentCount;
        int _sequence;
        int _depth;

        // Post 的队列，任何线程都会写，用锁保护。
        readonly object _postLock = new object();
        readonly Queue<PostedEvent> _posted = new Queue<PostedEvent>();
        readonly List<PostedEvent> _ready = new List<PostedEvent>();
        bool _pumpScheduled;

        public EventBus(string name)
        {
            Name = name ?? "";
        }

        public string Name { get; }

        /// <summary>订阅，返回凭证（Dispose 即注销，重复 Dispose 没有影响）。要自己在合适的时候 Dispose；能绑定生命周期的，用带 lifetime 的重载。</summary>
        public IDisposable Subscribe<T>(Action<T> handler) => Subscribe(handler, CancellationToken.None);

        /// <summary>
        /// 订阅，lifetime 取消时自动注销（例如 destroyCancellationToken：MonoBehaviour 销毁时；AssetScope.Token：作用域释放时）。
        /// lifetime 已经取消时不订阅，返回的凭证什么也不做。也可以提前 Dispose 返回的凭证。
        /// </summary>
        public IDisposable Subscribe<T>(Action<T> handler, CancellationToken lifetime)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            ThrowIfNotMainThread(nameof(Subscribe));
            if (lifetime.IsCancellationRequested) return EmptyHandlerToken.Instance;
            var channel = GetChannel<T>();
            var subscription = new Subscription<T>(channel, handler);
            channel.Add(subscription);
            if (lifetime.CanBeCanceled) subscription.Bind(lifetime);
            return subscription;
        }

        /// <summary>立即在主线程分发给当前的订阅者。没有订阅者时什么也不做（只计数）。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：Publish 的事件都在调用方那一帧同步分发，登录结果、连接状态、成长/签到同步、画质/语言/屏幕变化等高频业务事件都走这里；
        /// 每帧代码发的事件也走同一条路。调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；EventBusBenchmark 把 Publish 当 Post 的对照组（稳态应接近 0），还没有逐方法基线。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（处理函数自己的分配另算）。
        /// 复查条件：改造 EventBus，或性能巡检/Profiler 出现 EventBus 相关的每帧分配时，先量再改。
        /// </remarks>
        [AllocCritical]
        public void Publish<T>(T e)
        {
            ThrowIfNotMainThread(nameof(Publish));
            Dispatch(e, false);
        }

        /// <summary>
        /// 排队，之后在主线程分发（UniTask 的 Update 时机）。任何线程都能调用：以后网络线程收到消息用它；WebGL 是单线程，也一样用。
        /// 在主线程上 Post 的最早下一帧分发；按 Post 的顺序分发。
        /// </summary>
        public void Post<T>(T e) => Enqueue(() => Dispatch(e, true));

        /// <summary>
        /// 和 Post(e) 一样排队，分发时先在主线程调 beforeDispatch、紧接着分发 e。
        /// 用来让"状态的变化"和"事件"同一时刻生效：服务收到服务器的结果时，把改自己的状态（可观察的数据、忙不忙）放进 beforeDispatch，
        /// 处理函数和绑了状态的界面看到的就是同一份新状态，中间不会隔一帧。beforeDispatch 抛异常只打 [Events] 错误日志，照样分发 e。
        /// </summary>
        public void Post<T>(T e, Action beforeDispatch)
        {
            if (beforeDispatch == null) throw new ArgumentNullException(nameof(beforeDispatch));
            Enqueue(() =>
            {
                try
                {
                    beforeDispatch();
                }
                catch (Exception ex)
                {
                    GameLog.Error($"[Events] The beforeDispatch of a posted {TypeName(typeof(T))} on '{Name}' threw: {ex}");
                }
                Dispatch(e, true);
            });
        }

        /// <summary>
        /// 和 Post(e, beforeDispatch) 一样排队，但 beforeDispatch 返回 false 时这条事件作废：不分发（不计入发布次数、不进最近的记录）。
        /// 用来让过时的结果不再发出（例：发请求的那一次登录已经结束，见 GameConnection.SessionEpoch）——收尾（比如"忙"减一）照样放在
        /// beforeDispatch 里做，只是不改状态、不通知。名字和 Post 分开：返回 bool 的表达式 lambda 不会悄悄选错重载。
        /// beforeDispatch 抛异常只打 [Events] 错误日志，照样分发 e。
        /// </summary>
        public void PostIf<T>(T e, Func<bool> beforeDispatch)
        {
            if (beforeDispatch == null) throw new ArgumentNullException(nameof(beforeDispatch));
            Enqueue(() =>
            {
                bool dispatch = true;
                try
                {
                    dispatch = beforeDispatch();
                }
                catch (Exception ex)
                {
                    GameLog.Error($"[Events] The beforeDispatch of a posted {TypeName(typeof(T))} on '{Name}' threw: {ex}");
                }
                if (dispatch) Dispatch(e, true);
            });
        }

        void Enqueue(Action dispatch)
        {
            int frame = IsMainThread ? Time.frameCount : int.MinValue; // 别的线程读不了 Time，下一次泵到就分发
            bool schedule;
            lock (_postLock)
            {
                _posted.Enqueue(new PostedEvent(frame, dispatch));
                schedule = !_pumpScheduled;
                _pumpScheduled = true;
            }
            if (schedule) PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, new Pump(this));
        }

        /// <summary>当前订阅数（已注销的不算）。</summary>
        public int SubscriberCount<T>() => _channels.TryGetValue(typeof(T), out var channel) ? channel.SubscriberCount : 0;

        /// <summary>所有事件的订阅数加起来（已注销的不算）。性能巡检往返几轮看它涨不涨，查没解开的订阅。</summary>
        public int TotalSubscriberCount
        {
            get
            {
                int total = 0;
                foreach (var channel in _channels.Values) total += channel.SubscriberCount;
                return total;
            }
        }

        /// <summary>这种事件分发过几次（Publish 和已分发的 Post；嵌套过深被丢弃的不算）。</summary>
        public int PublishCount<T>() => _channels.TryGetValue(typeof(T), out var channel) ? channel.PublishCount : 0;

        /// <summary>Post 了、还没分发的事件数。</summary>
        public int PendingPostCount
        {
            get
            {
                lock (_postLock) return _posted.Count;
            }
        }

        /// <summary>最近分发的事件（最多 RecentCapacity 条，按开始分发的顺序，最新的在最后）。</summary>
        public IReadOnlyList<EventRecord> Recent
        {
            get
            {
                var list = new List<EventRecord>(_recentCount);
                for (int i = _recentCount - 1; i >= 0; i--)
                    list.Add(_recent[Slot(_sequence - i)]);
                return list;
            }
        }

        /// <summary>给人看的状态：每种事件的订阅数（含处理函数名）、发布次数，以及最近分发的事件。</summary>
        public string Describe()
        {
            var sb = new StringBuilder();
            var channels = new List<Channel>(_channels.Values);
            channels.Sort((a, b) => string.CompareOrdinal(a.Type.Name, b.Type.Name));
            int subscribers = 0;
            foreach (var channel in channels) subscribers += channel.SubscriberCount;
            sb.AppendLine($"EventBus '{Name}': {channels.Count} event type(s), {subscribers} subscriber(s), {PendingPostCount} posted and waiting.");
            sb.AppendLine();
            sb.AppendLine("Event types (subscribers / published):");
            if (channels.Count == 0) sb.AppendLine("  (none)");
            foreach (var channel in channels)
            {
                sb.Append($"  {TypeName(channel.Type)}: {channel.SubscriberCount} / {channel.PublishCount}");
                var names = channel.HandlerNames(MaxHandlerNamesShown, out int more);
                if (names.Count > 0) sb.Append("  <- ").Append(string.Join(", ", names));
                if (more > 0) sb.Append($" (+{more} more)");
                sb.AppendLine();
            }
            sb.AppendLine();
            sb.AppendLine("Recent events (newest last):");
            var recent = Recent;
            if (recent.Count == 0) sb.AppendLine("  (none)");
            foreach (var record in recent) sb.AppendLine("  " + record);
            return sb.ToString();
        }

        // ---- 分发 ----

        /// <summary>按事件类型找到频道、记一条最近记录，再逐个调当前的订阅者；Publish 和到期的 Post 都经过这里。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：每次 Publish、以及每个到期的 Post 都走这里，每帧可能有多次；订阅者数量和调用频率由事件类型、玩法决定。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；EventBusBenchmark 的 Publish 对照组包含本方法，没有单独基线。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（订阅者自己的分配另算）。
        /// 复查条件：EventBus 的分发结构（频道、最近记录、嵌套分发）改动时，或改造 Post 后重跑 EventBusBenchmark。
        /// </remarks>
        [AllocCritical]
        void Dispatch<T>(T e, bool posted)
        {
            if (_depth >= MaxDispatchDepth)
            {
                GameLog.Error($"[Events] Dropped {TypeName(typeof(T))} on '{Name}': dispatch nested deeper than {MaxDispatchDepth} levels " +
                               "(handlers publishing each other in a loop?).");
                return;
            }
            var channel = GetChannel<T>();
            int sequence = ++_sequence;
            int slot = Slot(sequence);
            _recent[slot] = new EventRecord(sequence, typeof(T), Time.frameCount, Time.realtimeSinceStartup, posted, _depth);
            if (_recentCount < RecentCapacity) _recentCount++;

            _depth++;
            int handlers, failures;
            try
            {
                channel.Dispatch(e, out handlers, out failures);
            }
            finally
            {
                _depth--;
            }
            // 嵌套的事件多到把这一格覆盖了，就不回填。
            if (_recent[slot].Sequence == sequence) _recent[slot] = _recent[slot].WithResult(handlers, failures);
        }

        static int Slot(int sequence) => ((sequence % RecentCapacity) + RecentCapacity) % RecentCapacity;

        /// <summary>泵：分发已经可以分发的 Post（在主线程上 Post 的要等到下一帧）；还有剩的就下一帧继续。</summary>
        bool PumpPosted()
        {
            int frame = Time.frameCount;
            lock (_postLock)
            {
                while (_posted.Count > 0 && _posted.Peek().Frame < frame) _ready.Add(_posted.Dequeue());
            }
            try
            {
                foreach (var item in _ready)
                {
                    try
                    {
                        item.Dispatch();
                    }
                    catch (Exception ex)
                    {
                        // Dispatch 自己会接住处理函数的异常，到这里说明是分发本身出了问题；接住，不能让泵停掉。
                        GameLog.Error($"[Events] Dispatching a posted event on '{Name}' failed: {ex}");
                    }
                }
            }
            finally
            {
                _ready.Clear();
            }
            lock (_postLock)
            {
                if (_posted.Count > 0) return true; // 分发中又 Post 的（同一帧），下一帧再分发
                _pumpScheduled = false;
                return false;
            }
        }

        Channel<T> GetChannel<T>()
        {
            if (_channels.TryGetValue(typeof(T), out var channel)) return (Channel<T>)channel;
            var created = new Channel<T>(this);
            _channels.Add(typeof(T), created);
            return created;
        }

        static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        internal static void ThrowIfNotMainThread(string what)
        {
            if (!IsMainThread)
                throw new InvalidOperationException($"{(what.Contains(".") ? what : "EventBus." + what)} must be called on the main thread (use Post from other threads).");
        }

        internal static string TypeName(Type type) => type.Name;

        // ---- 内部类型 ----

        readonly struct PostedEvent
        {
            public readonly int Frame;
            public readonly Action Dispatch;

            public PostedEvent(int frame, Action dispatch)
            {
                Frame = frame;
                Dispatch = dispatch;
            }
        }

        sealed class Pump : IPlayerLoopItem
        {
            readonly EventBus _bus;

            public Pump(EventBus bus) => _bus = bus;

            public bool MoveNext() => _bus.PumpPosted();
        }

        abstract class Channel
        {
            protected Channel(Type type) => Type = type;

            public Type Type { get; }
            public int PublishCount { get; protected set; }
            public abstract int SubscriberCount { get; }
            public abstract List<string> HandlerNames(int max, out int more);
        }

        sealed class Channel<T> : Channel
        {
            readonly EventBus _bus;
            readonly List<Subscription<T>> _subscriptions = new List<Subscription<T>>();
            int _dispatching;
            bool _needsCompact;

            public Channel(EventBus bus) : base(typeof(T)) => _bus = bus;

            public override int SubscriberCount
            {
                get
                {
                    int n = 0;
                    foreach (var s in _subscriptions)
                        if (!s.IsDisposed) n++;
                    return n;
                }
            }

            public override List<string> HandlerNames(int max, out int more)
            {
                var names = new List<string>();
                more = 0;
                foreach (var s in _subscriptions)
                {
                    if (s.IsDisposed) continue;
                    if (names.Count < max) names.Add(s.HandlerName);
                    else more++;
                }
                return names;
            }

            public void Add(Subscription<T> subscription) => _subscriptions.Add(subscription);

            /// <summary>凭证 Dispose 时调用：分发中只做标记，分发结束后再从列表里移除（不打乱正在进行的遍历）。</summary>
            public void Remove(Subscription<T> subscription)
            {
                if (_dispatching > 0) _needsCompact = true;
                else _subscriptions.Remove(subscription);
            }

            public void Dispatch(T e, out int handlers, out int failures)
            {
                PublishCount++;
                handlers = 0;
                failures = 0;
                int count = _subscriptions.Count; // 分发中新加的订阅不收这一次
                _dispatching++;
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        var s = _subscriptions[i];
                        if (s.IsDisposed) continue;
                        if (s.IsTargetDestroyed)
                        {
                            GameLog.Warn($"[Events] Removed a handler of {TypeName(typeof(T))} on '{_bus.Name}' whose object was destroyed " +
                                             $"without unsubscribing ({s.HandlerName}). Pass a lifetime to Subscribe or dispose the subscription.");
                            s.Dispose();
                            continue;
                        }
                        handlers++;
                        try
                        {
                            s.Handler(e);
                        }
                        catch (Exception ex)
                        {
                            failures++;
                            GameLog.Error($"[Events] A handler of {TypeName(typeof(T))} on '{_bus.Name}' threw ({s.HandlerName}): {ex}");
                        }
                    }
                }
                finally
                {
                    _dispatching--;
                    if (_dispatching == 0 && _needsCompact)
                    {
                        _needsCompact = false;
                        _subscriptions.RemoveAll(IsDisposedPredicate);
                    }
                }
            }

            static readonly Predicate<Subscription<T>> IsDisposedPredicate = s => s.IsDisposed;
        }

        /// <summary>一个订阅（凭证的公共部分在 HandlerToken）。</summary>
        sealed class Subscription<T> : HandlerToken<Action<T>>
        {
            readonly Channel<T> _channel;

            public Subscription(Channel<T> channel, Action<T> handler) : base(handler) => _channel = channel;

            protected override void OnDisposed() => _channel.Remove(this);
        }
    }

    /// <summary>一次分发的记录（EventBus.Recent / Describe）。</summary>
    public readonly struct EventRecord
    {
        public EventRecord(int sequence, Type type, int frame, float time, bool posted, int depth, int handlers = -1, int failures = 0)
        {
            Sequence = sequence;
            Type = type;
            Frame = frame;
            Time = time;
            Posted = posted;
            Depth = depth;
            Handlers = handlers;
            Failures = failures;
        }

        /// <summary>这个 EventBus 上的分发序号，从 1 开始。</summary>
        public int Sequence { get; }

        public Type Type { get; }
        public int Frame { get; }

        /// <summary>开始分发时的 Time.realtimeSinceStartup。</summary>
        public float Time { get; }

        /// <summary>来自 Post（否则是 Publish）。</summary>
        public bool Posted { get; }

        /// <summary>嵌套层数：0 = 直接发布，1 = 在别的事件的处理函数里发布，依此类推。</summary>
        public int Depth { get; }

        /// <summary>调用了几个处理函数；-1 = 还在分发中。</summary>
        public int Handlers { get; }

        /// <summary>其中抛异常的个数。</summary>
        public int Failures { get; }

        internal EventRecord WithResult(int handlers, int failures) =>
            new EventRecord(Sequence, Type, Frame, Time, Posted, Depth, handlers, failures);

        public override string ToString() =>
            $"#{Sequence} frame {Frame} ({Time:F2} s) {new string(' ', Depth * 2)}{EventBus.TypeName(Type)} " +
            $"{(Posted ? "posted" : "published")}, {(Handlers < 0 ? "dispatching" : Handlers + " handler(s)")}" +
            (Failures > 0 ? $", {Failures} failed" : "");
    }
}
