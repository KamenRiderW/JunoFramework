using System;
using Google.Protobuf;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 和游戏服务器的连接里业务服务用到的最小面：发请求、收回复/推送、会话代数、关闭。
    /// 网络和服务器协议。实现在 Net（GameConnection，当前只让它实现接口，程序集归属是 13 的事）；
    /// 业务服务（登录、游戏层的服务）经它收发，不需要引用 Net 实现程序集。仅限主线程。
    /// </summary>
    public interface IProtocolConnection
    {
        /// <summary>服务器地址（日志用）。</summary>
        string Url { get; }

        /// <summary>最近一次连接出的问题（给开发者看）。</summary>
        string LastError { get; }

        /// <summary>
        /// 第几次会话：主动断开、被踢、要更新、会话过期时加一。业务服务发请求时记下它，
        /// 分发结果前对不上就是上一次登录的（结果作废）。
        /// </summary>
        int SessionEpoch { get; }

        /// <summary>发一个请求，返回请求编号。没连着时自动开始连，请求排着，握手后按顺序发出。</summary>
        uint Send(IMessage request);

        /// <summary>收到某种消息（回复或推送）时调 handler(消息, 请求编号；推送是 0)。返回的凭证 Dispose 后不再收。</summary>
        IDisposable On<T>(Action<T, uint> handler) where T : class, IMessage;

        /// <summary>主动结束（退出登录、回到登录界面）：断开、忘掉会话，没回来的请求按失败处理。</summary>
        void Close();

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发/测试用：到现在为止用 Send 发过几个请求（正式包里没有这些成员）。</summary>
        int SentRequestCount { get; }

        /// <summary>开发用：直接断开（不发关闭帧），模拟网络断了，走重连。</summary>
        void DevDropConnection();

        /// <summary>开发用：下一条回复当作没收到（请求超时后重连、重发，服务器回原来的结果）。</summary>
        void DevIgnoreNextReply();

        /// <summary>开发用：给服务器发开发指令（开发模式的服务器才认）；结果回调 onReply(成功, 说明)。</summary>
        uint DevServerCommand(string name, Action<bool, string> onReply, params string[] args);

        /// <summary>开发用：一段状态说明（开发者面板显示）。</summary>
        string DevDescribe();
#endif
    }
}
