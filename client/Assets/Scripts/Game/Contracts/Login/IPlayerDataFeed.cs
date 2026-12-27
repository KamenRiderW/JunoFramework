using System;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录服务交出来的玩家数据，按模块分发。
    /// 对应玩家数据里各模块的那份。游戏层的服务只依赖这个契约（Contracts 随包、不需要协议程序集）；
    /// 实现 PlayerDataFeed 在 Login 模块里，能引用协议。
    /// T 是模块自己那份的消息类型（要写 msg_id）；一种数据只能有一个模块收。仅限主线程。
    /// </summary>
    public interface IPlayerDataFeed
    {
        /// <summary>
        /// 登记"我收这种数据"（游戏层的服务在建的时候登记，和服务一样长；服务的构造函数里先登记、再挂连接的处理函数）。
        /// 返回的凭证 Dispose 后不再收。T 不是协议消息、没写 msg_id 时抛 ArgumentException；这种数据已经有模块收了抛 InvalidOperationException。
        /// </summary>
        IDisposable Subscribe<T>(Action<T, PlayerDataContext> handler) where T : class;
    }
}
