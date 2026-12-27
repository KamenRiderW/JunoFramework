using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录 SDK 的接口：渠道提供的账号系统，负责登录、注册、切换账号，还有上报角色信息。
    /// 登录 SDK 指渠道 / 平台账号。真 SDK 会显示它自己的登录、注册界面，成功后给出凭证，客户端再用凭证向游戏服务器登录（ILoginService.LoginWithSdk）。
    /// 实现：有原生 SDK 的平台（安卓）是 NativeLoginSdk；没有的平台在 Editor 和开发包里是 FakeLoginSdk，正式包里是 NoLoginSdk。
    /// 由热更入口 GameEntry 创建，通过 GameServices.LoginSdk 取。SDK 自己登出了（比如在它的悬浮窗里点了退出登录）时发 SdkLoggedOutEvent，
    /// 在 SDK 里切换了账号时发 SdkAccountSwitchedEvent（带新账号的凭证），都在 EventBus.Global 上。
    /// 取消、出错都不抛异常（返回对应的结果），只有 ct 取消时抛 OperationCanceledException。仅限主线程。
    /// </summary>
    public interface ILoginSdk
    {
        string Name { get; }

        /// <summary>能不能用（假 SDK 在正式包里不能用：正式模式的服务器不认它的令牌）。不能用时登录界面不显示 SDK 的按钮。</summary>
        bool IsAvailable { get; }

        /// <summary>
        /// SDK 替代游戏自己的账号（正式包的真 SDK）：登录界面隐藏账号密码框，只有 SDK 的登录、注册，进登录场景时先自动登录。
        /// false 时（Editor、开发包）照旧用账号密码，SDK 的按钮是附加的。
        /// </summary>
        bool ReplacesGameLogin { get; }

        /// <summary>退出游戏时弹 SDK 自己的退出框（有"退出""切换账号"），代替游戏自己的退出确认。</summary>
        bool HasExitUi { get; }

        /// <summary>拉起 SDK 登录。</summary>
        UniTask<SdkLoginResult> LoginAsync(CancellationToken ct);

        /// <summary>拉起 SDK 注册（注册成功即登录）。</summary>
        UniTask<SdkLoginResult> RegisterAsync(CancellationToken ct);

        /// <summary>不弹界面，用 SDK 存着的凭证登录。没有存过时返回 SdkLoginResult.NoCredential。</summary>
        UniTask<SdkLoginResult> AutoLoginAsync(CancellationToken ct);

        /// <summary>SDK 登出：清掉存着的凭证（以后不再自动登录）。游戏自己的退出登录（回登录场景）由调用方接着做。</summary>
        UniTask LogoutAsync(CancellationToken ct);

        /// <summary>弹 SDK 的退出框（HasExitUi 为 false 时直接返回 Cancel）。canSwitchAccount：登录了才有"切换账号"。</summary>
        UniTask<SdkExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct);

        /// <summary>
        /// 上报角色信息（建角色、进游戏、升级时；国内渠道普遍要求）。返回成没成（失败只打日志，不影响游戏；调用方不用等它）。
        /// 只对用 SDK 登录的玩家报（SdkRoleReporter）。
        /// </summary>
        UniTask<bool> ReportRoleAsync(SdkRoleEvent roleEvent, SdkRoleInfo role, CancellationToken ct);
    }

    /// <summary>上报角色信息的时机。</summary>
    public enum SdkRoleEvent
    {
        /// <summary>建了新角色（第一次进游戏；接着还会报 EnterGame）。</summary>
        CreateRole,

        /// <summary>进游戏（登录成功）。</summary>
        EnterGame,

        /// <summary>升级了。</summary>
        LevelUp,
    }

    /// <summary>上报给 SDK 的角色信息。区服现在只有一个（SystemSettings 的登录 SDK 一组），以后分区分服时换成登录时选的服。</summary>
    public sealed class SdkRoleInfo
    {
        public SdkRoleInfo(string roleId, string roleName, int level, string serverId, string serverName)
        {
            RoleId = roleId ?? "";
            RoleName = roleName ?? "";
            Level = level;
            ServerId = serverId ?? "";
            ServerName = serverName ?? "";
        }

        /// <summary>角色编号（玩家号）。</summary>
        public string RoleId { get; }

        public string RoleName { get; }
        public int Level { get; }
        public string ServerId { get; }
        public string ServerName { get; }

        public override string ToString() => $"role {RoleId} '{RoleName}' level {Level} on server {ServerId} ({ServerName})";
    }

    /// <summary>SDK 退出框里玩家选的。</summary>
    public enum SdkExitChoice
    {
        Exit,
        SwitchAccount,
        Cancel,
    }

    /// <summary>
    /// SDK 自己登出了（不是游戏让它登出的；渠道 SDK 在游戏调 LogoutAsync 时也回调"登出"的，原生实现里要滤掉，见 docs/platforms.md）：
    /// 游戏要跟着结束当前的玩家、回登录界面。Reason 给开发者看。
    /// </summary>
    public sealed class SdkLoggedOutEvent
    {
        static int _raisedCount;

        public SdkLoggedOutEvent(string reason)
        {
            Reason = reason ?? "";
            _raisedCount++;
        }

        /// <summary>
        /// 到现在为止 SDK 自己登出过几次：在 SDK 通知的那一刻（建这个事件时）加一，比事件分发早一帧。
        /// 只拿来比前后：登录场景发 SDK 登录时记下，收到进入游戏时比，变了就是登录途中 SDK 登出了、不进游戏。不清零。主线程。
        /// </summary>
        public static int RaisedCount => _raisedCount;

        public string Reason { get; }

        public override string ToString() => $"SdkLoggedOut({Reason})";
    }

    /// <summary>
    /// 在 SDK 里切换了账号（比如它的悬浮窗里）：Credential 是新账号的凭证（一次性的票据，只用一次）。
    /// 游戏结束当前的玩家、回登录界面，直接用它登录（SdkAccountWatcher）。
    /// </summary>
    public sealed class SdkAccountSwitchedEvent
    {
        public SdkAccountSwitchedEvent(SdkCredential credential)
        {
            Credential = credential ?? throw new ArgumentNullException(nameof(credential));
        }

        public SdkCredential Credential { get; }

        public override string ToString() => $"SdkAccountSwitched({Credential})";
    }

    /// <summary>SDK 登录成功后给的凭证，交给游戏服务器验证。</summary>
    public sealed class SdkCredential
    {
        public SdkCredential(string channel, string userId, string token)
        {
            Channel = channel ?? throw new ArgumentNullException(nameof(channel));
            UserId = userId ?? throw new ArgumentNullException(nameof(userId));
            Token = token ?? throw new ArgumentNullException(nameof(token));
        }

        /// <summary>渠道（哪个 SDK）。</summary>
        public string Channel { get; }

        /// <summary>SDK 里的用户 ID。</summary>
        public string UserId { get; }

        /// <summary>给服务器验证的令牌。</summary>
        public string Token { get; }

        public override string ToString() => $"{Channel}:{UserId}";
    }

    public readonly struct SdkLoginResult
    {
        SdkLoginResult(SdkCredential credential, bool cancelled, bool noCredential, string error)
        {
            Credential = credential;
            Cancelled = cancelled;
            NoCredential = noCredential;
            Error = error;
        }

        public static SdkLoginResult Succeeded(SdkCredential credential) =>
            new SdkLoginResult(credential ?? throw new ArgumentNullException(nameof(credential)), false, false, null);

        /// <summary>玩家在 SDK 界面上取消了。</summary>
        public static SdkLoginResult CancelledByUser() => new SdkLoginResult(null, true, false, null);

        /// <summary>自动登录：SDK 没有存着的凭证（第一次用、登出过），要玩家自己登录。</summary>
        public static SdkLoginResult NoStoredCredential() => new SdkLoginResult(null, false, true, null);

        public static SdkLoginResult Failed(string error) => new SdkLoginResult(null, false, false, error ?? "unknown error");

        public bool Success => Credential != null;
        public SdkCredential Credential { get; }
        public bool Cancelled { get; }

        /// <summary>自动登录时没有存着的凭证。</summary>
        public bool NoCredential { get; }

        /// <summary>失败原因（给开发者看）；成功、取消、没有凭证时为 null。</summary>
        public string Error { get; }

        public override string ToString() => Success ? $"Succeeded({Credential})" : Cancelled ? "Cancelled" : NoCredential ? "NoCredential" : $"Failed({Error})";
    }
}
