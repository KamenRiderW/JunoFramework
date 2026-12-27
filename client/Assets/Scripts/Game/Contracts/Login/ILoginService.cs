namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录服务的接口：把登录请求发给游戏服务器，成功或失败都以事件回来。
    /// 只负责把登录请求发出去，结果是 EventBus.Global 上的 EnterGameEvent（成功）或 LoginFailedEvent（失败），
    /// 在主线程分发（Post）。所以调用方要先订阅这两个事件再登录。
    /// 实现是 NetLoginService：登录请求发给游戏服务器，回复翻译成上面这两个事件，登录场景的代码不碰协议。
    /// 由 GameEntry 创建，通过 GameServices.Login 取。仅限主线程。
    /// </summary>
    public interface ILoginService
    {
        /// <summary>
        /// 登录中：请求已发出、结果还没分发（结果已经收到、排在事件队列里的也算：这时 SDK 里切了账号、登出了，登录场景要按结果处理）。
        /// 结果事件分发之前那一刻变回 false（处理函数里可以直接再登录）。
        /// </summary>
        bool IsLoggingIn { get; }

        /// <summary>账号密码登录。正在登录时再调用：忽略，返回 false。</summary>
        bool Login(string account, string password);

        /// <summary>用登录 SDK 返回的凭证登录（对应"SDK 服务器通知游戏服务器登录成功"）。正在登录时再调用：忽略，返回 false。</summary>
        bool LoginWithSdk(SdkCredential credential);
    }
}
