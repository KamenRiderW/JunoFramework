using JunoFramework.Game.Hot;
using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Dev.Hot;
using JunoFramework.Game.Login;
using JunoFramework.Game.Tables;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.Service;
using JunoFramework.Shared;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Login 组：测登录场景和登录服务，账号密码登录、登录 SDK、服务器拒绝和超时都走一遍。
    /// 起连本机的游戏服务器。测的有：进登录场景时订阅、离开后自动注销；本地检查空输入；
    /// 账号名只用 ASCII（输入框过滤、本地检查、状态行样式，第 8 项）；新账号自动注册并进主场景（PlayerSession、主界面的玩家名字）；密码错误；老账号再登录；
    /// 开发者面板让服务器不回（客户端登录超时）、拒绝；登录服务本身（不合规则的输入、登录中再登录、伪造的 SDK 令牌）；SDK 取消 / 出错 / 成功；
    /// 服务器等 SDK 验证的结果（开发指令 next-external）：验证慢的时候断线重连只进一次游戏、验证出错和不回都是"服务器拒绝"；
    /// SDK 登录才上报角色信息（账号密码登录不报）；PlayerSession.Began 的订阅者抛异常不打断进游戏；
    /// 服务器存了三个测试账号（最后用开发指令删掉）。
    /// **要开着本机的游戏服务器（开发模式）**。通过界面操作（给输入框填字、点按钮），走的是和玩家一样的路径；回登录场景用 GameFlow.ReturnToLoginAsync（和真的一样断开连接）。
    /// 用测试专用的账号，开始和结束时用开发指令删掉；临时把登录超时调短，结束时还原。
    /// 不挂在场景里：它会切场景。用法：从 Boot 启动后 new GameObject("LoginSmokeTest").AddComponent&lt;LoginSmokeTest&gt;()
    /// （Run Smoke Tests 会自动跑）；测试结束时停在通用主场景（以 SDK 测试账号登录，服务器上的账号已经删了）。
    /// 结果看 Console 里的 [LoginSmokeTest] 日志。预期的额外日志：1 条 [Login] 警告（让服务器不回时的登录超时）、1 条 [Net] 警告（等 SDK 验证时断线）、
    /// 1 条 [Session] 错误（故意抛异常的 Began 订阅者）。
    /// 整组的登录时限是 3 秒（只有"Login: Timeout"那例要短的，其余照样用它：服务器偶发的卡顿会在这里撞见，失败时看服务器日志里的 [Logic] 警告）。
    /// </summary>
    public class LoginSmokeTest : MonoBehaviour
    {
        const string Tag = "[LoginSmokeTest]";

        const string Account = PublicTestAccounts.Login;
        const string Password = PublicTestAccounts.Password;
        const string SdkUser = PublicTestAccounts.LoginSdkUser;
        const string WaitUser = PublicTestAccounts.LoginWaitUser;
        const float TestLoginTimeout = 3f;
        static string SdkAccount => $"{FakeLoginSdk.Channel}:{SdkUser}";
        static string WaitAccount => $"{FakeLoginSdk.Channel}:{WaitUser}";

        NetLoginService _login;
        FakeLoginSdk _sdk;
        ILoginSdk _sdkBefore;
        int _enterBaseline, _failedBaseline;
        string _firstPlayerId;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            float timeout = 0f, sdkLatency = 0f;
            string sdkUser = null;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady || DevOverlay.Instance == null)
                {
                    Debug.LogError("[LoginSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                _login = GameServices.Login as NetLoginService;
                if (_login == null)
                {
                    Debug.LogError("[LoginSmokeTest] FAIL: the login service is not NetLoginService");
                    return;
                }
                // 单独跑时（不经过 SmokeTestRunner）安卓开发包上是真 SDK：这一组按假 SDK 写，临时换上，结束时换回来。
                _sdk = GameServices.LoginSdk as FakeLoginSdk;
                if (_sdk == null)
                {
                    _sdk = new FakeLoginSdk();
                    _sdkBefore = GameServices.DevReplaceLoginSdk(_sdk);
                }
                timeout = _login.TimeoutSeconds;
                sdkLatency = _sdk.Latency;
                sdkUser = _sdk.UserId;
                _login.TimeoutSeconds = TestLoginTimeout;
                _sdk.Latency = 0.2f;
                _sdk.UserId = SdkUser;
                await DevCommand("delete-account", Account);
                await DevCommand("delete-account", SdkAccount);
                await DevCommand("delete-account", WaitAccount);
                _sdk.RoleReports.Clear();

                await EnterLoginScene();
                await EmptyInputCheckedLocally();
                await AccountNameIsAscii();
                await BackAsksToQuit();
                await NewAccountEntersGame();
                await WrongPassword();
                await ExistingAccount();
                await SimulatedTimeoutAndReject();
                await BackToMainWhenNotLoggedIn();
                await ServiceDirectly();
                await SdkCancelledAndFailed();
                await SdkVerificationWaits();
                await SdkLogin();
                await ServerStoredAccounts();

                Debug.Log("[LoginSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[LoginSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                if (_login != null) _login.TimeoutSeconds = timeout;
                if (_sdk != null)
                {
                    _sdk.Latency = sdkLatency;
                    _sdk.UserId = sdkUser;
                    _sdk.NextOutcome = FakeSdkOutcome.Success;
                }
                if (_sdkBefore != null && GameServices.HasLoginSdk) GameServices.DevReplaceLoginSdk(_sdkBefore);
                Destroy(gameObject);
            }
        }

        async UniTask EnterLoginScene()
        {
            Debug.Log("[LoginSmokeTest] -- EnterLoginScene");
            // 登录、成长服务自己一直订阅着进入游戏的事件（整个应用期间）：比较进场景前后的差。
            _enterBaseline = EventBus.Global.SubscriberCount<EnterGameEvent>();
            _failedBaseline = EventBus.Global.SubscriberCount<LoginFailedEvent>();
            bool wasInLogin = Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login;
            var entry = await GoToLoginScene();
            if (wasInLogin)
            {
                // 已经在登录场景（少见）：基准里含着它的订阅
                _enterBaseline--;
                _failedBaseline--;
            }
            Check(entry != null && entry.HasEntered && entry.Hud != null && entry.Hud.gameObject.activeInHierarchy && !entry.Hud.IsBusy
                  && entry.PreloadLabels.Count == 1 && entry.PreloadLabels[0] == AssetLabels.Preload_Login,
                "the login scene is entered by key: its entry shows the login form (preload label from the scene file)");
            Check(EventBus.Global.SubscriberCount<EnterGameEvent>() == _enterBaseline + 1 && EventBus.Global.SubscriberCount<LoginFailedEvent>() == _failedBaseline + 1,
                $"entering the login scene subscribes EnterGameEvent and LoginFailedEvent (the services' own subscriptions excluded: {_enterBaseline}, {_failedBaseline})");
            // 第 6 项补充 2：飘字、确认弹窗在 UI_Common 组、打了 Preload_Login，进登录场景前就下载、预加载了（退出确认、提示在这里也能用）。
            Check(GlobalRef(UiManager.ToastKey) > 0 && GlobalRef(UiManager.ConfirmPopupKey) > 0,
                "the login scene preloads the toast and the confirm popup (UI_Common with Preload_Login), before the main scene was ever visited");
        }

        /// <summary>登录场景没开窗口时按返回键：确认退出，再按返回键取消、不退出（第 5 项补充 2）；WebGL 上不处理。都是 1 项 PASS。</summary>
        static async UniTask BackAsksToQuit()
        {
            Debug.Log("[LoginSmokeTest] -- BackAsksToQuit");
            var ui = Services.Ui;
            int quits = 0;
            var original = GameFlow.QuitAction;
            GameFlow.QuitAction = () => quits++;
            try
            {
                bool handled = ui.HandleBack();
                bool ok;
                if (GameFlow.CanQuit)
                {
                    ConfirmPopup popup = null;
                    await SmokeTest.WaitUntil(Tag, () => (popup = ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 5f);
                    bool asked = handled && popup != null && popup.TitleText == GameFlow.QuitTitle;
                    bool cancelled = ui.HandleBack() && !ui.IsOpen(UiManager.ConfirmPopupKey);
                    await UniTask.NextFrame();
                    ok = asked && cancelled && quits == 0;
                }
                else
                {
                    await UniTask.NextFrame();
                    ok = !handled && !ui.IsOpen(UiManager.ConfirmPopupKey);
                }
                Check(ok, GameFlow.CanQuit
                    ? "in the login scene the back key asks to quit; back again cancels without quitting"
                    : "this platform can't quit (WebGL): the back key does nothing in the login scene");
            }
            finally
            {
                GameFlow.QuitAction = original;
            }
        }

        static async UniTask EmptyInputCheckedLocally()
        {
            Debug.Log("[LoginSmokeTest] -- EmptyInputCheckedLocally");
            var hud = CurrentHud();
            int failedBefore = EventBus.Global.PublishCount<LoginFailedEvent>();
            int sentBefore = GameServices.Net.SentRequestCount;
            await Submit(hud, "  ", Password);
            bool noAccount = hud.StatusText == LoginEntry.EmptyAccountMessage && hud.IsShowingError && !hud.IsBusy && !GameServices.Login.IsLoggingIn;
            await Submit(hud, Account, "");
            bool noPassword = hud.StatusText == LoginEntry.EmptyPasswordMessage && !GameServices.Login.IsLoggingIn;
            Check(noAccount && noPassword && EventBus.Global.PublishCount<LoginFailedEvent>() == failedBefore && GameServices.Net.SentRequestCount == sentBefore,
                "an empty account / password is reported on the form without sending a request");
        }

        /// <summary>账号名只用 ASCII：输入框丢掉不允许的字符；本地检查整个账号名、不发请求；状态行按普通 / 出错换样式。</summary>
        static async UniTask AccountNameIsAscii()
        {
            Debug.Log("[LoginSmokeTest] -- AccountNameIsAscii");
            var hud = CurrentHud();
            var validate = hud.AccountField.onValidateInput;
            bool filters = validate != null && validate("", 0, '中') == '\0' && validate("", 0, ' ') == '\0' && validate("", 0, ':') == '\0'
                           && validate("", 0, '-') == '\0' && validate("", 0, '.') == '\0' && validate("", 0, '@') == '\0'
                           && validate("", 0, 'a') == 'a' && validate("", 0, 'Z') == 'Z' && validate("", 0, '7') == '7' && validate("", 0, '_') == '_';
            Check(filters && !AccountName.IsValid("玩家01"), "the account field drops characters other than letters, digits and _ (Chinese, space, ':', '-', '.', '@')");

            int failedBefore = EventBus.Global.PublishCount<LoginFailedEvent>();
            // 代码直接设 text 不经过输入框的过滤（TextMeshPro 3.0.7），正好测本地检查。
            await Submit(hud, "玩家01", Password);
            bool rejected = hud.StatusText == LoginEntry.InvalidAccountMessage && hud.IsShowingError && hud.StatusStyle == LoginHud.ErrorStatusStyle
                            && !hud.IsBusy && !GameServices.Login.IsLoggingIn && EventBus.Global.PublishCount<LoginFailedEvent>() == failedBefore;
            hud.ShowIdle();
            Check(rejected && hud.StatusStyle == LoginHud.NormalStatusStyle,
                "a non-ASCII account is reported on the form in the error style without sending a request; the normal style comes back");
        }

        async UniTask NewAccountEntersGame()
        {
            Debug.Log("[LoginSmokeTest] -- NewAccountEntersGame");
            var hud = CurrentHud();
            await Submit(hud, Account, Password);
            Check(hud.IsBusy && hud.StatusText == LoginEntry.LoggingInMessage && !hud.LoginButton.interactable && !hud.AccountField.interactable
                  && GameServices.Login.IsLoggingIn,
                "logging in locks the form and shows progress");

            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            _firstPlayerId = player?.PlayerId;
            Check(entered && player != null && player.Account == Account && player.Name == Account && player.IsNewPlayer && player.LoginCount == 1,
                $"a new account is registered by the server on first login; EnterGameEvent initializes PlayerSession and switches to the main scene ({player})");
            var main = Services.Scenes.CurrentEntry as MainEntry;
            Check(main != null && main.Hud != null && main.Hud.PlayerText == $"{Account}    Lv.1",
                $"the main scene shows the player ('{(main != null && main.Hud != null ? main.Hud.PlayerText : null)}')");
            Check(EventBus.Global.SubscriberCount<EnterGameEvent>() == _enterBaseline && EventBus.Global.SubscriberCount<LoginFailedEvent>() == _failedBaseline,
                "leaving the login scene unsubscribed its handlers automatically (bound to the scene's lifetime)");
            Check(!string.IsNullOrEmpty(GameTables.DataVersion) && _login.ServerTablesVersion == GameTables.DataVersion,
                $"the server reports the same table data version as this client ('{_login.ServerTablesVersion}' / '{GameTables.DataVersion}', Version.TbVersion)");
        }

        async UniTask WrongPassword()
        {
            Debug.Log("[LoginSmokeTest] -- WrongPassword");
            await GoToLoginScene();
            var hud = CurrentHud();
            await Submit(hud, Account, "wrong");
            await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 10f);
            Check(hud.StatusText == LoginEntry.MessageFor(LoginFailureReason.WrongPassword) && hud.IsShowingError && hud.LoginButton.interactable
                  && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login && PlayerSession.Player == null,
                "a wrong password shows the reason and stays on the login scene (returning to it ended the session); the form can be used again");
        }

        async UniTask ExistingAccount()
        {
            Debug.Log("[LoginSmokeTest] -- ExistingAccount (expect 1 [Session] error)");
            // PlayerSession.Began 的订阅者抛异常：只打错误日志，不打断进主场景
            bool thrown = false;
            Action throwing = () =>
            {
                thrown = true;
                throw new InvalidOperationException("expected test exception from a PlayerSession.Began handler");
            };
            PlayerSession.Began += throwing;
            try
            {
                await Submit(CurrentHud(), Account, Password);
                bool entered = await WaitForMain();
                var player = PlayerSession.Player;
                Check(entered && player != null && !player.IsNewPlayer && player.LoginCount == 2 && player.PlayerId == _firstPlayerId,
                    $"logging in again with the right password enters the same player (login #2, not new) ({player})");
                Check(thrown && entered, "a PlayerSession.Began handler that throws is only logged; the game is entered all the same");
            }
            finally
            {
                PlayerSession.Began -= throwing;
            }
        }

        async UniTask SimulatedTimeoutAndReject()
        {
            Debug.Log("[LoginSmokeTest] -- SimulatedTimeoutAndReject (expect 1 [Login] warning)");
            await GoToLoginScene();
            var hud = CurrentHud();
            DevOverlay.Instance.ClickAction(LoginDevActions.TimeoutAction);
            float start = Time.realtimeSinceStartup;
            await Submit(hud, Account, Password);
            await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, TestLoginTimeout + 5f);
            float elapsed = Time.realtimeSinceStartup - start;
            Check(hud.StatusText == LoginEntry.MessageFor(LoginFailureReason.Timeout) && elapsed >= TestLoginTimeout - 0.05f && !GameServices.Login.IsLoggingIn,
                $"developer panel 'Login: Timeout': the server does not answer the next login, which fails after the client's timeout ({elapsed:F2} s)");

            DevOverlay.Instance.ClickAction(LoginDevActions.RejectAction);
            await Submit(hud, Account, Password);
            await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 10f);
            Check(hud.StatusText == LoginEntry.MessageFor(LoginFailureReason.ServerRejected) && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login,
                "developer panel 'Login: Reject': the next login is rejected by the server");
        }

        /// <summary>
        /// 开发者面板的 Back to Main 没登录时（修的，原来会不登录进主场景）：在登录场景里只提示先登录、不切场景；
        /// 在别的场景（从登录场景点 Sandbox 进的试验场景）回登录场景。
        /// </summary>
        async UniTask BackToMainWhenNotLoggedIn()
        {
            Debug.Log("[LoginSmokeTest] -- BackToMainWhenNotLoggedIn");
            await GoToLoginScene();
            var overlay = DevOverlay.Instance;
            overlay.ClickAction(GameplayDevActions.BackToMainAction);
            await UniTask.Yield();
            Check(DevOverlay.IsDialogShowing && overlay.CurrentDialogDetails == GameplayDevActions.LogInFirstMessage
                  && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login && !Services.Scenes.IsLoading,
                "developer panel 'Back to Main' in the login scene without a player only asks to log in first (no scene switch)");
            if (DevOverlay.IsDialogShowing) overlay.ClickDialogButton(0);

            overlay.ClickAction(SandboxEntry.ActionLabel);
            bool inSandbox = await SmokeTest.WaitFor(() => Services.Scenes.CurrentEntry is SandboxEntry && !Services.Scenes.IsLoading, 30f);
            overlay.ClickAction(GameplayDevActions.BackToMainAction);
            bool inLogin = await SmokeTest.WaitFor(() => Services.Scenes.CurrentEntry is LoginEntry && !Services.Scenes.IsLoading, 30f);
            Check(inSandbox && inLogin && PlayerSession.Player == null,
                $"'Back to Main' in another scene without a player goes to the login scene, not the main scene (sandbox {inSandbox}, login {inLogin})");
        }

        async UniTask ServiceDirectly()
        {
            Debug.Log("[LoginSmokeTest] -- ServiceDirectly");
            var failures = new List<LoginFailureReason>();
            bool loggingInSeenByHandler = true;
            using (EventBus.Global.Subscribe<LoginFailedEvent>(e =>
                   {
                       failures.Add(e.Reason);
                       loggingInSeenByHandler = GameServices.Login.IsLoggingIn;
                   }))
            {
                bool first = GameServices.Login.Login("", "x");
                bool second = GameServices.Login.Login(Account, Password);
                await SmokeTest.WaitUntil(Tag, () => failures.Count == 1, 10f);
                Check(first && !second && failures.Count == 1 && failures[0] == LoginFailureReason.InvalidInput && !loggingInSeenByHandler,
                    "while a login is in flight another one is refused; the result arrives after IsLoggingIn is false again");

                GameServices.Login.Login("a:b", "x");
                await SmokeTest.WaitUntil(Tag, () => failures.Count == 2, 10f);
                GameServices.Login.Login("玩家01", "x");
                await SmokeTest.WaitUntil(Tag, () => failures.Count == 3, 10f);
                GameServices.Login.LoginWithSdk(new SdkCredential(FakeLoginSdk.Channel, SdkUser, "forged-token"));
                await SmokeTest.WaitUntil(Tag, () => failures.Count == 4, 10f);
                Check(failures.Count == 4 && failures[1] == LoginFailureReason.InvalidInput && failures[2] == LoginFailureReason.InvalidInput
                      && failures[3] == LoginFailureReason.InvalidSdkToken,
                    "the server rejects an account with ':', a non-ASCII account (the shared AccountName rule) and a forged SDK token");
            }
        }

        async UniTask SdkCancelledAndFailed()
        {
            Debug.Log("[LoginSmokeTest] -- SdkCancelledAndFailed");
            var hud = CurrentHud();
            hud.ShowIdle();
            int failedBefore = EventBus.Global.PublishCount<LoginFailedEvent>();
            bool sentRequest = false;

            _sdk.NextOutcome = FakeSdkOutcome.Cancelled;
            await SmokeTest.PressAsync(hud.SdkButton);
            bool waiting = hud.IsBusy && hud.StatusText == LoginEntry.WaitingForSdkMessage;
            float deadline = Time.realtimeSinceStartup + 5f;
            while (hud.IsBusy && Time.realtimeSinceStartup < deadline)
            {
                sentRequest |= GameServices.Login.IsLoggingIn;
                await UniTask.NextFrame();
            }
            Check(waiting && hud.StatusText == LoginEntry.SdkCancelledMessage && !sentRequest,
                "SDK login waits for the SDK; when the player cancels it, no login request is sent");

            _sdk.NextOutcome = FakeSdkOutcome.Failed;
            await SmokeTest.PressAsync(hud.SdkButton);
            await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 5f);
            Check(hud.StatusText == LoginEntry.SdkFailedMessage && EventBus.Global.PublishCount<LoginFailedEvent>() == failedBefore,
                "an SDK error is shown on the form (no server round trip)");
        }

        /// <summary>
        /// 服务器等 SDK 验证的结果（假 SDK 也走这条路）：开发指令 next-external 让下一次验证慢、出错、不回。
        /// 慢的时候断线：客户端重连、按原编号重发，服务器不再收、结果出来后发到新的连接，只进一次游戏。出错、不回（等到服务器的时限）：服务器拒绝。
        /// </summary>
        async UniTask SdkVerificationWaits()
        {
            Debug.Log("[LoginSmokeTest] -- SdkVerificationWaits (expect 1 [Net] warning)");
            _sdk.UserId = WaitUser;
            try
            {
                var hud = CurrentHud();
                hud.ShowIdle();
                int entersBefore = EventBus.Global.PublishCount<EnterGameEvent>();
                int failsBefore = EventBus.Global.PublishCount<LoginFailedEvent>();
                await DevCommand("next-external", "slow", "1500");
                await SmokeTest.PressAsync(hud.SdkButton);
                bool sent = await SmokeTest.WaitFor(() => GameServices.Login.IsLoggingIn, 5f);
                await UniTask.Delay(TimeSpan.FromSeconds(0.4), DelayType.Realtime);
                GameServices.Net.DevDropConnection(); // 服务器还在等验证的结果
                bool entered = await WaitForMain();
                await UniTask.Delay(TimeSpan.FromSeconds(0.3), DelayType.Realtime);
                var player = PlayerSession.Player;
                Check(sent && entered && player != null && player.Account == WaitAccount && EventBus.Global.PublishCount<EnterGameEvent>() == entersBefore + 1
                      && EventBus.Global.PublishCount<LoginFailedEvent>() == failsBefore,
                    $"the server waits for the SDK's verification; the connection drops meanwhile, the client resumes and resends, and the game is entered once ({player})");

                await GoToLoginScene();
                hud = CurrentHud();
                await DevCommand("next-external", "fail");
                await SmokeTest.PressAsync(hud.SdkButton);
                await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 10f);
                Check(hud.StatusText == LoginEntry.MessageFor(LoginFailureReason.ServerRejected) && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login,
                    "when the SDK's verification fails (the channel's server is down), the server rejects the login ('try again later')");

                _login.TimeoutSeconds = 15f; // 服务器等 5 秒（GameServer:ExternalWaitSeconds），客户端要等得比它久
                float start = Time.realtimeSinceStartup;
                await DevCommand("next-external", "hang");
                await SmokeTest.PressAsync(hud.SdkButton);
                await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 12f);
                float elapsed = Time.realtimeSinceStartup - start;
                Check(hud.StatusText == LoginEntry.MessageFor(LoginFailureReason.ServerRejected) && elapsed >= 4.5f && elapsed < 10f,
                    $"when the SDK's verification gets no answer, the server gives up at its time limit and rejects the login ({elapsed:F1} s)");
            }
            finally
            {
                _login.TimeoutSeconds = TestLoginTimeout;
                _sdk.UserId = SdkUser;
            }
        }

        async UniTask SdkLogin()
        {
            Debug.Log("[LoginSmokeTest] -- SdkLogin");
            int reportsBefore = _sdk.RoleReports.Count;
            await SmokeTest.PressAsync(CurrentHud().SdkButton);
            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            Check(entered && player != null && player.Account == SdkAccount && player.Name == "Guest-" + SdkUser && player.IsNewPlayer,
                $"SDK login: the SDK's credential is sent to the server, which accepts the fake SDK in dev mode, creates the player and enters the game ({player})");
            // 账号密码登录的（前面几次）不报；SDK 登录的新角色报"建角色"再报"进游戏"
            await SmokeTest.WaitFor(() => _sdk.RoleReports.Count >= reportsBefore + 2, 3f);
            var reports = _sdk.RoleReports;
            Check(reportsBefore == 2 && reports[0].roleEvent == SdkRoleEvent.CreateRole && reports.Count == reportsBefore + 2 && reports[reportsBefore].roleEvent == SdkRoleEvent.CreateRole
                  && reports[reportsBefore + 1].roleEvent == SdkRoleEvent.EnterGame && player != null && reports[reportsBefore + 1].role.RoleId == player.PlayerId
                  && reports[reportsBefore + 1].role.RoleName == player.Name && reports[reportsBefore + 1].role.Level == GameplayServices.Growth.Growth.Value?.Level
                  && reports[reportsBefore + 1].role.ServerId == SystemSettings.Current.SdkServerId,
                $"role info goes to the login SDK only for SDK logins: create role + enter game for a new SDK player, nothing for account logins ({reports.Count} reports)");
        }

        static async UniTask ServerStoredAccounts()
        {
            Debug.Log("[LoginSmokeTest] -- ServerStoredAccounts");
            var (passwordOk, passwordMessage) = await DevCommand("delete-account", Account);
            var (sdkOk, sdkMessage) = await DevCommand("delete-account", SdkAccount);
            await DevCommand("delete-account", WaitAccount);
            Check(passwordOk && sdkOk && passwordMessage != null && passwordMessage.StartsWith("deleted") && sdkMessage != null && sdkMessage.StartsWith("deleted"),
                $"the server stored both test accounts (how it stores passwords is covered by the server's unit tests); deleted with a dev command ({passwordMessage}; {sdkMessage})");
        }

        // ---- 工具 ----

        /// <summary>和真的一样回登录场景：结束 PlayerSession、断开连接。</summary>
        static async UniTask<LoginEntry> GoToLoginScene()
        {
            await GameFlow.ReturnToLoginAsync();
            return Services.Scenes.CurrentEntry as LoginEntry;
        }

        /// <summary>发开发指令，等回复（没连着会先连上）；失败算一项 FAIL。</summary>
        static UniTask<(bool Ok, string Message)> DevCommand(string name, params string[] args) =>
            NetTestCommands.DevCommandAsync(Tag, GameServices.Net, name, args);

        static int GlobalRef(string key)
        {
            int total = 0;
            foreach (var info in Services.Assets.Snapshot())
                if (info.Key == key) total += info.RefCount;
            return total;
        }

        static LoginHud CurrentHud() => (Services.Scenes.CurrentEntry as LoginEntry)?.Hud
                                        ?? throw new InvalidOperationException("Not in the login scene.");

        /// <summary>和玩家一样：填输入框、点登录按钮。</summary>
        static async UniTask Submit(LoginHud hud, string account, string password)
        {
            hud.AccountField.text = account;
            hud.PasswordField.text = password;
            await SmokeTest.PressAsync(hud.LoginButton);
        }

        static UniTask<bool> WaitForMain() =>
            SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
