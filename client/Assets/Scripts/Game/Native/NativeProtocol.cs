namespace JunoFramework.Game.Native
{
    /// <summary>
    /// C# 和原生 SDK 之间的约定：消息种类、结果取值和结果怎么翻译，安卓和 iOS 两边都照它写。
    /// 消息种类是 kind，结果取值是 result。安卓（Java）、iOS（.mm）两边都按这一份写，
    /// 改了要两边一起改（原生代码改了要发新安装包）。
    /// </summary>
    public static class NativeProtocol
    {
        /// <summary>本项目自己的 SDK 的渠道名（游戏服务器按它验证令牌）。</summary>
        public const string Channel = "junoframework";

        // ---- kind ----
        public const string LoginInit = "login.init";
        public const string LoginLogin = "login.login";
        public const string LoginRegister = "login.register";
        public const string LoginAuto = "login.autoLogin";
        public const string LoginLogout = "login.logout";
        public const string LoginExit = "login.exit";

        /// <summary>原生主动发的通知：SDK 自己登出了（error 是原因）。</summary>
        public const string LoginLoggedOut = "login.loggedOut";

        /// <summary>上报角色信息（参数是 NativeRoleReport 的 JSON）：success / failed。</summary>
        public const string LoginReportRole = "login.reportRole";

        /// <summary>原生主动发的通知：SDK 里切换了账号（悬浮窗），带新账号的 userId、token（result = success）。</summary>
        public const string LoginSwitched = "login.switched";

        /// <summary>测试钩子（只在开发包里）：触发悬浮窗里的操作，result 见 FloatVisible / FloatHidden 或 success / failed。</summary>
        public const string LoginDevFloat = "login.devFloat";

        public const string AdsInit = "ads.init";
        public const string AdsRewarded = "ads.rewarded";
        public const string AdsInterstitial = "ads.interstitial";

        /// <summary>
        /// 原生主动发的通知：安卓的返回键按了一下（result = pressed）。发的是框架自己的安卓库
        /// （Assets/Plugins/Android/JunoFrameworkPlatform.androidlib，不是 SDK），C# 这边是 NativeBackKey。
        /// </summary>
        public const string AppBack = "app.back";

        // ---- result ----
        public const string BackPressed = "pressed";
        public const string Success = "success";
        public const string Cancelled = "cancelled";
        public const string Failed = "failed";
        public const string NoCredential = "no_credential";
        public const string Exit = "exit";
        public const string SwitchAccount = "switch_account";
        public const string Cancel = "cancel";
        public const string Rewarded = "rewarded";
        public const string Closed = "closed";
        public const string NotReady = "not_ready";
        public const string NotAvailable = "not_available";
        public const string FloatVisible = "visible";
        public const string FloatHidden = "hidden";

        // ---- 上报角色信息的事件（NativeRoleReport.roleEvent） ----
        public const string RoleCreate = "createRole";
        public const string RoleEnterGame = "enterGame";
        public const string RoleLevelUp = "levelUp";

        public static NativeLoginResult ToLoginResult(NativeMessage message)
        {
            switch (message.result)
            {
                case Success:
                    return string.IsNullOrEmpty(message.userId) || string.IsNullOrEmpty(message.token)
                        ? NativeLoginResult.Of(NativeLoginStatus.Failed, "the SDK reported success without a user ID or token")
                        : NativeLoginResult.Succeeded(message.userId, message.token);
                case Cancelled: return NativeLoginResult.Of(NativeLoginStatus.Cancelled);
                case NoCredential: return NativeLoginResult.Of(NativeLoginStatus.NoCredential);
                case NotAvailable: return NativeLoginResult.Of(NativeLoginStatus.NotAvailable, message.error);
                default: return NativeLoginResult.Of(NativeLoginStatus.Failed, string.IsNullOrEmpty(message.error) ? $"result '{message.result}'" : message.error);
            }
        }

        /// <summary>只要成不成的请求（上报角色信息）：成功回 null，否则回原因。</summary>
        public static string ToError(NativeMessage message) =>
            message.result == Success ? null : string.IsNullOrEmpty(message.error) ? $"result '{message.result}'" : $"{message.result}: {message.error}";

        public static NativeExitChoice ToExitChoice(NativeMessage message)
        {
            switch (message.result)
            {
                case Exit: return NativeExitChoice.Exit;
                case SwitchAccount: return NativeExitChoice.SwitchAccount;
                default: return NativeExitChoice.Cancel; // 取消、失败、超时都当没选
            }
        }

        public static NativeAdResult ToAdResult(NativeMessage message)
        {
            switch (message.result)
            {
                case Rewarded: return NativeAdResult.Rewarded;
                case Closed: return NativeAdResult.Closed;
                case NotReady: return NativeAdResult.NotReady;
                case NotAvailable: return NativeAdResult.NotAvailable;
                default: return NativeAdResult.Failed;
            }
        }
    }
}
