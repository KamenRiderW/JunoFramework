using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录 SDK 那边登出、切换账号时，游戏跟着回到登录场景，换了的账号直接登录。
    /// 从游戏层挪进框架，渠道的要求。
    /// 启动时自动装上，整个应用期间订阅。日志打 [Login]。
    /// - **SDK 自己登出了**（SdkLoggedOutEvent：比如在 SDK 的悬浮窗里点了退出登录）：用 SDK 登录的玩家在游戏里时，提示一句、结束当前玩家、
    ///   回登录场景（GameFlow.ReturnToLoginAsync；SDK 已经登出了，不再让它登出一次）。没登录、账号密码登录的不管。记下的新凭证丢掉。
    /// - **SDK 里切换了账号**（SdkAccountSwitchedEvent，带新账号的凭证）：记在 Contracts 的 SdkPendingCredentials 里（又来一次就换成最新的）。
    ///   用 SDK 登录的玩家在游戏里时，提示一句、回登录场景，登录场景进来时直接用它登录（LoginEntry）；还没进游戏时通知登录场景
    ///   （SdkPendingCredentials.PendingCredentialArrived）。账号密码登录的玩家在游戏里（开发包）：不管。凭证是一次性的票据，记下的只给登录场景用一次。
    /// 都是马上回登录场景、不弹框：账号已经变了，渠道一般要求马上回（见 docs/decisions/protocol-tables-and-server.md）。
    /// </summary>
    public static class SdkAccountWatcher
    {
        static readonly TextKey LoggedOutKey = new TextKey("Login.SdkLoggedOut");
        static readonly TextKey SwitchedKey = new TextKey("Login.SdkSwitched");

        /// <summary>SDK 登出时给玩家的提示。</summary>
        public static string LoggedOutMessage => GameText.Get(LoggedOutKey);

        /// <summary>在 SDK 里切换了账号、游戏回登录场景重新登录时给玩家的提示。</summary>
        public static string SwitchedMessage => GameText.Get(SwitchedKey);

        /// <summary>到现在为止因为 SDK 登出而回登录场景的次数（测试用）。</summary>
        public static int HandledCount { get; private set; }

        /// <summary>到现在为止因为 SDK 里切换了账号而从游戏里回登录场景的次数（测试用）。</summary>
        public static int SwitchedCount { get; private set; }

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            EventBus.Global.Subscribe<SdkLoggedOutEvent>(OnLoggedOut);
            EventBus.Global.Subscribe<SdkAccountSwitchedEvent>(OnSwitched);
        }

        static void OnLoggedOut(SdkLoggedOutEvent e)
        {
            var pending = SdkPendingCredentials.Peek();
            if (pending != null)
            {
                GameLog.Info($"[Login] The login SDK logged out; the switched account's credential ({pending}) is dropped.");
                SdkPendingCredentials.Clear();
            }
            if (!PlayerSession.IsActive || !PlayerSession.ViaSdk)
            {
                GameLog.Info($"[Login] The login SDK logged out ({e.Reason}); no SDK player in the game, nothing to do.");
                return;
            }
            HandledCount++;
            GameLog.Info($"[Login] The login SDK logged out ({e.Reason}); returning to the login scene.");
            NoticeCenter.Show(LoggedOutMessage);
            ReturnToLoginAsync(false).Forget();
        }

        static void OnSwitched(SdkAccountSwitchedEvent e)
        {
            if (PlayerSession.IsActive && !PlayerSession.ViaSdk)
            {
                GameLog.Info($"[Login] The login SDK switched to {e.Credential}; the player in the game did not log in with the SDK, nothing to do.");
                return;
            }
            SdkPendingCredentials.Put(e.Credential);
            if (!PlayerSession.IsActive)
            {
                GameLog.Info($"[Login] The login SDK switched to {e.Credential}; the login scene logs in with it.");
                SdkPendingCredentials.NotifyArrived();
                return;
            }
            SwitchedCount++;
            GameLog.Info($"[Login] The login SDK switched to {e.Credential}; returning to the login scene to log in with it.");
            NoticeCenter.Show(SwitchedMessage);
            ReturnToLoginAsync(true).Forget();
        }

        /// <summary>
        /// 回登录场景并看结果：失败时不丢凭证（切换账号的凭证还在，登录场景以后还能用；登出的没有凭证）、给玩家重试/退出的兜底。
        /// keepPending 只影响日志措辞。
        /// </summary>
        static async UniTaskVoid ReturnToLoginAsync(bool keepPending)
        {
            if (await GameFlow.ReturnToLoginAsync()) return;
            GameLog.Error(keepPending
                ? "[Login] Returning to the login scene after the account switch failed twice; the new credential is kept."
                : "[Login] Returning to the login scene after the SDK logged out failed twice.");
            GameFlow.ShowLoginFailureAsync().Forget();
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            HandledCount = 0;
            SwitchedCount = 0; // 待用凭证和 PendingCredentialArrived 由 Contracts 的 SdkPendingCredentials 自己重置
        }
    }
}
