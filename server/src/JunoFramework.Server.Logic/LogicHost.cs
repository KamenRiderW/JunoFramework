using System;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 宿主提供给业务核心的出口：给某个连接发消息、关掉某个连接。由逻辑线程调用，实现要线程安全、不阻塞（排进队列就返回）。
    /// 连接号由宿主分配，宿主在连接建立、收到消息、连接断开时调 GameLogic 的 OnConnected / OnMessage / OnDisconnected。
    /// </summary>
    public interface IConnectionSink
    {
        /// <summary>把一条消息（Envelope 打好的包）排进这个连接的发送队列。连接已经不在了就忽略。</summary>
        void Send(long connectionId, byte[] message);

        /// <summary>服务器主动断开：先把已经排着的消息发完，再发关闭帧。之后宿主照常调 OnDisconnected。</summary>
        void Close(long connectionId, string reason);
    }

    /// <summary>
    /// 请求处理完以后的保存（玩家模块实现）：业务数值和去重的记录在同一次保存里写，服务器重启后重发的请求也不会处理两次。
    /// Commit 抛异常时业务核心回 RequestError SERVER_ERROR（不记进去重），并调 Rollback 让模块丢掉内存里没存上的改动；
    /// 处理函数抛异常时也调 Rollback。Rollback 抛异常时业务核心踢掉这个会话（内存里的数值不可信）。
    /// </summary>
    public interface IRequestJournal
    {
        void Commit(Session session, uint requestId);

        void Rollback(Session session);
    }

    /// <summary>
    /// 把一件事排回逻辑线程（要等外部结果的请求，结果回来时用）。任何线程都能调，实现要线程安全、不阻塞。
    /// 服务器是 LogicLoop；测试是手动的队列；以后的单机版是 Unity 主线程。宿主把它设到 GameLogic.Scheduler 上。
    /// </summary>
    public interface ILogicScheduler
    {
        void Post(Action work);
    }

    /// <summary>时间（Unix 毫秒）。测试里换成手动拨的时钟。</summary>
    public interface IClock
    {
        long NowMs { get; }
    }

    /// <summary>业务核心的日志出口（不依赖具体的日志库，单机版在客户端里接 GameLog）。</summary>
    public interface ILogicLog
    {
        void Info(string message);

        void Warn(string message);

        void Error(string message);
    }

    /// <summary>业务核心的设置（宿主从配置文件读）。</summary>
    public sealed class LogicOptions
    {
        /// <summary>这么久没收到一个连接的任何消息，就断开它（客户端每 10 秒发一次心跳）。</summary>
        public int HeartbeatTimeoutSeconds = 30;

        /// <summary>断线后会话在内存里留多久（这期间能用令牌恢复，没回结果的请求重发时能直接回原来的结果）。</summary>
        public int SessionKeepSeconds = 300;

        /// <summary>会话令牌的有效期。</summary>
        public int TokenLifetimeHours = 24;

        /// <summary>
        /// 每个会话记住最近多少个请求的回复（重发时直接回原来的结果）。客户端同一时间没回复的请求不能超过这么多个，不然断线重连后最早的那个拿不到回复；
        /// 一个请求在等外部结果时，后面最多排 ReplyCacheSize − 1 个。
        /// </summary>
        public int ReplyCacheSize = 64;

        /// <summary>
        /// 要等外部结果的请求（RequestContext.ReplyAfter）最多等多少秒，到了按"超时"回复。要小于客户端的请求时限（10 秒）和登录时限（15 秒），
        /// 不然客户端会先当成断线、先报超时。排在一个在等的请求后面、自己也要等的请求最多要两倍：客户端的请求时限可能先到，
        /// 它重连、重发，照样拿到结果（多一次重连）。
        /// </summary>
        public int ExternalWaitSeconds = 5;

        /// <summary>
        /// 换天按哪个时区：和 UTC 差多少分钟（−720 到 840；480 = 北京时间）。固定的时差，不管夏令时（ServerTime）。
        /// 和 DayStartHour 一样上线后不要改：模块存的"第几天"（比如签到最后领的那天）会按新配置解释，差出一天（一天领两次或有一天领不了）。
        /// </summary>
        public int DayTimeZoneMinutes = 480;

        /// <summary>那个时区的几点换天（0 到 23）。上线后不要改（见 DayTimeZoneMinutes）。</summary>
        public int DayStartHour = 0;

        /// <summary>开发模式：接受开发用的指令（DevCommand）。正式环境一定要关。</summary>
        public bool DevMode;

        /// <summary>签会话令牌用的密钥（至少 32 字节）。</summary>
        public byte[] TokenKey;
    }
}
