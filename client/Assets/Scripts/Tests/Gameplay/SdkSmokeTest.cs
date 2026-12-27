using System;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Ads;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.Native;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Sdk 组：要开着游戏服务器，测原生桥，登录 SDK 的登录、退出和切换账号，广告接口。
    /// 说明在 docs/platforms.md。**要开着本机的游戏服务器（开发模式）**。
    /// 所有环境：
    /// - 原生桥（NativeBridge.DevInject 当作原生发来消息）：按编号配对、配不上的丢掉、种类对不上按失败、超时、取消、已经取消的不登记、通知、
    ///   没人登记的通知、读不了的消息、打日志前去掉凭证；NativeProtocol 的翻译。
    /// - 启动时选的登录 SDK、广告服务对不对（安卓开发包是原生的，别的平台是假的 / 没有广告），要一次激励广告回 NotAvailable。
    /// - 原生 SDK 初始化失败时不算有退出框（返回键走游戏自己的确认框）。
    /// - 登录界面的 SDK 模式（用假 SDK 的测试口子模拟正式包的真 SDK）：自动登录（有 / 没有存着的凭证）、主界面退出登录、退出登录不会重复、取消不提示、注册、
    ///   SDK 的退出框（切换账号 / 退出 / 取消；WebGL 不能退出时不弹）、SDK 自己登出后回登录界面、SDK 不能用时只有账号密码、开发包里账号密码加 SDK 一行。
    /// - SDK 里切换账号（假 SDK 的测试口子）：游戏里、登录场景空闲时、服务器正在登时都换成新账号登录，切换后又登出就丢掉新凭证；
    ///  服务器正在登时 SDK 登出了不进游戏、先登出再切换的按切换走；PlayerSession.Ended 的订阅者抛异常照样断开；
    ///   上报角色信息（进游戏、建角色、升级；别的玩家的、没升级的不报）。
    /// - 回登录场景：单一 in-flight（切场景挂着时再调只加载一次）；登录时切换账号、游戏里切换账号、退出登录三条路
    ///   回登录两次都失败时各调用方的结果——登录界面恢复可操作、PlayerSession 结束、新凭证留着、最小重试/退出兜底；恢复后重试能用留着的凭证重新登录；无未观察异常。
    /// 安卓开发包上另外直接测原生 SDK（Java 那边的测试钩子，不弹界面）：注册、游戏服务器认它给的票据、同一张票据不能再用、登出后没有凭证、
    /// 密码错 / 登录 / 自动登录换新令牌和新票据、取消和失败、退出框三种选择、上报角色信息、悬浮窗（显示、切换账号后游戏用新票据登录、退出登录后游戏回登录场景）、
    /// 清理测试账号（共 11 项）。
    /// 不挂在场景里：它会切场景。结束时停在通用主场景（以假 SDK 的测试账号登录，服务器上的账号已经删了）。结果看 Console 里的 [SdkSmokeTest] 日志。
    /// 预期的额外日志：3 条 [Native] 警告（种类对不上、超时、没人登记的通知）、1 条 [Native] 错误（读不了的消息）、1 条 [Session] 错误（抛异常的 Ended 订阅者）、
    /// 3 条 [GameFlow] 警告、4 条 [GameFlow] 错误、2 条 [Login] 错误（回登录两次都失败的三个场景）。
    /// </summary>
    public sealed class SdkSmokeTest : MonoBehaviour
    {
        const string Tag = "[SdkSmokeTest]";
        const string FakeUser = PublicTestAccounts.SdkFakeUser;
        const string SecondUser = PublicTestAccounts.SdkSecondUser;
        static string FakeAccount => $"{FakeLoginSdk.Channel}:{FakeUser}";
        static string SecondAccount => $"{FakeLoginSdk.Channel}:{SecondUser}";
#if UNITY_ANDROID && !UNITY_EDITOR
        const string NativeAccount = PublicTestAccounts.SdkNative;
        const string NativeAccount2 = PublicTestAccounts.SdkNative2;
        const string NativePassword = PublicTestAccounts.SdkNativePassword;
#endif

        FakeLoginSdk _fake;
        int _quits;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            ILoginSdk sdkBefore = null;
            var quitBefore = GameFlow.QuitAction;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady || !GameServices.HasLoginSdk || DevOverlay.Instance == null)
                {
                    Debug.LogError("[SdkSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                await Bridge();
                Protocol();
                await PlatformServices();
#if UNITY_ANDROID && !UNITY_EDITOR
                await NativeSdkDirectly();
#endif
                GameFlow.QuitAction = () => _quits++;
                _fake = new FakeLoginSdk { Latency = 0.2f, UserId = FakeUser };
                sdkBefore = GameServices.DevReplaceLoginSdk(_fake);
                await DevCommand("delete-account", FakeAccount);
                await DevCommand("delete-account", SecondAccount);
                await SdkModeAutoLogin();
                await LogoutFromMain();
                await SdkModeCancelAndRegister();
                await LogoutOnlyOnce();
                await ExitDialogSwitchesAccount();
                await ExitDialogOnLoginScene();
                await SdkLoggedOutByItself();
                await SwitchInGame();
                await LevelUpReported();
                await SwitchOnLoginScene();
                await SwitchWhileLoggingIn();
                await LogoutWhileLoggingIn();
                EndedHandlerThrows();
                await LogoutThenSwitchWhileLoggingIn();
                await LogoutDropsSwitchedAccount();
                await ReturnToLoginSingleFlight();
                await LoginEntryReturnFailure();
                await SwitchInGameReturnFailure();
                await LogoutReturnFailure();
                await AutoLoginWithoutCredential();
                await OtherModes();
                await EndInMain();

                Debug.Log("[SdkSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[SdkSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                GameFlow.QuitAction = quitBefore;
                if (sdkBefore != null && GameServices.HasLoginSdk) GameServices.DevReplaceLoginSdk(sdkBefore);
                Destroy(gameObject);
            }
        }

        // ---- 原生桥 ----

        static async UniTask Bridge()
        {
            Debug.Log("[SdkSmokeTest] -- Bridge");
            var (id, result) = NativeBridge.Begin("test.echo", 0f, CancellationToken.None);
            NativeBridge.DevInject($"{{\"kind\":\"test.echo\",\"id\":{id},\"result\":\"success\",\"userId\":\"10001\",\"token\":\"t-1\"}}");
            var reply = await result;
            Check(reply.id == id && reply.result == "success" && reply.userId == "10001" && reply.token == "t-1" && NativeBridge.PendingCount == 0,
                "the bridge pairs a native reply with its request by ID and parses the JSON fields");

            int pending = NativeBridge.PendingCount, receivedBefore = NativeBridge.ReceivedCount;
            NativeBridge.DevInject("{\"kind\":\"test.echo\",\"id\":987654,\"result\":\"success\"}");
            Check(NativeBridge.ReceivedCount == receivedBefore + 1 && NativeBridge.PendingCount == pending, "a reply that matches no request is dropped (logged as info)");

            var (mismatchId, mismatched) = NativeBridge.Begin("test.kind", 0f, CancellationToken.None);
            NativeBridge.DevInject($"{{\"kind\":\"test.other\",\"id\":{mismatchId},\"result\":\"success\",\"userId\":\"1\",\"token\":\"t\"}}");
            var mismatch = await mismatched;
            Check(mismatch.result == NativeProtocol.Failed && mismatch.error != null && mismatch.error.StartsWith(NativeBridge.KindMismatchError) && NativeBridge.PendingCount == 0,
                $"a reply whose kind differs from the request's ends the request as failed (one [Native] warning; {mismatch})");

            var (lateId, timed) = NativeBridge.Begin("test.timeout", 0.3f, CancellationToken.None);
            var timeout = await timed;
            NativeBridge.DevInject($"{{\"kind\":\"test.timeout\",\"id\":{lateId},\"result\":\"success\"}}");
            Check(timeout.result == NativeProtocol.Failed && timeout.error == NativeBridge.TimeoutError && NativeBridge.PendingCount == 0,
                "a request with a time limit ends as failed / timeout when native code does not answer; the late reply is dropped (one [Native] warning)");

            using (var cts = new CancellationTokenSource())
            {
                var (_, cancellable) = NativeBridge.Begin("test.cancel", 0f, cts.Token);
                cts.Cancel();
                bool cancelled = false;
                try
                {
                    await cancellable;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Check(cancelled && NativeBridge.PendingCount == 0, "cancelling the token ends the wait with OperationCanceledException and forgets the request");
            }

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                int nextId = NativeBridge.DevNextId;
                bool threw = false;
                try
                {
                    NativeBridge.Begin("test.precancelled", 0f, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    threw = true;
                }
                Check(threw && NativeBridge.PendingCount == 0 && NativeBridge.DevNextId == nextId,
                    "a token that is already cancelled throws at Begin, so native code is never called and no request is registered");
            }

            NativeMessage notice = null;
            NativeBridge.Subscribe("test.notice", m => notice = m);
            NativeBridge.DevInject("{\"kind\":\"test.notice\",\"id\":0,\"error\":\"why\"}");
            Check(notice != null && notice.error == "why", "a notification from native code (ID 0) goes to the handler registered for its kind");

            int received = NativeBridge.ReceivedCount;
            NativeBridge.DevInject("{\"kind\":\"test.nobody\",\"id\":0}");
            Check(NativeBridge.ReceivedCount == received + 1, "a notification nobody registered for is only logged (one [Native] warning)");

            NativeBridge.DevInject("not json {");
            Check(NativeBridge.ReceivedCount == received + 2 && NativeBridge.PendingCount == 0, "an unreadable message is logged (one [Native] error) and changes nothing");

            string whole = NativeBridge.WithoutToken("{\"kind\":\"k\",\"token\" : \"secret-1\",\"id\":2}");
            string cut = NativeBridge.WithoutToken("{\"kind\":\"k\",\"token\":\"secret-2");
            Check(!whole.Contains("secret-1") && whole.Contains("\"id\":2") && !cut.Contains("secret-2"),
                $"messages are logged without the credential, also when cut off in the middle of it ({whole} / {cut})");
        }

        static void Protocol()
        {
            Debug.Log("[SdkSmokeTest] -- Protocol");
            var ok = NativeProtocol.ToLoginResult(new NativeMessage { result = "success", userId = "1", token = "t" });
            var noToken = NativeProtocol.ToLoginResult(new NativeMessage { result = "success", userId = "1" });
            var cancelled = NativeProtocol.ToLoginResult(new NativeMessage { result = "cancelled" });
            var none = NativeProtocol.ToLoginResult(new NativeMessage { result = "no_credential" });
            var failed = NativeProtocol.ToLoginResult(NativeMessage.Failed("k", 1, "boom"));
            Check(ok.Status == NativeLoginStatus.Success && ok.UserId == "1" && ok.Token == "t" && noToken.Status == NativeLoginStatus.Failed
                  && cancelled.Status == NativeLoginStatus.Cancelled && none.Status == NativeLoginStatus.NoCredential
                  && failed.Status == NativeLoginStatus.Failed && failed.Error == "boom",
                "NativeProtocol: login results (success needs a user ID and a token; cancelled, no credential, failed with the reason)");
            Check(NativeProtocol.ToExitChoice(new NativeMessage { result = "exit" }) == NativeExitChoice.Exit
                  && NativeProtocol.ToExitChoice(new NativeMessage { result = "switch_account" }) == NativeExitChoice.SwitchAccount
                  && NativeProtocol.ToExitChoice(NativeMessage.Failed("k", 1, NativeBridge.TimeoutError)) == NativeExitChoice.Cancel
                  && NativeProtocol.ToAdResult(new NativeMessage { result = "rewarded" }) == NativeAdResult.Rewarded
                  && NativeProtocol.ToAdResult(new NativeMessage { result = "not_available" }) == NativeAdResult.NotAvailable
                  && NativeProtocol.ToAdResult(new NativeMessage { result = "???" }) == NativeAdResult.Failed,
                "NativeProtocol: exit choices (a failure counts as cancel) and ad results (unknown counts as failed)");

            var withExitUi = new StubNativeLogin();
            Check(new NativeLoginSdk(withExitUi, true).HasExitUi && !new NativeLoginSdk(withExitUi, false).HasExitUi,
                "a native SDK that failed to initialize has no exit dialog, so the back key falls back to the game's own quit dialog");
        }

        static async UniTask PlatformServices()
        {
            Debug.Log("[SdkSmokeTest] -- PlatformServices");
            // 框架测试的 LoginSdkBeforeRun 是 object（不引用 Login 实现）；这里显式转回接口，测试行为不变（3b-B）。
            var chosen = SmokeTestRunner.LoginSdkBeforeRun as ILoginSdk ?? GameServices.LoginSdk;
#if UNITY_ANDROID && !UNITY_EDITOR
            Check(NativeSdk.Login.IsAvailable && chosen is NativeLoginSdk && chosen.IsAvailable && !chosen.ReplacesGameLogin && chosen.HasExitUi
                  && GameServices.Ads.IsAvailable && NativeSdk.Ads.IsAvailable,
                $"Android: the entry uses the native SDK ({chosen.Name}: available, not replacing the game's accounts in a development build, with an exit dialog) and native ads");
#else
            var native = await NativeSdk.Login.LoginAsync(CancellationToken.None);
            Check(!NativeSdk.Login.IsAvailable && native.Status == NativeLoginStatus.NotAvailable && chosen is FakeLoginSdk && chosen.IsAvailable
                  && !chosen.HasExitUi && !GameServices.Ads.IsAvailable,
                $"no native SDK on this platform: the entry uses the fake login SDK (available in development builds, no exit dialog) and no ads ({chosen.Name})");
#endif
            var ad = await GameServices.Ads.ShowRewardedAsync("smoke_test", CancellationToken.None);
            Check(ad == AdShowResult.NotAvailable, $"a rewarded ad answers NotAvailable (only the interface is reserved; {GameServices.Ads.Name})");
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        // ---- 安卓：直接测原生 SDK（Java 的测试钩子，不弹界面；账号走真的 SDK 服务器）----

        static async UniTask NativeSdkDirectly()
        {
            Debug.Log("[SdkSmokeTest] -- NativeSdkDirectly");
            var sdk = NativeSdk.Login;
            var ct = CancellationToken.None;
            await DevCommand("delete-sdk-account", NativeAccount);

            sdk.DevSetTestOutcome("register", "success", NativeAccount, NativePassword);
            var registered = await sdk.RegisterAsync(ct);
            Check(registered.Status == NativeLoginStatus.Success && !string.IsNullOrEmpty(registered.UserId) && !string.IsNullOrEmpty(registered.Token),
                $"native SDK: registering (test hook, real HTTP to the SDK server) gives a user ID and a token ({registered})");

            bool inLogin = await GoToLoginScene() != null; // 进了主场景以后登录场景的入口就销毁了，到时候再比 null 是 false
            GameServices.Login.LoginWithSdk(new SdkCredential(sdk.Channel, registered.UserId ?? "", registered.Token ?? ""));
            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            Check(inLogin && entered && player != null && player.Account == $"{NativeProtocol.Channel}:{registered.UserId}" && player.Name == "Player-" + registered.UserId,
                $"the game server accepts the native SDK's ticket (channel {NativeProtocol.Channel}) and creates the player ({player})");

            // 票据只能用一次（和真渠道一样）：回登录场景，拿同一张再登录，游戏服务器不认
            await GoToLoginScene();
            LoginFailureReason? reuse = null;
            using (EventBus.Global.Subscribe<LoginFailedEvent>(e => reuse = e.Reason))
            {
                GameServices.Login.LoginWithSdk(new SdkCredential(sdk.Channel, registered.UserId ?? "", registered.Token ?? ""));
                await SmokeTest.WaitUntil(Tag, () => reuse.HasValue || Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main, 15f);
            }
            Check(reuse == LoginFailureReason.InvalidSdkToken && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login,
                $"the ticket can be used only once: logging in again with the same one is rejected ({(reuse.HasValue ? reuse.Value.ToString() : "no failure")})");

            bool loggedOut = await sdk.LogoutAsync(ct);
            var afterLogout = await sdk.AutoLoginAsync(ct);
            Check(loggedOut && afterLogout.Status == NativeLoginStatus.NoCredential, $"native SDK: after logging out there is no stored credential for auto login ({afterLogout})");

            sdk.DevSetTestOutcome("login", "success", NativeAccount, "wrong-password");
            var wrong = await sdk.LoginAsync(ct);
            sdk.DevSetTestOutcome("login", "success", NativeAccount, NativePassword);
            var login = await sdk.LoginAsync(ct);
            var auto = await sdk.AutoLoginAsync(ct);
            Check(wrong.Status == NativeLoginStatus.Failed && wrong.Error != null && wrong.Error.Contains("wrong_password")
                  && login.Status == NativeLoginStatus.Success && login.UserId == registered.UserId
                  && auto.Status == NativeLoginStatus.Success && auto.UserId == registered.UserId && auto.Token != login.Token,
                $"native SDK: a wrong password fails, the right one logs in, auto login trades the stored token for a new one with a new ticket ({wrong}; {login}; {auto})");

            sdk.DevSetTestOutcome("login", "cancelled");
            var cancelled = await sdk.LoginAsync(ct);
            sdk.DevSetTestOutcome("register", "failed");
            var failed = await sdk.RegisterAsync(ct);
            Check(cancelled.Status == NativeLoginStatus.Cancelled && failed.Status == NativeLoginStatus.Failed,
                $"native SDK: a cancelled login and a failed registration come back as such ({cancelled}; {failed})");

            sdk.DevSetTestOutcome("exit", "switch_account");
            var switchChoice = await sdk.ShowExitAsync(true, ct);
            sdk.DevSetTestOutcome("exit", "exit");
            var exitChoice = await sdk.ShowExitAsync(false, ct);
            sdk.DevSetTestOutcome("exit", "cancel");
            var cancelChoice = await sdk.ShowExitAsync(true, ct);
            Check(switchChoice == NativeExitChoice.SwitchAccount && exitChoice == NativeExitChoice.Exit && cancelChoice == NativeExitChoice.Cancel,
                "native SDK: the exit dialog's three choices (test hook) come back as switch account / exit / cancel");

            // 上报角色信息：SDK 里登录着、字段齐就成功；缺字段失败
            var good = new NativeRoleReport { roleEvent = NativeProtocol.RoleEnterGame, roleId = "1", roleName = "smoke", level = 1, serverId = "1", serverName = "JunoFramework" };
            var bad = new NativeRoleReport { roleEvent = NativeProtocol.RoleLevelUp, roleId = "1", roleName = "", level = 2, serverId = "1", serverName = "JunoFramework" };
            string reported = await sdk.ReportRoleAsync(good, ct);
            string refused = await sdk.ReportRoleAsync(bad, ct);
            Check(reported == null && refused != null && refused.Contains("missing field"),
                $"native SDK: role info is accepted while an account is logged in and refused when a field is missing ({refused})");

            // 悬浮窗（测试钩子，不弹界面）：注册第二个账号（悬浮窗显示着），在悬浮窗里切换回第一个账号 → 游戏收到新账号的票据，在登录场景直接登录
            await DevCommand("delete-sdk-account", NativeAccount2);
            sdk.DevSetTestOutcome("register", "success", NativeAccount2, NativePassword);
            var second = await sdk.RegisterAsync(ct);
            bool shown = await WaitForFloat(sdk, NativeProtocol.FloatVisible);
            NativeLoginResult switched = null;
            Action<NativeLoginResult> onSwitched = r => switched = r;
            sdk.AccountSwitched += onSwitched;
            string switchResult;
            try
            {
                sdk.DevSetTestOutcome("switch", "success", NativeAccount, NativePassword);
                switchResult = await sdk.DevFloatActionAsync("switch", ct);
                await SmokeTest.WaitFor(() => switched != null, 5f);
            }
            finally
            {
                sdk.AccountSwitched -= onSwitched;
            }
            bool switchedIn = await SmokeTest.WaitFor(() => PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 15f);
            var switchedPlayer = PlayerSession.Player;
            Check(second.Status == NativeLoginStatus.Success && shown && switchResult == NativeProtocol.Success && switched != null && switched.UserId == registered.UserId
                  && switchedIn && switchedPlayer != null && switchedPlayer.Account == $"{NativeProtocol.Channel}:{registered.UserId}" && PlayerSession.ViaSdk,
                $"native SDK: the floating button shows after a login; switching accounts in it hands the new account's ticket to the game, which logs in with it ({switchedPlayer})");

            int handled = SdkAccountWatcher.HandledCount;
            string logoutResult = await sdk.DevFloatActionAsync("logout", ct);
            bool back = await WaitForLogin();
            bool hidden = await WaitForFloat(sdk, NativeProtocol.FloatHidden);
            var afterFloatLogout = await sdk.AutoLoginAsync(ct);
            Check(logoutResult == NativeProtocol.Success && back && SdkAccountWatcher.HandledCount == handled + 1 && !PlayerSession.IsActive && hidden
                  && afterFloatLogout.Status == NativeLoginStatus.NoCredential,
                $"native SDK: logging out in the floating window tells the game, which returns to the login scene; the button hides and nothing is stored ({afterFloatLogout})");
            await DevCommand("delete-sdk-account", NativeAccount2);

            await sdk.LogoutAsync(ct);
            var (ok, message) = await DevCommand("delete-sdk-account", NativeAccount);
            Check(ok && message != null && message.StartsWith("deleted SDK account"), $"the test SDK account and its player are deleted with a dev command ({message})");
        }

        /// <summary>等悬浮窗变成 state（visible / hidden；原生那边在 UI 线程上显示、隐藏，晚一点），最多 3 秒。</summary>
        static async UniTask<bool> WaitForFloat(INativeLogin sdk, string state)
        {
            float deadline = Time.realtimeSinceStartup + 3f;
            while (true)
            {
                if (await sdk.DevFloatActionAsync("state", CancellationToken.None) == state) return true;
                if (Time.realtimeSinceStartup > deadline) return false;
                await UniTask.Delay(100, DelayType.Realtime);
            }
        }
#endif

        // ---- SDK 模式的登录界面（假 SDK 模拟正式包的真 SDK）----

        async UniTask SdkModeAutoLogin()
        {
            Debug.Log("[SdkSmokeTest] -- SdkModeAutoLogin");
            _fake.DevReplacesGameLogin = true;
            _fake.DevHasStoredCredential = true;
            LoginEntry.DevAllowAutoLoginAgain();
            var entry = await GoToLoginScene();
            var hud = entry != null ? entry.Hud : null;
            bool shape = hud != null && hud.Mode == LoginHudMode.Sdk && !hud.AccountField.gameObject.activeInHierarchy && !hud.PasswordField.gameObject.activeInHierarchy
                         && !hud.LoginButton.gameObject.activeInHierarchy && hud.SdkButton.gameObject.activeInHierarchy && hud.SdkRegisterButton.gameObject.activeInHierarchy
                         && Label(hud.SdkButton) == "Log In" && Label(hud.SdkRegisterButton) == "Sign Up";
            bool autoShown = hud != null && hud.IsBusy && hud.StatusText == LoginEntry.AutoLoggingInMessage;
            Check(shape && autoShown, "SDK mode: the login screen hides the account fields and shows only 'Log In' / 'Sign Up', and starts by logging in automatically");
            bool entered = await WaitForMain();
            Check(entered && PlayerSession.IsActive && PlayerSession.ViaSdk && PlayerSession.Player.Account == FakeAccount && _fake.AutoLoginCount == 1 && LoginEntry.AutoLoginTried,
                $"auto login with the SDK's stored credential enters the game without a tap; the session remembers it came from the SDK ({PlayerSession.Player})");
        }

        async UniTask LogoutFromMain()
        {
            Debug.Log("[SdkSmokeTest] -- LogoutFromMain");
            var main = Services.Scenes.CurrentEntry as MainEntry;
            var button = main != null && main.Hud != null ? main.Hud.LogoutButton : null;
            bool hasButton = button != null; // 切到登录场景后按钮就销毁了，到时候再比 null 是 false
            if (hasButton) await SmokeTest.PressAsync(button);
            var popup = await WaitForConfirm();
            bool asked = popup != null && popup.TitleText == MainEntry.LogoutTitle;
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            bool back = await WaitForLogin();
            var hud = CurrentLoginHud();
            await UniTask.NextFrame();
            Check(hasButton && asked && back && _fake.LogoutCount == 1 && !PlayerSession.IsActive && _fake.AutoLoginCount == 1
                  && hud != null && hud.Mode == LoginHudMode.Sdk && !hud.IsBusy && hud.StatusText == "",
                "'Log Out' on the main screen asks first, logs the SDK out and returns to the login screen, which does not log in automatically again " +
                $"(button {hasButton}, asked {asked}, back {back}, SDK logouts {_fake.LogoutCount}, auto logins {_fake.AutoLoginCount}, " +
                $"mode {(hud != null ? hud.Mode.ToString() : "-")}, busy {(hud != null && hud.IsBusy)}, status '{(hud != null ? hud.StatusText : "")}')");
        }

        async UniTask SdkModeCancelAndRegister()
        {
            Debug.Log("[SdkSmokeTest] -- SdkModeCancelAndRegister");
            var hud = CurrentLoginHud();
            int logins = _fake.LoginCount;
            _fake.NextOutcome = FakeSdkOutcome.Cancelled;
            await SmokeTest.PressAsync(hud.SdkButton);
            await SmokeTest.WaitUntil(Tag, () => !hud.IsBusy, 5f);
            Check(_fake.LoginCount == logins + 1 && _fake.NextOutcome == FakeSdkOutcome.Success && !hud.IsShowingError && hud.StatusText == "" && !GameServices.Login.IsLoggingIn,
                "SDK mode: when the player cancels the SDK's login screen, nothing is shown (no 'SDK' wording for players)");

            await SmokeTest.PressAsync(hud.SdkRegisterButton);
            bool entered = await WaitForMain();
            Check(entered && _fake.RegisterCount == 1 && PlayerSession.ViaSdk, "SDK mode: 'Sign Up' opens the SDK's registration and enters the game");
        }

        async UniTask LogoutOnlyOnce()
        {
            Debug.Log("[SdkSmokeTest] -- LogoutOnlyOnce");
            int logouts = _fake.LogoutCount;
            var first = GameFlow.LogoutAsync();
            bool second = await GameFlow.LogoutAsync();
            bool firstOk = await first;
            bool back = await WaitForLogin();
            Check(firstOk && !second && back && _fake.LogoutCount == logouts + 1 && !PlayerSession.IsActive,
                $"logging out while a logout is in progress is ignored: the SDK logs out once and the login scene loads once (SDK logouts {_fake.LogoutCount - logouts})");
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton); // 回到游戏里，下一步要用
            await WaitForMain();
        }

        async UniTask ExitDialogSwitchesAccount()
        {
            Debug.Log("[SdkSmokeTest] -- ExitDialogSwitchesAccount");
            _fake.DevExitChoice = SdkExitChoice.SwitchAccount;
            int shown = _fake.ExitShownCount, logouts = _fake.LogoutCount, quits = _quits;
            bool handled = Services.Ui.HandleBack();
            if (GameFlow.CanQuit)
            {
                bool back = await WaitForLogin();
                Check(handled && back && _fake.ExitShownCount == shown + 1 && _fake.LastExitCanSwitchAccount && _fake.LogoutCount == logouts + 1 && _quits == quits
                      && !Services.Ui.IsOpen(UiManager.ConfirmPopupKey),
                    "the back key on the main screen opens the SDK's exit dialog instead of the game's; 'Switch account' logs out to the login screen");
            }
            else
            {
                await UniTask.NextFrame();
                Check(!handled && _fake.ExitShownCount == shown, "this platform can't quit (WebGL): the back key opens no exit dialog");
                await GameFlow.LogoutAsync();
            }
        }

        async UniTask ExitDialogOnLoginScene()
        {
            Debug.Log("[SdkSmokeTest] -- ExitDialogOnLoginScene");
            await SmokeTest.WaitUntil(Tag, () => CurrentLoginHud() != null && !Services.Scenes.IsLoading, 10f);
            int shown = _fake.ExitShownCount, quits = _quits;
            _fake.DevExitChoice = SdkExitChoice.Cancel;
            bool handledCancel = Services.Ui.HandleBack();
            await UniTask.NextFrame();
            _fake.DevExitChoice = SdkExitChoice.Exit;
            bool handledExit = Services.Ui.HandleBack();
            await UniTask.NextFrame();
            if (GameFlow.CanQuit)
                Check(handledCancel && handledExit && _fake.ExitShownCount == shown + 2 && !_fake.LastExitCanSwitchAccount && _quits == quits + 1,
                    "on the login screen the SDK's exit dialog has no 'Switch account'; 'Cancel' does nothing, 'Exit' quits");
            else
                Check(!handledCancel && !handledExit && _fake.ExitShownCount == shown && _quits == quits, "this platform can't quit (WebGL): no exit dialog on the login screen either");
            _fake.DevExitChoice = null;
        }

        async UniTask SdkLoggedOutByItself()
        {
            Debug.Log("[SdkSmokeTest] -- SdkLoggedOutByItself");
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool entered = await WaitForMain();
            int handled = SdkAccountWatcher.HandledCount;
            _fake.DevRaiseLoggedOut();
            bool back = await WaitForLogin();
            Check(entered && back && SdkAccountWatcher.HandledCount == handled + 1 && NoticeCenter.LastText == SdkAccountWatcher.LoggedOutMessage && !PlayerSession.IsActive,
                "when the SDK logs out by itself (e.g. in its floating window), the game tells the player and returns to the login screen");
        }

        // ---- SDK 里切换账号、上报角色信息----

        /// <summary>游戏里（SDK 玩家）在 SDK 里切换账号：提示、回登录场景，直接用新凭证登录（不自动登录、不用点）；上报进游戏 / 建角色。2 项。</summary>
        async UniTask SwitchInGame()
        {
            Debug.Log("[SdkSmokeTest] -- SwitchInGame");
            _fake.RoleReports.Clear();
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool first = await WaitForMain();
            await SmokeTest.WaitFor(() => _fake.RoleReports.Count >= 1, 3f);
            bool firstReported = _fake.RoleReports.Count == 1 && _fake.RoleReports[0].roleEvent == SdkRoleEvent.EnterGame
                                 && PlayerSession.Player != null && _fake.RoleReports[0].role.RoleId == PlayerSession.Player.PlayerId;

            int switched = SdkAccountWatcher.SwitchedCount, autos = _fake.AutoLoginCount, logins = _fake.LoginCount;
            _fake.DevRaiseAccountSwitched(SecondUser);
            bool backToLogin = await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login, 10f);
            bool noticed = NoticeCenter.LastText == SdkAccountWatcher.SwitchedMessage;
            bool entered = await SmokeTest.WaitFor(() => PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 15f);
            var player = PlayerSession.Player;
            Check(first && backToLogin && noticed && entered && player != null && player.Account == SecondAccount && PlayerSession.ViaSdk
                  && SdkAccountWatcher.SwitchedCount == switched + 1 && _fake.AutoLoginCount == autos && _fake.LoginCount == logins && !SdkPendingCredentials.HasPendingCredential,
                $"switching accounts inside the SDK during the game: a notice, back to the login scene, which logs in with the new account's credential at once ({player})");

            await SmokeTest.WaitFor(() => _fake.RoleReports.Count >= 3, 3f);
            var reports = _fake.RoleReports;
            var settings = SystemSettings.Current;
            Check(firstReported && reports.Count == 3 && reports[1].roleEvent == SdkRoleEvent.CreateRole && reports[2].roleEvent == SdkRoleEvent.EnterGame
                  && player != null && reports[2].role.RoleId == player.PlayerId && reports[2].role.RoleName == player.Name && reports[2].role.Level == GameplayServices.Growth.Growth.Value?.Level
                  && reports[2].role.ServerId == settings.SdkServerId && reports[2].role.ServerName == settings.SdkServerName,
                $"role info goes to the SDK: enter game for an existing role; create role, then enter game for a new one, with the server from SystemSettings ({reports.Count} reports)");
        }

        /// <summary>当前玩家升级时上报 LevelUp；别的玩家的、没升级的不报（塞成长事件，不走服务器）。1 项。</summary>
        async UniTask LevelUpReported()
        {
            Debug.Log("[SdkSmokeTest] -- LevelUpReported");
            var player = PlayerSession.Player;
            int level = GameplayServices.Growth.Growth.Value?.Level ?? 0;
            int before = _fake.RoleReports.Count;
            if (player != null)
            {
                EventBus.Global.Post(new GrowthChangedEvent("someone-else", new GrowthState(5, 0, 0), GrowthRequest.Dev, 0, 0, 100, 1));
                EventBus.Global.Post(new GrowthChangedEvent(player.PlayerId, new GrowthState(level, 10, 0), GrowthRequest.Dev, 0, 0, 10, 0));
                EventBus.Global.Post(new GrowthChangedEvent(player.PlayerId, new GrowthState(level + 1, 0, 0), GrowthRequest.Dev, 0, 0, 100, 1));
            }
            await SmokeTest.WaitFor(() => _fake.RoleReports.Count > before, 3f);
            await UniTask.Delay(TimeSpan.FromSeconds(0.2), DelayType.Realtime);
            var reports = _fake.RoleReports;
            Check(player != null && reports.Count == before + 1 && reports[before].roleEvent == SdkRoleEvent.LevelUp && reports[before].role.Level == level + 1
                  && reports[before].role.RoleId == player.PlayerId,
                "a level up of the current SDK player is reported to the SDK; another player's growth and growth without a level up are not");
        }

        /// <summary>还在登录场景（没进游戏）时在 SDK 里切换账号：空闲就马上用新凭证登录。1 项。</summary>
        async UniTask SwitchOnLoginScene()
        {
            Debug.Log("[SdkSmokeTest] -- SwitchOnLoginScene");
            var entry = await GoToLoginScene();
            await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            int logins = _fake.LoginCount, switched = SdkAccountWatcher.SwitchedCount;
            _fake.DevRaiseAccountSwitched(FakeUser);
            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            Check(entered && player != null && player.Account == FakeAccount && _fake.LoginCount == logins && SdkAccountWatcher.SwitchedCount == switched,
                $"switching accounts inside the SDK while on the login screen logs in with the new account right away ({player})");
        }

        /// <summary>
        /// 服务器正在登（验证慢）的时候在 SDK 里切换账号：这次登录成功了也不进主场景，回登录场景用新账号重新登；被换掉的那次不上报。1 项。
        /// </summary>
        async UniTask SwitchWhileLoggingIn()
        {
            Debug.Log("[SdkSmokeTest] -- SwitchWhileLoggingIn");
            var entry = await GoToLoginScene();
            await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            _fake.UserId = FakeUser;
            await DevCommand("next-external", "slow", "1500");
            int reports = _fake.RoleReports.Count;
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool sent = await SmokeTest.WaitFor(() => GameServices.Login.IsLoggingIn, 5f);
            _fake.DevRaiseAccountSwitched(SecondUser);
            // 旧账号登录成功时数据已经交给成长服务了；回登录界面那一段（场景在切、还没有玩家）成长数值要已经清掉。
            int samples = 0;
            bool staleSeen = false;
            bool entered = await SmokeTest.WaitFor(() =>
            {
                if (PlayerSession.Player == null && Services.Scenes.IsLoading)
                {
                    samples++;
                    if (GameplayServices.Growth.Growth.Value != null) staleSeen = true;
                }
                return PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading;
            }, 20f);
            await SmokeTest.WaitFor(() => _fake.RoleReports.Count > reports, 3f);
            var player = PlayerSession.Player;
            bool onlyNewReported = _fake.RoleReports.Count == reports + 1 && _fake.RoleReports[reports].roleEvent == SdkRoleEvent.EnterGame
                                   && player != null && _fake.RoleReports[reports].role.RoleId == player.PlayerId;
            Check(sent && entered && player != null && player.Account == SecondAccount && onlyNewReported && !SdkPendingCredentials.HasPendingCredential
                  && samples > 0 && !staleSeen,
                $"switching accounts inside the SDK while the server is still logging in: the old login is not entered (its growth is cleared on the way back, {samples} frames checked), " +
                $"the new account logs in instead ({player})");
        }

        /// <summary>
        /// 服务器正在登（验证慢）的时候 SDK 自己登出了：登录成功了也不进游戏，这一次登录结束（数据清掉、连接断开），界面回到空闲、不提示，
        /// 不上报角色。1 项。
        /// </summary>
        async UniTask LogoutWhileLoggingIn()
        {
            Debug.Log("[SdkSmokeTest] -- LogoutWhileLoggingIn");
            var entry = await GoToLoginScene();
            await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            _fake.UserId = FakeUser;
            await DevCommand("next-external", "slow", "1500");
            int reports = _fake.RoleReports.Count, handled = SdkAccountWatcher.HandledCount, epoch = GameServices.Net.SessionEpoch;
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool sent = await SmokeTest.WaitFor(() => GameServices.Login.IsLoggingIn, 5f);
            _fake.DevRaiseLoggedOut();
            bool ended = await SmokeTest.WaitFor(() => !GameServices.Login.IsLoggingIn && GameServices.Net.SessionEpoch != epoch, 10f);
            await UniTask.Delay(TimeSpan.FromSeconds(0.5), DelayType.Realtime);
            var hud = CurrentLoginHud();
            Check(sent && ended && !PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login && !Services.Scenes.IsLoading
                  && hud != null && !hud.IsBusy && !hud.IsShowingError && GameplayServices.Growth.Growth.Value == null && _fake.RoleReports.Count == reports
                  && SdkAccountWatcher.HandledCount == handled && !SdkPendingCredentials.HasPendingCredential,
                "the SDK logging out by itself while the server is still logging in: the successful login is not entered; the login ends (data cleared, " +
                "disconnected), the screen is idle without a message and no role is reported");
        }

        /// <summary>
        /// PlayerSession.Ended 的订阅者抛异常：只打 [Session] 错误，后面的订阅者照样调，连接照样断开（写的行为，补充 2）。
        /// 在登录场景里直接结束这一次登录（没有玩家也调 Ended）。1 项。
        /// </summary>
        static void EndedHandlerThrows()
        {
            Debug.Log("[SdkSmokeTest] -- EndedHandlerThrows (expect 1 [Session] error)");
            bool thrown = false;
            int after = 0;
            Action throwing = () =>
            {
                thrown = true;
                throw new InvalidOperationException("expected test exception from a PlayerSession.Ended handler");
            };
            Action counting = () => after++;
            int epoch = GameServices.Net.SessionEpoch;
            PlayerSession.Ended += throwing;
            PlayerSession.Ended += counting;
            try
            {
                GameFlow.EndLogin();
            }
            finally
            {
                PlayerSession.Ended -= throwing;
                PlayerSession.Ended -= counting;
            }
            Check(thrown && after == 1 && GameServices.Net.SessionEpoch == epoch + 1 && !PlayerSession.IsActive,
                "a PlayerSession.Ended handler that throws is only logged; the handlers after it still run and the connection is still closed");
        }

        /// <summary>
        /// 服务器正在登的时候 SDK 先登出、再切换到另一个账号（不少渠道 SDK 在悬浮窗里切账号就是这个顺序）：按切换走——旧账号不进，
        /// 回登录场景用新账号登。1 项。
        /// </summary>
        async UniTask LogoutThenSwitchWhileLoggingIn()
        {
            Debug.Log("[SdkSmokeTest] -- LogoutThenSwitchWhileLoggingIn");
            var entry = await GoToLoginScene();
            await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            _fake.UserId = FakeUser;
            await DevCommand("next-external", "slow", "1500");
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool sent = await SmokeTest.WaitFor(() => GameServices.Login.IsLoggingIn, 5f);
            _fake.DevRaiseLoggedOut();
            _fake.DevRaiseAccountSwitched(SecondUser); // 同一帧里先登出、再切换：按这个顺序分发
            bool entered = await SmokeTest.WaitFor(() => PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 20f);
            var player = PlayerSession.Player;
            Check(sent && entered && player != null && player.Account == SecondAccount && !SdkPendingCredentials.HasPendingCredential,
                $"the SDK logging out and then switching accounts while the server is still logging in: the old login is not entered, the new account logs in instead ({player})");
        }

        /// <summary>切换之后 SDK 又登出了：记下的新凭证丢掉，回到登录场景什么都不登。1 项。</summary>
        async UniTask LogoutDropsSwitchedAccount()
        {
            Debug.Log("[SdkSmokeTest] -- LogoutDropsSwitchedAccount");
            int sdkLogins = _fake.LoginCount, autos = _fake.AutoLoginCount;
            _fake.DevRaiseAccountSwitched(FakeUser);
            _fake.DevRaiseLoggedOut(); // 同一帧里先切换、再登出：按这个顺序分发
            bool back = await WaitForLogin();
            await UniTask.Delay(TimeSpan.FromSeconds(0.5), DelayType.Realtime);
            var hud = CurrentLoginHud();
            Check(back && !PlayerSession.IsActive && !SdkPendingCredentials.HasPendingCredential && !GameServices.Login.IsLoggingIn && hud != null && !hud.IsBusy
                  && _fake.LoginCount == sdkLogins && _fake.AutoLoginCount == autos,
                "when the SDK logs out after a switch, the switched account's credential is dropped and the login screen stays idle");
            _fake.UserId = FakeUser;
        }


        /// <summary>
        /// 回登录场景是单一 in-flight 任务：切场景还没完成时再调，两个调用等同一个任务，不会重复结束登录、重复切场景。1 项。
        /// 用测试缝 GameFlow.SceneLoader 让切场景挂在半路：两次调用只加载一次，完成后两次都拿到成功。
        /// </summary>
        async UniTask ReturnToLoginSingleFlight()
        {
            Debug.Log($"{Tag} -- ReturnToLoginSingleFlight");
            int loads = 0;
            var gate = new UniTaskCompletionSource<bool>();
            GameFlow.SceneLoader = _ =>
            {
                loads++;
                return gate.Task;
            };
            try
            {
                var first = GameFlow.ReturnToLoginAsync();
                var second = GameFlow.ReturnToLoginAsync();
                bool single = loads == 1;
                gate.TrySetResult(true);
                bool firstOk = await first;
                bool secondOk = await second;
                Check(single && firstOk && secondOk && loads == 1 && !PlayerSession.IsActive,
                    "two ReturnToLogin calls while one is in flight share it: the login scene loads once and both calls get the result");
            }
            finally
            {
                GameFlow.SceneLoader = null;
            }
        }

        /// <summary>
        /// 登录时在 SDK 里换了账号、旧登录进了游戏，但回登录场景两次都失败（/，LoginEntry 调用方）：
        /// 界面恢复可操作（显示进主场景失败的提示），PlayerSession 不活跃，新凭证留着，CanStartLogin 为 true，没有未观察异常；
        /// 恢复后第二次登录能开始并用留着的凭证进游戏。2 项。
        /// </summary>
        async UniTask LoginEntryReturnFailure()
        {
            Debug.Log($"{Tag} -- LoginEntryReturnFailure (expect 1 [GameFlow] warning, 1 [GameFlow] error, 1 [Login] error)");
            _fake.UserId = FakeUser;
            var entry = await GoToLoginScene();
            await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            await DevCommand("next-external", "slow", "1500");
            int unobserved = 0;
            Action<Exception> onUnobserved = _ => unobserved++;
            UniTaskScheduler.UnobservedTaskException += onUnobserved;
            bool sent, settled, inactive, idle, pending, canStart, stillLogin;
            try
            {
                GameFlow.SceneLoader = _ => UniTask.FromResult(false);
                await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
                sent = await SmokeTest.WaitFor(() => GameServices.Login.IsLoggingIn, 5f);
                _fake.DevRaiseAccountSwitched(SecondUser);
                settled = await SmokeTest.WaitFor(() => entry != null && entry.Hud != null && !entry.IsEntering && !entry.Hud.IsBusy
                                                          && !GameServices.Login.IsLoggingIn, 15f);
                await UniTask.NextFrame(); // 让可能没接住的 UniTaskVoid 异常在这一帧里报出来
                var hud = entry != null ? entry.Hud : null;
                inactive = !PlayerSession.IsActive;
                stillLogin = Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login && !Services.Scenes.IsLoading;
                idle = hud != null && !hud.IsBusy && hud.IsShowingError && hud.StatusText == LoginEntry.EnterFailedMessage;
                pending = SdkPendingCredentials.HasPendingCredential;
                canStart = entry != null && CanStartLogin(entry);
                Check(sent && settled && inactive && stillLogin && idle && pending && canStart && unobserved == 0,
                    "returning to the login scene for a switched account fails twice: the old login is not entered, the form is usable again with its message, " +
                    $"the new credential is kept and a second login can start (sent {sent}, settled {settled}, idle {idle}, pending {pending}, can start {canStart}, {unobserved} unobserved exception(s))");
            }
            finally
            {
                GameFlow.SceneLoader = null;
                UniTaskScheduler.UnobservedTaskException -= onUnobserved;
            }
            // 第二次登录能开始：点 SDK 登录，留着的新凭证被用上，进游戏。
            var secondHud = CurrentLoginHud();
            if (secondHud != null) await SmokeTest.PressAsync(secondHud.SdkButton);
            bool entered = await WaitForMain();
            var player = PlayerSession.Player;
            Check(entered && player != null && player.Account == SecondAccount && !SdkPendingCredentials.HasPendingCredential,
                $"the second login starts and uses the credential kept from the switch ({player})");
            _fake.UserId = FakeUser;
        }

        /// <summary>
        /// 游戏里 SDK 切换账号、回登录场景两次都失败（/，SdkAccountWatcher 调用方）：玩家留在原场景，会话结束，新凭证留着，
        /// 弹出最小兜底面板（重试 / 退出）；恢复后点重试，回登录场景并用留着的凭证登录新账号。2 项。
        /// </summary>
        async UniTask SwitchInGameReturnFailure()
        {
            Debug.Log($"{Tag} -- SwitchInGameReturnFailure (expect 1 [GameFlow] warning, 1 [GameFlow] error, 1 [Login] error)");
            bool inMain = Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading && PlayerSession.IsActive && PlayerSession.ViaSdk;
            int switched = SdkAccountWatcher.SwitchedCount;
            ConfirmPopup popup = null;
            GameFlow.SceneLoader = _ => UniTask.FromResult(false);
            bool notice;
            try
            {
                _fake.DevRaiseAccountSwitched(FakeUser);
                await SmokeTest.WaitUntil(Tag, () => (popup = Services.Ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 10f);
                await UniTask.NextFrame();
                notice = NoticeCenter.LastText == SdkAccountWatcher.SwitchedMessage;
                Check(inMain && popup != null && SdkAccountWatcher.SwitchedCount == switched + 1 && notice
                      && !PlayerSession.IsActive && SdkPendingCredentials.HasPendingCredential
                      && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading
                      && popup.TitleText == GameText.Get(new TextKey("Login.Failed"))
                      && popup.MessageText == GameText.Get(new TextKey("Boot.NetworkError"))
                      && popup.OkButton.GetComponentInChildren<TMPro.TMP_Text>(true).text == GameText.Get(new TextKey("Boot.Retry"))
                      && popup.CancelButton.GetComponentInChildren<TMPro.TMP_Text>(true).text == GameText.Get(new TextKey("Common.Quit")),
                    "switching accounts in the SDK while returning to the login scene fails twice: the session ends, the player stays in the current scene, " +
                    $"the new credential is kept and a retry / exit prompt appears ({(popup != null ? popup.TitleText : "-")})");
            }
            finally
            {
                GameFlow.SceneLoader = null;
            }
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            bool entered = await SmokeTest.WaitFor(() => PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
            var player = PlayerSession.Player;
            Check(entered && player != null && player.Account == FakeAccount && !SdkPendingCredentials.HasPendingCredential,
                $"the prompt's Retry returns to the login scene once it can load again; the kept credential logs the new account in ({player})");
        }

        /// <summary>
        /// 退出登录时回登录场景两次都失败（/，Logout 调用方）：LogoutAsync 等结果并返回 false，会话结束，
        /// 弹出重试 / 退出兜底；关掉兜底（不是玩家选的）不替玩家做决定。1 项。
        /// </summary>
        async UniTask LogoutReturnFailure()
        {
            Debug.Log($"{Tag} -- LogoutReturnFailure (expect 1 [GameFlow] warning, 2 [GameFlow] errors)");
            bool inMain = Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading && PlayerSession.IsActive && PlayerSession.ViaSdk;
            GameFlow.SceneLoader = _ => UniTask.FromResult(false);
            bool returned;
            ConfirmPopup popup = null;
            try
            {
                returned = await GameFlow.LogoutAsync();
                await SmokeTest.WaitUntil(Tag, () => (popup = Services.Ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 10f);
                Check(inMain && !returned && !PlayerSession.IsActive && popup != null && !Services.Scenes.IsLoading
                      && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main,
                    "Logout waits for the return to the login scene: when it fails twice it reports failure, the session ends and the retry / exit prompt is shown");
            }
            finally
            {
                GameFlow.SceneLoader = null;
            }
            if (popup != null) popup.Close();
            await UniTask.NextFrame();
        }


        async UniTask AutoLoginWithoutCredential()
        {
            Debug.Log("[SdkSmokeTest] -- AutoLoginWithoutCredential");
            _fake.DevHasStoredCredential = false;
            LoginEntry.DevAllowAutoLoginAgain();
            int autos = _fake.AutoLoginCount;
            var entry = await GoToLoginScene();
            await SmokeTest.WaitUntil(Tag, () => entry != null && entry.Hud != null && !entry.Hud.IsBusy, 5f);
            Check(entry != null && _fake.AutoLoginCount == autos + 1 && !entry.Hud.IsShowingError && entry.Hud.StatusText == "" && !PlayerSession.IsActive,
                "auto login with nothing stored in the SDK just leaves the 'Log In' / 'Sign Up' buttons, without an error");
        }

        async UniTask OtherModes()
        {
            Debug.Log("[SdkSmokeTest] -- OtherModes");
            var unavailable = new UnavailableSdk();
            GameServices.DevReplaceLoginSdk(unavailable);
            var entry = await GoToLoginScene();
            var hud = entry != null ? entry.Hud : null;
            Check(hud != null && hud.Mode == LoginHudMode.Account && hud.AccountField.gameObject.activeInHierarchy && hud.LoginButton.gameObject.activeInHierarchy
                  && !hud.SdkButton.gameObject.activeInHierarchy && !hud.SdkRegisterButton.gameObject.activeInHierarchy && unavailable.Calls == 0,
                "a login SDK that can't be used (release builds without a native SDK): only the account fields, no SDK buttons, no auto login");

            _fake.DevReplacesGameLogin = false;
            GameServices.DevReplaceLoginSdk(_fake);
            entry = await GoToLoginScene();
            hud = entry != null ? entry.Hud : null;
            Check(hud != null && hud.Mode == LoginHudMode.AccountAndSdk && hud.AccountField.gameObject.activeInHierarchy && hud.SdkButton.gameObject.activeInHierarchy
                  && Label(hud.SdkButton) == "SDK Login" && Label(hud.SdkRegisterButton) == "SDK Sign Up",
                "development builds: the account fields plus a row of 'SDK Login' / 'SDK Sign Up'");
        }

        async UniTask EndInMain()
        {
            Debug.Log("[SdkSmokeTest] -- EndInMain");
            await SmokeTest.PressAsync(CurrentLoginHud().SdkButton);
            bool entered = await WaitForMain();
            var (ok, message) = await DevCommand("delete-account", FakeAccount);
            Check(entered && ok && message != null && message.StartsWith("deleted"), $"SDK login from the development row still works; the test account is deleted ({message})");
            await DevCommand("delete-account", SecondAccount);
        }

        // ---- 工具 ----

        /// <summary>一个不能用的登录 SDK（正式包里没有原生 SDK 时假 SDK 就是这样）。调到任何方法都记一次。</summary>
        sealed class UnavailableSdk : ILoginSdk
        {
            public int Calls { get; private set; }
            public string Name => "Unavailable SDK (test)";
            public bool IsAvailable => false;
            public bool ReplacesGameLogin => false;
            public bool HasExitUi => false;

            public UniTask<SdkLoginResult> LoginAsync(CancellationToken ct) => Fail();
            public UniTask<SdkLoginResult> RegisterAsync(CancellationToken ct) => Fail();
            public UniTask<SdkLoginResult> AutoLoginAsync(CancellationToken ct) => Fail();

            public UniTask LogoutAsync(CancellationToken ct)
            {
                Calls++;
                return UniTask.CompletedTask;
            }

            public UniTask<SdkExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct)
            {
                Calls++;
                return UniTask.FromResult(SdkExitChoice.Cancel);
            }

            public UniTask<bool> ReportRoleAsync(SdkRoleEvent roleEvent, SdkRoleInfo role, CancellationToken ct)
            {
                Calls++;
                return UniTask.FromResult(false);
            }

            UniTask<SdkLoginResult> Fail()
            {
                Calls++;
                return UniTask.FromResult(SdkLoginResult.Failed("unavailable"));
            }
        }

        /// <summary>一个有退出框的原生 SDK（只用来核对 NativeLoginSdk 按初始化结果决定有没有退出框；什么都不调原生）。</summary>
        sealed class StubNativeLogin : INativeLogin
        {
            public bool IsAvailable => true;
            public string Name => "Stub native SDK (test)";
            public string Channel => "stub";
            public bool HasExitUi => true;

            public event Action<string> LoggedOut
            {
                add { }
                remove { }
            }

            public event Action<NativeLoginResult> AccountSwitched
            {
                add { }
                remove { }
            }

            public UniTask<string> InitAsync(CancellationToken ct) => UniTask.FromResult<string>(null);
            public UniTask<NativeLoginResult> LoginAsync(CancellationToken ct) => UniTask.FromResult(NativeLoginResult.Of(NativeLoginStatus.Cancelled));
            public UniTask<NativeLoginResult> RegisterAsync(CancellationToken ct) => UniTask.FromResult(NativeLoginResult.Of(NativeLoginStatus.Cancelled));
            public UniTask<NativeLoginResult> AutoLoginAsync(CancellationToken ct) => UniTask.FromResult(NativeLoginResult.Of(NativeLoginStatus.NoCredential));
            public UniTask<bool> LogoutAsync(CancellationToken ct) => UniTask.FromResult(true);
            public UniTask<NativeExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct) => UniTask.FromResult(NativeExitChoice.Cancel);
            public UniTask<string> ReportRoleAsync(NativeRoleReport report, CancellationToken ct) => UniTask.FromResult<string>(null);

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            public void DevSetTestOutcome(string action, string outcome, string account = null, string password = null)
            {
            }

            public UniTask<string> DevFloatActionAsync(string action, CancellationToken ct) => UniTask.FromResult(NativeProtocol.NotAvailable);
#endif
        }

        static string Label(UnityEngine.UI.Button button) => button.GetComponentInChildren<TMPro.TMP_Text>(true).text;

        /// <summary>LoginEntry 的"现在能开始登录"（私有方法，登录界面自己用；测试核对复位以后能再登）。</summary>
        static bool CanStartLogin(LoginEntry entry) =>
            (bool)typeof(LoginEntry).GetMethod("CanStartLogin", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(entry, null);

        static async UniTask<LoginEntry> GoToLoginScene()
        {
            await GameFlow.ReturnToLoginAsync();
            return Services.Scenes.CurrentEntry as LoginEntry;
        }

        static LoginHud CurrentLoginHud() => (Services.Scenes.CurrentEntry as LoginEntry)?.Hud;

        static UniTask<bool> WaitForMain() =>
            SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);

        static UniTask<bool> WaitForLogin() =>
            SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Login && !Services.Scenes.IsLoading && CurrentLoginHud() != null, 30f);

        static async UniTask<ConfirmPopup> WaitForConfirm()
        {
            ConfirmPopup popup = null;
            await SmokeTest.WaitUntil(Tag, () => (popup = Services.Ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup) != null, 5f);
            return popup;
        }

        static UniTask<(bool Ok, string Message)> DevCommand(string name, params string[] args) =>
            NetTestCommands.DevCommandAsync(Tag, GameServices.Net, name, args);

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
