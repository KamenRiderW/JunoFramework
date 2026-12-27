namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 和游戏服务器连接的状态、连接结束和被踢的原因，以及状态变了、连接结束了这两个事件。
    /// 这个枚举是连接现在的状态。
    /// </summary>
    public enum ConnectionState
    {
        /// <summary>没连着（还没连过、自己关了、连接结束了、放弃重连了）。</summary>
        Disconnected,

        /// <summary>第一次连：开连接、握手（Hello）。</summary>
        Connecting,

        /// <summary>连着、握过手，可以收发。</summary>
        Connected,

        /// <summary>断了，正在用会话令牌重连（Resume）。</summary>
        Reconnecting,
    }

    /// <summary>连接为什么结束（不会再自己重连）。</summary>
    public enum ConnectionEndReason
    {
        /// <summary>自己调了 GameConnection.Close（退出登录、回到登录界面）。</summary>
        ClosedByClient,

        /// <summary>第一次连接一直连不上（还没有会话）：排着的请求按失败处理。</summary>
        ConnectFailed,

        /// <summary>断线后重连了一段时间（ConnectionSettings.GiveUpSeconds）还没连上：会话和排着的请求都留着，Reconnect 可以接着试。</summary>
        GaveUp,

        /// <summary>客户端的协议版本比服务器旧，要装新版本。</summary>
        NeedUpdate,

        /// <summary>服务器上的会话没了（过期、服务器重启）：要重新登录。</summary>
        SessionExpired,

        /// <summary>被服务器踢了（原因看 KickReason）。客户端的协议版本比服务器新（服务器还没更新）时也是这个，原因 ServerMaintenance。</summary>
        Kicked,
    }

    /// <summary>被服务器踢的原因（服务器发的 KickReason 翻译过来，界面层不碰协议类型）。</summary>
    public enum ConnectionKickReason
    {
        Unspecified,

        /// <summary>同一个账号在别处登录了。</summary>
        LoggedInElsewhere,

        /// <summary>服务器要维护、关闭；或者服务器还没更新到这个客户端的协议版本。</summary>
        ServerMaintenance,

        /// <summary>客户端发了服务器不认的数据。</summary>
        ProtocolError,

        /// <summary>开发用的指令踢的（测试用）。</summary>
        ByDeveloper,
    }

    /// <summary>连接状态变了（主线程上 Publish 到 EventBus.Global）。</summary>
    public sealed class ConnectionStateChangedEvent
    {
        public ConnectionStateChangedEvent(ConnectionState state, ConnectionState previous)
        {
            State = state;
            Previous = previous;
        }

        public ConnectionState State { get; }

        public ConnectionState Previous { get; }

        public override string ToString() => $"{Previous} -> {State}";
    }

    /// <summary>连接结束了，不会再自己重连（主线程上 Publish）。界面据此提示、回到登录界面（GaveUp 时可以让玩家选"重试"）。</summary>
    public sealed class ConnectionEndedEvent
    {
        public ConnectionEndedEvent(ConnectionEndReason reason, ConnectionKickReason kickReason, string detail)
        {
            Reason = reason;
            KickReason = kickReason;
            Detail = detail;
        }

        public ConnectionEndReason Reason { get; }

        /// <summary>Reason 是 Kicked 时的原因。</summary>
        public ConnectionKickReason KickReason { get; }

        /// <summary>给开发者看的细节（最后一次的错误等）。</summary>
        public string Detail { get; }

        public override string ToString() => (Reason == ConnectionEndReason.Kicked ? $"Kicked ({KickReason})" : Reason.ToString()) + (Detail != null ? $" ({Detail})" : "");
    }
}
