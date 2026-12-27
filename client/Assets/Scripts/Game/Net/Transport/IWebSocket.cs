using System;

namespace JunoFramework.Game.Net.Transport
{
    public enum WebSocketState
    {
        Connecting,
        Open,
        Closing,
        Closed,
    }

    /// <summary>
    /// WebSocket 连接的统一接口：各平台用法一样，由 WebSocketFactory 按平台选用哪一份实现。
    /// 一条 WebSocket 连接，只收发二进制消息。**所有平台同一套语义**：建好就开始连；收到的消息排进队列，
    /// 由主线程用 TryReceive 取；状态、错误也在主线程查。Windows / 安卓 / iOS 用 .NET 自带的 ClientWebSocket（DotNetWebSocket，
    /// 收发在后台线程），WebGL 用浏览器的 WebSocket（BrowserWebSocket，jslib；只在产品启用了 game-net-transport 模块时编进包，
    /// 模块关闭时 WebSocketFactory.Open 抛 NotSupportedException）。用 WebSocketFactory.Open 建。
    /// 只在主线程调用；用完 Dispose（没关的会直接断开）。
    /// </summary>
    public interface IWebSocket : IDisposable
    {
        string Url { get; }

        WebSocketState State { get; }

        /// <summary>连不上、出错、被对方关掉时的原因（给开发者看）；自己调 Close 正常关掉的为 null。</summary>
        string Error { get; }

        /// <summary>
        /// 只在 Open 时把消息排进发送队列，返回 true；其他状态不发，返回 false。按调用的顺序发出。
        /// 返回 true 时缓冲的所有权交给连接：发送完成（或连接关闭）之前调用方不得修改、复用这个数组；
        /// 返回 false 时缓冲仍归调用方。两种实现都满足（DotNet 排队持有引用，WebGL 立即拷进浏览器）。
        /// </summary>
        bool Send(byte[] message);

        /// <summary>取一条收到的消息（按收到的顺序）。连接关掉以后，关之前收到的还能取完。</summary>
        bool TryReceive(out byte[] message);

        /// <summary>正常关闭（发关闭帧）。已经在关、已经关了的不再处理。</summary>
        void Close();
    }

    public static class WebSocketFactory
    {
        /// <summary>收到的一条消息最大多少字节，超过就当出错、断开（防止坏数据把内存撑爆）。</summary>
        public const int MaxMessageBytes = 1 << 20;

        /// <summary>开始连接 url（ws:// 或 wss://）。马上返回，状态从 Connecting 开始。</summary>
        public static IWebSocket Open(string url)
        {
            if (string.IsNullOrEmpty(url)) throw new ArgumentException("url is empty", nameof(url));
#if UNITY_WEBGL && !UNITY_EDITOR && JUNOFRAMEWORK_MODULE_GAME_NET_TRANSPORT
            return new BrowserWebSocket(url, MaxMessageBytes);
#elif UNITY_WEBGL && !UNITY_EDITOR
            // 模块关闭时 JunoFrameworkSocket.jslib 不进包，浏览器 WebSocket 实现也一起裁掉（否则 IL2CPP 链接会报
            // undefined symbol: JunoFrameworkSocket_*）。这是产品配置问题：WebGL 上要用网络，产品 modules 必须含
            // game-net-transport（它依赖 protocol）。
            throw new NotSupportedException(
                "这个 WebGL 包没有启用 game-net-transport 模块（JunoFrameworkSocket.jslib 未随包），无法建立 WebSocket 连接。" +
                "请在 ProjectSettings/JunoFrameworkModules.json 的产品 modules 里加上 game-net-transport 后重新出包。");
#else
            return new DotNetWebSocket(url, MaxMessageBytes);
#endif
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发包、测试用：.NET 的 WebSocket 还在跑的收、发循环一共几个（关掉、Dispose、断开以后应该回到 0）；WebGL 上恒为 0。</summary>
        public static int DevRunningLoops =>
#if UNITY_WEBGL && !UNITY_EDITOR
            0;
#else
            DotNetWebSocket.DevRunningLoops;
#endif

        /// <summary>开发包、测试用：这条连接还在跑的收、发循环几个（.NET 的 WebSocket；WebGL 上恒为 0）。</summary>
        public static int DevRunningLoopsOf(IWebSocket socket) =>
#if UNITY_WEBGL && !UNITY_EDITOR
            0;
#else
            socket is DotNetWebSocket dotNet ? dotNet.DevLoops : 0;
#endif
#endif
    }
}
