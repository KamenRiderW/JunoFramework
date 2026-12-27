using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Native
{
    public enum NativeLoginStatus
    {
        Success,

        /// <summary>玩家在 SDK 的界面上取消了。</summary>
        Cancelled,

        Failed,

        /// <summary>自动登录：没有存过的凭证（第一次用、登出过），要玩家自己登录。</summary>
        NoCredential,

        /// <summary>这个平台没有原生 SDK。</summary>
        NotAvailable,
    }

    /// <summary>
    /// 原生 SDK 登录、注册、自动登录的结果。成功时有 userId 和令牌——给游戏服务器验证的凭证（本项目的 SDK 给的是一次性票据，用过就作废；
    /// SDK 自己的长期令牌留在原生那边，不交给游戏）。
    /// </summary>
    public sealed class NativeLoginResult
    {
        NativeLoginResult(NativeLoginStatus status, string userId, string token, string error)
        {
            Status = status;
            UserId = userId;
            Token = token;
            Error = error;
        }

        public NativeLoginStatus Status { get; }
        public string UserId { get; }
        public string Token { get; }

        /// <summary>失败原因（给开发者看）。</summary>
        public string Error { get; }

        public static NativeLoginResult Succeeded(string userId, string token) => new NativeLoginResult(NativeLoginStatus.Success, userId, token, null);
        public static NativeLoginResult Of(NativeLoginStatus status, string error = null) => new NativeLoginResult(status, null, null, error);

        public override string ToString() => Status == NativeLoginStatus.Success ? $"Success(user {UserId})" : Error != null ? $"{Status}({Error})" : Status.ToString();
    }

    /// <summary>
    /// 上报给 SDK 的角色信息（JSON 传给原生，字段名是约定，原生按它读）。roleEvent 取 NativeProtocol.RoleCreate / RoleEnterGame / RoleLevelUp。
    /// </summary>
    [Serializable]
    public sealed class NativeRoleReport
    {
        public string roleEvent;
        public string roleId;
        public string roleName;
        public int level;
        public string serverId;
        public string serverName;

        public override string ToString() => $"{roleEvent} role {roleId} '{roleName}' level {level} on server {serverId} ({serverName})";
    }

    /// <summary>SDK 退出框里玩家选的。</summary>
    public enum NativeExitChoice
    {
        Exit,
        SwitchAccount,
        Cancel,
    }

    /// <summary>
    /// 原生账号 SDK 的接口和结果类型：渠道 SDK 自带登录、注册界面，登录后给游戏 userId 和令牌。
    /// 见 docs/platforms.md。
    /// 实现按平台：安卓 AndroidNativeLogin（本项目自己的 Java SDK）、iOS IosNativeLogin（存根）、其他平台 NullNativeLogin（不可用）。
    /// 热更代码通过 NativeSdk.Login 拿到它，再包成 ILoginSdk（NativeLoginSdk）。弹界面的调用不限时；只走网络的（初始化、自动登录、登出）
    /// 按 SystemSettings 的 SDK 时限。取消、失败都不抛异常（ct 取消时抛 OperationCanceledException）。仅限主线程。
    /// </summary>
    public interface INativeLogin
    {
        /// <summary>这个平台有没有原生 SDK。没有时调什么都回"不可用"。</summary>
        bool IsAvailable { get; }

        string Name { get; }

        /// <summary>渠道名（游戏服务器按它选验证器，SdkLogin.channel）。</summary>
        string Channel { get; }

        /// <summary>退出游戏时要不要弹 SDK 自己的退出框（国内安卓渠道一般要求）。</summary>
        bool HasExitUi { get; }

        /// <summary>初始化（配置在 NativeSdkConfig：SDK 服务器地址、是不是开发包、时限）。成功返回 null，失败返回原因（给开发者看）。</summary>
        UniTask<string> InitAsync(CancellationToken ct);

        /// <summary>拉起 SDK 的登录界面。</summary>
        UniTask<NativeLoginResult> LoginAsync(CancellationToken ct);

        /// <summary>拉起 SDK 的注册界面（注册成功即登录）。</summary>
        UniTask<NativeLoginResult> RegisterAsync(CancellationToken ct);

        /// <summary>不弹界面，用 SDK 存着的凭证登录（会向 SDK 服务器换新的，同时拿到给游戏的凭证）。没有存过、存着的已经失效时回 NoCredential。</summary>
        UniTask<NativeLoginResult> AutoLoginAsync(CancellationToken ct);

        /// <summary>登出：清掉存着的凭证（以后不再自动登录）。返回原生有没有确认（通知不到也算登出了）。</summary>
        UniTask<bool> LogoutAsync(CancellationToken ct);

        /// <summary>弹 SDK 的退出框。canSwitchAccount = false 时（还没登录）没有"切换账号"。没有退出框时回 Cancel。</summary>
        UniTask<NativeExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct);

        /// <summary>
        /// 上报角色信息（建角色、进游戏、升级时；国内渠道普遍要求）。成功返回 null，失败返回原因（给开发者看）。
        /// 只走网络（按 SDK 时限）。本项目的 SDK 只查字段、打日志。
        /// </summary>
        UniTask<string> ReportRoleAsync(NativeRoleReport report, CancellationToken ct);

        /// <summary>SDK 自己登出了（比如在它的悬浮窗里点了退出登录）：游戏要跟着回登录界面。参数是原因（给开发者看）。主线程。</summary>
        event Action<string> LoggedOut;

        /// <summary>
        /// SDK 里切换了账号（悬浮窗里的切换账号）：参数是新账号的登录结果（Success，带 userId 和给游戏服务器的凭证）。
        /// 游戏要回登录界面、直接用它登录。主线程。
        /// </summary>
        event Action<NativeLoginResult> AccountSwitched;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// 测试用：让下一次 action（"login" / "register" / "exit"）不弹界面，直接给出 outcome——登录 / 注册是 "success"（用 account、password
        /// 照样向 SDK 服务器登录 / 注册）/ "cancelled" / "failed"，退出框是 "exit" / "switch_account" / "cancel"。只在开发包的原生 SDK 里生效。
        /// </summary>
        void DevSetTestOutcome(string action, string outcome, string account = null, string password = null);

        /// <summary>
        /// 测试用：触发悬浮窗里的操作，返回原生回的 result——"switch"（切换账号：登录那一步按 DevSetTestOutcome("switch", ...) 给的走，
        /// 结果走 AccountSwitched；回 success / cancelled / failed）、"logout"（退出登录，走 LoggedOut；回 success）、"state"（回 visible / hidden）。
        /// 只在开发包的原生 SDK 里生效；没有原生 SDK 时回 not_available。
        /// </summary>
        UniTask<string> DevFloatActionAsync(string action, CancellationToken ct);
#endif
    }
}
