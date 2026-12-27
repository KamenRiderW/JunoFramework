using System;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录的几个事件：进入游戏、服务器推的全量同步、登录失败，还有玩家本身的数据。
    /// 这一个是服务器回的"进入游戏"：登录成功，带着玩家数据（NetLoginService 收到登录的回复后 Post 到 EventBus.Global）。
    /// 登录场景收到后初始化 PlayerSession、切到主场景。
    /// </summary>
    public sealed class EnterGameEvent
    {
        public EnterGameEvent(PlayerInfo player)
        {
            Player = player ?? throw new ArgumentNullException(nameof(player));
        }

        public PlayerInfo Player { get; }

        public override string ToString() => $"EnterGame({Player})";
    }

    /// <summary>
    /// 服务器推了一次全量的玩家数据（PlayerSync）：断线恢复会话后、重发的请求回了旧回复以后、
    /// 到了换天这类切换时刻和开发指令拨了服务器的业务时间时。游戏层的服务在它分发之前那一刻已经从 PlayerDataFeed
    /// 收到了自己那份、改好了状态（按模块分发；成长服务另外发 GrowthChangedEvent，原因 Sync）。
    /// </summary>
    public sealed class PlayerSyncedEvent
    {
        public PlayerSyncedEvent(string playerId, FullSyncReason reason)
        {
            PlayerId = playerId ?? "";
            Reason = reason;
        }

        public string PlayerId { get; }

        /// <summary>服务器为什么推。</summary>
        public FullSyncReason Reason { get; }

        public override string ToString() => $"PlayerSynced({PlayerId}, {Reason})";
    }

    /// <summary>登录失败（密码错误、超时、服务器拒绝……）。玩家看到的提示由界面按 Reason 决定，Message 是给开发者看的说明。</summary>
    public sealed class LoginFailedEvent
    {
        public LoginFailedEvent(LoginFailureReason reason, string message)
        {
            Reason = reason;
            Message = message ?? "";
        }

        public LoginFailureReason Reason { get; }
        public string Message { get; }

        public override string ToString() => $"LoginFailed({Reason}: {Message})";
    }

    public enum LoginFailureReason
    {
        /// <summary>账号或密码不合规则（空、太长、含不允许的字符）。</summary>
        InvalidInput,

        /// <summary>密码错误。</summary>
        WrongPassword,

        /// <summary>等服务器响应超时。</summary>
        Timeout,

        /// <summary>服务器拒绝了这次登录（以后的封号等；开发指令 reject-next-login 模拟的也是这个）。</summary>
        ServerRejected,

        /// <summary>SDK 的凭证没通过服务器验证。</summary>
        InvalidSdkToken,

        /// <summary>连不上游戏服务器。</summary>
        NetworkError,

        /// <summary>客户端版本太旧，服务器要求更新。</summary>
        NeedUpdate,

        /// <summary>服务器维护中：登录途中服务器要关闭（踢人，原因维护），或者服务器还没更新到这个客户端的协议版本（代码审查第 6 批）。</summary>
        ServerMaintenance,
    }

    /// <summary>服务器带下来玩家数据的时机。</summary>
    public enum PlayerDataSource
    {
        /// <summary>登录成功（EnterGameEvent 分发之前那一刻）。</summary>
        Login,

        /// <summary>服务器推的全量同步（PlayerSync：断线恢复后、重发拿到旧回复后、到了换天这类切换时刻；PlayerSyncedEvent 分发之前那一刻）。为什么推的看 FullSyncReason。</summary>
        Sync,
    }

    /// <summary>
    /// 服务器为什么推全量（PlayerSync.reason）。数"同步了几次"的测试按它过滤：到点、拨时间的全量什么时候都可能来。
    /// 名字和协议里的 PlayerSyncReason 分开（同时引用两个命名空间时不会撞名），NetLoginService 负责转换。
    /// </summary>
    public enum FullSyncReason
    {
        /// <summary>不是全量同步（登录成功带下来的）。</summary>
        None,

        /// <summary>断线恢复会话后。</summary>
        Resumed,

        /// <summary>重发的请求回了缓存的旧回复以后。</summary>
        Replayed,

        /// <summary>到了换天这类切换时刻（服务器的模块登记的）。</summary>
        TimeSwitch,

        /// <summary>开发指令拨了服务器的业务时间。</summary>
        DevTime,

        /// <summary>服务器没写原因（旧的服务器）或者不认识的值。</summary>
        Unknown,
    }

    /// <summary>
    /// 玩家本身的数据（服务器的登录回复带下来的，只读）：编号、账号、名字、登录次数。
    /// 游戏自己的数据（成长等）不在这里：游戏层的服务从 PlayerDataFeed 收自己那份（按模块分发），当前值在各自的服务上
    /// （成长：GameplayServices.Growth.Growth）。
    /// </summary>
    public sealed class PlayerInfo
    {
        public PlayerInfo(string playerId, string account, string name, int loginCount, bool isNewPlayer)
        {
            PlayerId = playerId ?? throw new ArgumentNullException(nameof(playerId));
            Account = account ?? "";
            Name = name ?? "";
            LoginCount = loginCount;
            IsNewPlayer = isNewPlayer;
        }

        public string PlayerId { get; }

        /// <summary>登录用的账号（SDK 登录是 "渠道:用户 ID"）。</summary>
        public string Account { get; }

        public string Name { get; }

        /// <summary>累计登录次数（含这一次）。</summary>
        public int LoginCount { get; }

        /// <summary>这次登录时新建的角色。</summary>
        public bool IsNewPlayer { get; }

        public override string ToString() => $"{Name} ({PlayerId}, account {Account}, login #{LoginCount}{(IsNewPlayer ? ", new" : "")})";
    }
}
