#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.DailyReward;
using JunoFramework.Gameplay.Growth;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.Main;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Gameplay.Service;
using JunoFramework.Gameplay.TargetPractice;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试专用截图夹具（gameplay-ui 基线/改后成对截图；只在 Editor 和开发包里编译，不属于 TestSuiteRegistry 的任何一组）。
    /// 启动参数 `-uiShots [目录]`（WebGL 用网址参数 `?uiShots`，由外部 CDP 截屏；Editor 由编辑器自动化在进入 Play 后装上并 Begin）：
    /// 从 Boot 的真实入口（登录界面 → 主界面 → 各窗口/玩法场景）走一遍，把关键界面状态按中/英各截一张。
    /// Windows/Editor/Android 用游戏自身的 ScreenCapture.CaptureScreenshot 写到目录（Android 写 persistentDataPath/uiShots/ 相对路径）；
    /// WebGL 每到一个状态打 `[UiShots] READY state=... lang=...`，等外部按 F12 再继续（CDP Page.captureScreenshot 负责存图）。
    /// 不新增旁路：登录走登录界面按钮、窗口走主界面按钮、暂停/结算/开关走真实按钮/输入，传送只用生产 PlayerMotor.Warp 做定位（与冒烟测试相同）。
    /// 状态目录写 `<目录>/capture-log.tsv`（state/lang/file/resolution/screenMode/utc/note）与 `done.txt`/`failed.txt`。
    /// </summary>
    public sealed class UiShotHarness : MonoBehaviour
    {
        const string Tag = "[UiShots]";
        const float LoginTimeoutSeconds = 10f;

        static readonly TextKey EntryGrowthKey = new TextKey("Main.EntryGrowth");
        static readonly TextKey EntryGrowthBKey = new TextKey("Main.EntryGrowthB");
        static readonly TextKey EntryTargetPracticeKey = new TextKey("Main.EntryTargetPractice");
        static readonly TextKey DailyRewardTitleKey = new TextKey("DailyReward.Title");

        string _dir;
        bool _external;
        bool _started;
        bool _waitingAdvance;
        bool _advanceRequested;
        string _captureLogPath;

        // 真实路径加载界面截图：监听 LoadingScreen.InterfaceActivated，按当前期望的界面 id 截一张。
        string _loadingShotState;
        string _loadingShotLang;
        string _loadingShotExpected;
        string _loadingShotNote;
        bool _loadingShotPending;
        bool _loadingShotStarted;
        string _loadingShotInterface;
        string _loadingShotError;
        UniTask _loadingShotDone;

        [GameInit(GameInitStage.Install)]
        static void InstallFromCommandLine()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!HasUrlParameter("uiShots")) return;
            var go = new GameObject("UiShotHarness");
            DontDestroyOnLoad(go);
            go.AddComponent<UiShotHarness>().Begin(null, true);
#else
            string dir = null;
            bool external = false;
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                int index = Array.IndexOf(args, "-uiShots");
                if (index < 0) return;
                if (index + 1 < args.Length && !args[index + 1].StartsWith("-", StringComparison.Ordinal))
                    dir = args[index + 1];
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Application.persistentDataPath, "uiShots");
            var go = new GameObject("UiShotHarness");
            DontDestroyOnLoad(go);
            go.AddComponent<UiShotHarness>().Begin(dir, external);
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        static bool HasUrlParameter(string name)
        {
            string url;
            try { url = Application.absoluteURL; }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(url)) return false;
            int start = url.IndexOf('?');
            if (start < 0) return false;
            int end = url.IndexOf('#', start);
            string query = end < 0 ? url.Substring(start + 1) : url.Substring(start + 1, end - start - 1);
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if ((eq < 0 ? part : part.Substring(0, eq)) == name) return true;
            }
            return false;
        }
#endif

        /// <summary>开始跑：Windows/Android 由启动参数调；Editor 由编辑器自动化在进入 Play 后调（external=false）。</summary>
        public void Begin(string dir, bool external)
        {
            if (_started) return;
            _started = true;
            _dir = string.IsNullOrEmpty(dir) ? Path.Combine(Application.persistentDataPath, "uiShots") : Path.GetFullPath(dir);
            _external = external;
            RunAsync().Forget();
        }

        /// <summary>WebGL 外部 CDP（或手工）推进到下一个状态。</summary>
        public void AdvanceShot(string _ = null)
        {
            _advanceRequested = true;
        }

        void Update()
        {
            if (!_waitingAdvance) return;
            if (GameInput.KeyPressed(Key.F12) || GameInput.KeyPressed(Key.F8))
                _advanceRequested = true;
        }

#if UNITY_EDITOR
        static bool _pumpInstalled;
        static void EditorPump() => UnityEditor.EditorApplication.QueuePlayerLoopUpdate();

        static void InstallEditorPump()
        {
            if (_pumpInstalled) return;
            _pumpInstalled = true;
            UnityEditor.EditorApplication.update += EditorPump;
        }

        static void RemoveEditorPump()
        {
            if (!_pumpInstalled) return;
            _pumpInstalled = false;
            UnityEditor.EditorApplication.update -= EditorPump;
        }
#endif

        async UniTask RunAsync()
        {
            bool savedRunInBackground = Application.runInBackground;
            bool savedAutoPause = GameplayEntry.AutoPauseEnabled;
            bool savedDailyAutoOpen = DailyRewardPopup.AutoOpenEnabled;
            bool savedOfferEnabled = true;
            FullDownload fullDownload = null;
            string savedLanguage = GameText.Language;
            TouchControlsMode savedTouchMode = GameInput.TouchControlsMode;
            string account = PublicTestAccounts.UiShotPrefix + DateTime.UtcNow.ToString("MMddHHmmss");
            const string password = PublicTestAccounts.Password;
            bool ok = false;
            try
            {
#if UNITY_EDITOR
                InstallEditorPump();
#endif
                Application.runInBackground = true;
                GameplayEntry.AutoPauseEnabled = false;
                DailyRewardPopup.AutoOpenEnabled = false;
#if !UNITY_WEBGL || UNITY_EDITOR
                Directory.CreateDirectory(_dir);
                _captureLogPath = Path.Combine(_dir, "capture-log.tsv");
                if (File.Exists(_captureLogPath)) File.Delete(_captureLogPath);
#endif
                Log($"START dir={(string.IsNullOrEmpty(_dir) ? "(none)" : _dir)} platform={Application.platform} " +
                    $"external={_external} unity={Application.unityVersion} screen={Screen.width}x{Screen.height}");

                await WaitOrThrow("services/scene ready",
                    () => Services.IsReady && Services.Scenes.CurrentEntry != null && !Services.Scenes.IsLoading, 180f);
                fullDownload = Services.Scenes.FullDownload;
                savedOfferEnabled = fullDownload.OfferEnabled;
                fullDownload.OfferEnabled = false;
                await UiFonts.EnsureCjkAsync();
                Log($"READY services: scene={Services.Scenes.CurrentSceneKey} language={GameText.Language} " +
                    $"screen={Screen.width}x{Screen.height} mode={SystemSettings.Current.ScreenMode}");

                // ---- Login scene: default + SDK mode ----
                await EnsureLoginScene();
                LoginHud hud = (Services.Scenes.CurrentEntry as LoginEntry)?.Hud;
                if (hud == null) throw new Exception("the login scene has no LoginHud");
                await WaitOrThrow("login hud idle", () => hud.gameObject.activeInHierarchy && !hud.IsBusy, 20f);
                await CapturePairAsync("login-default", () => hud != null && hud.Mode != LoginHudMode.Sdk && !hud.IsBusy,
                    "LoginHud account+SDK mode (dev build)");
                await CaptureLoginSdkModeAsync();
                await LoginWithFormAsync(account, password);
                await WaitOrThrow("logged-in services",
                    () => PlayerSession.IsActive && GameplayServices.IsReady && GameplayServices.Growth.Growth.Value != null &&
                          GameplayServices.DailyReward.State.Value != null, 15f);

                // ---- Main + public CC0 windows ----
                await EnsureMainScene();
                await CapturePairAsync("main", () => Services.Scenes.CurrentEntry is MainEntry, "MainHud logged in");
                await CaptureGrowthAndToastAsync();
                await CapturePlaceholderAsync();
                await CaptureConfirmPopupAsync();
                await CaptureReconnectOverlayAsync();
                await CaptureDailyRewardAsync();
                await CaptureLoadingAsync();

                // ---- Base GameplayChrome (TargetPractice) ----
                await CaptureTargetPracticeAsync();

                ok = true;
                Log($"DONE states captured; account={account}");
#if !UNITY_WEBGL || UNITY_EDITOR
                File.WriteAllText(Path.Combine(_dir, "done.txt"), "ok " + UtcNow() + "\n", new UTF8Encoding(false));
#endif
            }
            catch (Exception e)
            {
                Log($"FAIL {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                try
                {
#if !UNITY_WEBGL || UNITY_EDITOR
                    if (!string.IsNullOrEmpty(_dir))
                    {
                        Directory.CreateDirectory(_dir);
                        File.WriteAllText(Path.Combine(_dir, "failed.txt"), e.ToString() + "\n", new UTF8Encoding(false));
                    }
#endif
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                try
                {
                    GameInput.TouchControlsMode = savedTouchMode;
                    if (Services.IsReady && Services.Ui != null) Services.Ui.CloseSceneUi();
                    if (Services.IsReady && GameServices.HasNet && PlayerSession.IsActive)
                        await NetTestCommands.DevCommandAsync(Tag, GameServices.Net, "delete-account", account);
                }
                catch (Exception)
                {
                }
                try
                {
                    if (fullDownload != null) fullDownload.OfferEnabled = savedOfferEnabled;
                    DailyRewardPopup.AutoOpenEnabled = savedDailyAutoOpen;
                    GameplayEntry.AutoPauseEnabled = savedAutoPause;
                    Application.runInBackground = savedRunInBackground;
                    if (GameText.Language != savedLanguage) GameText.SetLanguage(savedLanguage, false);
                }
                catch (Exception)
                {
                }
#if UNITY_EDITOR
                RemoveEditorPump();
#endif
                Log($"EXIT ok={ok}");
#if !UNITY_EDITOR && !UNITY_WEBGL
                await WaitReal(0.5f);
                if (Application.platform == RuntimePlatform.WindowsPlayer) Application.Quit(ok ? 0 : 1);
#endif
            }
        }

        // ---- login ----

        async UniTask EnsureLoginScene()
        {
            if (Services.Scenes.CurrentEntry is LoginEntry && !Services.Scenes.IsLoading) return;
            bool returned = await GameFlow.ReturnToLoginAsync();
            await WaitOrThrow("login scene entry", () => returned && Services.Scenes.CurrentEntry is LoginEntry && !Services.Scenes.IsLoading, 60f);
        }

        async UniTask CaptureLoginSdkModeAsync()
        {
            ILoginSdk originalSdk = GameServices.HasLoginSdk ? GameServices.LoginSdk : null;
            FakeLoginSdk fake = originalSdk as FakeLoginSdk;
            bool replaced = false;
            float latency = 0.5f;
            bool replaces = false, stored = false;
            if (fake == null)
            {
                if (originalSdk == null) throw new Exception("no login SDK in this run; cannot show LoginHud SDK mode");
                fake = new FakeLoginSdk();
                GameServices.DevReplaceLoginSdk(fake);
                replaced = true;
            }
            else
            {
                latency = fake.Latency;
                replaces = fake.DevReplacesGameLogin;
                stored = fake.DevHasStoredCredential;
            }
            try
            {
                fake.Latency = 0.05f;
                fake.DevReplacesGameLogin = true;
                fake.DevHasStoredCredential = false;
                LoginEntry.DevAllowAutoLoginAgain();
                bool loaded = await GameFlow.ReturnToLoginAsync();
                await WaitOrThrow("login SDK mode", () =>
                {
                    var entry = Services.Scenes.CurrentEntry as LoginEntry;
                    return loaded && entry != null && !Services.Scenes.IsLoading && entry.Hud != null &&
                           entry.Hud.Mode == LoginHudMode.Sdk && !entry.Hud.IsBusy;
                }, 30f);
                await CapturePairAsync("login-sdk-mode",
                    () => (Services.Scenes.CurrentEntry as LoginEntry)?.Hud?.Mode == LoginHudMode.Sdk,
                    "LoginHud SDK mode (FakeLoginSdk DevReplacesGameLogin=true)");
            }
            finally
            {
                fake.DevReplacesGameLogin = replaces;
                fake.DevHasStoredCredential = stored;
                fake.Latency = latency;
                if (replaced && originalSdk != null) GameServices.DevReplaceLoginSdk(originalSdk);
                LoginEntry.DevAllowAutoLoginAgain();
                await GameFlow.ReturnToLoginAsync();
                await WaitOrThrow("login scene after SDK mode",
                    () => Services.Scenes.CurrentEntry is LoginEntry && !Services.Scenes.IsLoading &&
                          (Services.Scenes.CurrentEntry as LoginEntry)?.Hud != null, 30f);
            }
        }

        async UniTask LoginWithFormAsync(string account, string password)
        {
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            var hud = login?.Hud;
            if (hud == null) throw new Exception("no LoginHud for form login");
            await WaitOrThrow("login hud for submit", () => hud.gameObject.activeInHierarchy && !hud.IsBusy, 15f);
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                if (hud.Mode == LoginHudMode.Sdk) throw new Exception("login hud is in SDK mode; form login unavailable");
                hud.AccountField.text = account;
                hud.PasswordField.text = password;
                bool pressed = await SmokeTest.PressAsync(hud.LoginButton);
                Log($"login attempt {attempt}: pressed={pressed} account={account}");
                float deadline = Time.realtimeSinceStartup + LoginTimeoutSeconds + 5f;
                while (Time.realtimeSinceStartup < deadline)
                {
                    if (Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && Services.Scenes.CurrentEntry is MainEntry &&
                        !Services.Scenes.IsLoading && PlayerSession.IsActive)
                        return;
                    if (!hud.IsBusy && hud.IsShowingError && !GameServices.Login.IsLoggingIn) break;
                    await UniTask.NextFrame();
                }
                Log($"login attempt {attempt} failed: status='{hud.StatusText}' busy={hud.IsBusy} scene={Services.Scenes.CurrentSceneKey}");
                await WaitReal(2f);
                if (hud == null) hud = (Services.Scenes.CurrentEntry as LoginEntry)?.Hud;
                if (hud == null) throw new Exception("left the login scene while logging in");
            }
            throw new Exception($"login did not succeed after retries (status='{hud?.StatusText}')");
        }

        async UniTask EnsureMainScene()
        {
            if (Services.Scenes.CurrentEntry is MainEntry && !Services.Scenes.IsLoading) return;
            bool okMain = await GameFlow.EnterMainAsync();
            await WaitOrThrow("main scene entry", () => okMain && Services.Scenes.CurrentEntry is MainEntry && !Services.Scenes.IsLoading, 30f);
        }

        // ---- public windows ----

        async UniTask<MainHud> MainHudAsync()
        {
            await WaitOrThrow("MainEntry.Hud", () =>
            {
                var main = Services.Scenes.CurrentEntry as MainEntry;
                return main != null && main.Hud != null && !Services.Scenes.IsLoading && !Services.Ui.IsOpeningWindow;
            }, 15f);
            return ((MainEntry)Services.Scenes.CurrentEntry).Hud;
        }

        async UniTask ClickMainButtonAsync(TextKey key)
        {
            MainHud main = await MainHudAsync();
            await WaitFrames(2);
            string label = GameText.Get(key);
            Button button = main.FindButton(label);
            if (button == null) throw new Exception($"main button '{label}' ({key.Key}) not found");
            bool pressed = await SmokeTest.PressAsync(button);
            if (!pressed) throw new Exception($"main button '{label}' ({key.Key}) was not clicked (raycast blocked)");
        }

        async UniTask CaptureGrowthAndToastAsync()
        {
            await SetLanguageAsync("en");
            await ClickMainButtonAsync(EntryGrowthKey);
            await WaitOrThrow("GrowthWindow open", () =>
                Services.Ui.Find(AssetKeys.UI_GrowthWindow) is GrowthWindow w && w.Logic != null && !w.IsClosed, 10f);
            var growth = (GrowthWindow)Services.Ui.Find(AssetKeys.UI_GrowthWindow);
            await WaitReal(0.3f);
            await CaptureAsync("growth", "en", "GrowthWindow from MainHud button");
            await SetLanguageAsync("zh");
            await WaitReal(0.3f);
            await CaptureAsync("growth", "zh", "GrowthWindow from MainHud button");

            // Toast: click the small pack while gold < price -> GrowthWindowLogic calls NoticeCenter.Show (real notice path)
            await SetLanguageAsync("en");
            await WaitReal(0.2f);
            bool clicked = await SmokeTest.PressAsync(growth.SmallPackButton);
            Toast toast = null;
            bool shown = await SmokeTest.WaitFor(() =>
            {
                toast = Services.Ui.Find(UiManager.ToastKey) as Toast;
                return clicked && toast != null && toast.VisibleTexts.Contains(GrowthTexts.NotEnoughGold);
            }, 5f);
            if (!shown) throw new Exception("growth toast did not show (button click may be blocked or gold not 0)");
            await WaitReal(0.2f); // let the 0.15 s fade-in finish
            await CaptureAsync("toast", "en", "Toast from GrowthWindow not-enough-gold click", "toast");
            if (toast != null && !toast.IsClosed) toast.Close();
            await WaitFrames(2);

            await SetLanguageAsync("zh");
            await WaitReal(0.2f);
            clicked = await SmokeTest.PressAsync(growth.SmallPackButton);
            shown = await SmokeTest.WaitFor(() =>
            {
                toast = Services.Ui.Find(UiManager.ToastKey) as Toast;
                return clicked && toast != null && toast.VisibleTexts.Contains(GrowthTexts.NotEnoughGold);
            }, 5f);
            if (!shown) throw new Exception("growth toast did not show in zh");
            await WaitReal(0.2f);
            await CaptureAsync("toast", "zh", "Toast from GrowthWindow not-enough-gold click", "toast");
            if (toast != null && !toast.IsClosed) toast.Close();
            await WaitFrames(2);
            await SetLanguageAsync("en");
            ClosePanel(growth);
            await WaitOrThrow("GrowthWindow closed", () => !Services.Ui.IsOpen(AssetKeys.UI_GrowthWindow), 5f);
            await WaitFrames(2);
        }

        async UniTask CapturePlaceholderAsync()
        {
            await SetLanguageAsync("en");
            await ClickMainButtonAsync(EntryGrowthBKey);
            await WaitOrThrow("PlaceholderPanel open", () =>
                Services.Ui.Find(AssetKeys.UI_PlaceholderPanel) is PlaceholderPanel p && !p.IsClosed && p.Title != null, 10f);
            var panel = (PlaceholderPanel)Services.Ui.Find(AssetKeys.UI_PlaceholderPanel);
            await WaitReal(0.2f);
            await CaptureAsync("placeholder", "en", "PlaceholderPanel from MainHud button");
            await SetLanguageAsync("zh");
            await WaitReal(0.2f);
            await CaptureAsync("placeholder", "zh", "PlaceholderPanel from MainHud button");
            await SetLanguageAsync("en");
            ClosePanel(panel);
            await WaitOrThrow("PlaceholderPanel closed", () => !Services.Ui.IsOpen(AssetKeys.UI_PlaceholderPanel), 5f);
            await WaitFrames(2);
        }

        async UniTask CaptureConfirmPopupAsync()
        {
            foreach (string lang in new[] { "en", "zh" })
            {
                await SetLanguageAsync(lang);
                MainHud main = await MainHudAsync();
                if (main.LogoutButton == null) throw new Exception("MainHud has no logout button");
                bool pressed = await SmokeTest.PressAsync(main.LogoutButton);
                if (!pressed) throw new Exception("MainHud logout button was not clicked");
                await WaitOrThrow("ConfirmPopup open", () =>
                    Services.Ui.Find(UiManager.ConfirmPopupKey) is ConfirmPopup p && !p.IsClosed, 10f);
                var popup = (ConfirmPopup)Services.Ui.Find(UiManager.ConfirmPopupKey);
                await WaitReal(0.2f);
                await CaptureAsync("confirm-popup", lang, "ConfirmPopup from MainHud Logout button");
                if (popup.CancelButton != null && await SmokeTest.PressAsync(popup.CancelButton))
                {
                    await SmokeTest.WaitFor(() => !Services.Ui.IsOpen(UiManager.ConfirmPopupKey), 5f);
                }
                else
                {
                    ClosePanel(popup);
                }
                await WaitOrThrow("ConfirmPopup closed", () => !Services.Ui.IsOpen(UiManager.ConfirmPopupKey), 5f);
                await WaitFrames(3);
            }
            await SetLanguageAsync("en");
        }

        async UniTask CaptureReconnectOverlayAsync()
        {
            await SetLanguageAsync("en");
            var overlay = await Services.Ui.OpenSystemAsync(AssetKeys.UI_ReconnectOverlay);
            await WaitOrThrow("ReconnectOverlay open", () => overlay != null && !overlay.IsClosed && Services.Ui.IsOpen(AssetKeys.UI_ReconnectOverlay), 10f);
            await WaitReal(0.2f);
            await CaptureAsync("reconnect-overlay", "en", "ReconnectOverlay via UiManager.OpenSystemAsync (same call as ConnectionWatcher)");
            await SetLanguageAsync("zh");
            await WaitReal(0.2f);
            await CaptureAsync("reconnect-overlay", "zh", "ReconnectOverlay via UiManager.OpenSystemAsync (same call as ConnectionWatcher)");
            await SetLanguageAsync("en");
            Services.Ui.DevCloseSystem();
            await WaitOrThrow("ReconnectOverlay closed", () => !Services.Ui.IsOpen(AssetKeys.UI_ReconnectOverlay), 5f);
            await WaitFrames(2);
        }

        async UniTask CaptureDailyRewardAsync()
        {
            await SetLanguageAsync("en");
            await ClickMainButtonAsync(DailyRewardTitleKey);
            await WaitOrThrow("DailyRewardWindow open", () =>
                Services.Ui.Find(AssetKeys.UI_DailyRewardWindow) is DailyRewardWindow w && w.Logic != null && !w.IsClosed, 10f);
            var window = (DailyRewardWindow)Services.Ui.Find(AssetKeys.UI_DailyRewardWindow);
            await WaitOrThrow("DailyReward state", () =>
                GameplayServices.DailyReward.State.Value != null && !GameplayServices.DailyReward.Busy.Value, 10f);
            await WaitOrThrow("DailyReward claimable", () => window.Logic != null && window.Logic.CanClaim, 10f);
            await WaitReal(0.3f);
            await CaptureAsync("daily-reward-claimable", "en", "DailyRewardWindow from MainHud button (today claimable)");
            await SetLanguageAsync("zh");
            await WaitReal(0.4f);
            await CaptureAsync("daily-reward-claimable", "zh", "DailyRewardWindow from MainHud button (today claimable)");
            await SetLanguageAsync("en");
            await WaitReal(0.3f);

            bool claimClicked = await SmokeTest.PressAsync(window.ClaimButton);
            if (!claimClicked) throw new Exception("DailyRewardWindow Claim button was not clicked");
            await WaitOrThrow("daily reward claimed", () =>
                GameplayServices.DailyReward.State.Value != null && GameplayServices.DailyReward.State.Value.ClaimedToday &&
                !GameplayServices.DailyReward.Busy.Value, 10f);
            Toast toast = null;
            await SmokeTest.WaitFor(() =>
            {
                toast = Services.Ui.Find(UiManager.ToastKey) as Toast;
                return toast != null && toast.VisibleTexts.Count > 0;
            }, 5f);
            if (toast != null)
            {
                await WaitReal(0.2f);
                await CaptureAsync("daily-reward-claim-toast", "en", "Toast after claiming today's daily reward", "toast");
                if (!toast.IsClosed) toast.Close();
                await WaitFrames(3);
            }
            await WaitReal(0.2f);
            await CaptureAsync("daily-reward-claimed", "en", "DailyRewardWindow after claim (claimed card + countdown)");
            await SetLanguageAsync("zh");
            await WaitReal(0.4f);
            await CaptureAsync("daily-reward-claimed", "zh", "DailyRewardWindow after claim (claimed card + countdown)");
            await SetLanguageAsync("en");
            ClosePanel(window);
            await WaitOrThrow("DailyRewardWindow closed", () => !Services.Ui.IsOpen(AssetKeys.UI_DailyRewardWindow), 5f);
            await WaitFrames(2);
        }

        async UniTask CaptureLoadingAsync()
        {
            LoadingScreen screen = LoadingScreen.Instance;
            if (screen == null) throw new Exception("LoadingScreen.Instance is null");
            // 走真实 SceneLoader.LoadAsync 路径：正式加载界面已移除，Scene/Main 与 Scene/TargetPractice 都用框架公共界面；两种语言各截一次。
            foreach (string lang in new[] { "en", "zh" })
            {
                await CaptureLoadingViaSceneAsync(AssetKeys.Scene_Main, "loading", lang, LoadingInterfaceRegistry.FrameworkPublic,
                    "real SceneLoader.LoadAsync(Scene/Main); framework public loading interface");
            }
            foreach (string lang in new[] { "en", "zh" })
            {
                await CaptureLoadingViaSceneAsync(AssetKeys.Scene_TargetPractice, "loading-public", lang,
                    LoadingInterfaceRegistry.FrameworkPublic,
                    "real SceneLoader.LoadAsync(Scene/TargetPractice); framework public loading interface");
            }
            bool back = await GameFlow.EnterMainAsync();
            await WaitOrThrow("main scene after loading shots",
                () => back && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && Services.Scenes.CurrentEntry is MainEntry && !Services.Scenes.IsLoading, 60f);
            await SetLanguageAsync("en");
            await WaitFrames(2);
        }

        async UniTask CaptureLoadingViaSceneAsync(string sceneKey, string state, string language, string expectedInterface, string note)
        {
            LoadingScreen screen = LoadingScreen.Instance;
            if (screen == null) throw new Exception("LoadingScreen.Instance is null");
            await SetLanguageAsync(language);
            _loadingShotState = state;
            _loadingShotLang = language;
            _loadingShotExpected = expectedInterface;
            _loadingShotNote = note;
            _loadingShotPending = true;
            _loadingShotStarted = false;
            _loadingShotInterface = null;
            _loadingShotError = null;
            screen.InterfaceActivated += OnLoadingShotActivated;
            try
            {
                UniTask task = Services.Scenes.LoadAsync(sceneKey);
                while (task.Status == UniTaskStatus.Pending) await UniTask.NextFrame();
                await task;
                if (_loadingShotStarted) await _loadingShotDone;
                if (_loadingShotError != null) throw new Exception(_loadingShotError);
                if (_loadingShotInterface != expectedInterface)
                    throw new Exception($"loading shot expected interface '{expectedInterface}' but saw '{_loadingShotInterface ?? "(none)"}'");
            }
            finally
            {
                screen.InterfaceActivated -= OnLoadingShotActivated;
                _loadingShotPending = false;
            }
            await WaitOrThrow("scene loader idle after loading shot", () => !Services.Scenes.IsLoading, 30f);
        }

        void OnLoadingShotActivated(LoadingScreen.InterfaceActivation activation)
        {
            if (!_loadingShotPending || !activation.Visible) return;
            if (!string.Equals(activation.InterfaceId, _loadingShotExpected, StringComparison.Ordinal)) return;
            _loadingShotPending = false;
            _loadingShotStarted = true;
            _loadingShotInterface = activation.InterfaceId;
            _loadingShotDone = CaptureLoadingFrameAsync(activation);
        }

        async UniTask CaptureLoadingFrameAsync(LoadingScreen.InterfaceActivation activation)
        {
            LoadingScreen screen = LoadingScreen.Instance;
            if (screen == null) throw new Exception("LoadingScreen.Instance is null during loading shot");
            // 加载界面显示时进度条会平滑走到 100%，EndAsync 收尾期间仍保持显示；等显示进度到 45% 左右再截，
            // 画面里能看到进度条、百分比和阶段文字，且此时离隐藏还有余量。
            float deadline = Time.realtimeSinceStartup + 3f;
            while (screen.IsVisible && screen.DisplayedValue < 0.45f && Time.realtimeSinceStartup < deadline)
                await UniTask.NextFrame();
            if (!screen.IsVisible || !string.Equals(screen.ActiveInterfaceId, _loadingShotExpected, StringComparison.Ordinal))
            {
                _loadingShotError = $"loading shot '{_loadingShotState}/{_loadingShotLang}' missed the loading screen " +
                                    $"(visible={screen.IsVisible}, active={screen.ActiveInterfaceId}, expected={_loadingShotExpected})";
                return;
            }
            string details = $"{_loadingShotNote}; interface={activation.InterfaceId} scene={activation.SceneKey} " +
                             $"displayed={screen.DisplayedValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
            await CaptureAsync(_loadingShotState, _loadingShotLang, details, "loading");
        }

        // ---- TargetPractice (base GameplayChrome) ----

        async UniTask CaptureTargetPracticeAsync()
        {
            // en pass: pause (en + zh via live language switch) and result (en)
            await SetLanguageAsync("en");
            await ClickMainButtonAsync(EntryTargetPracticeKey);
            await WaitOrThrow("TargetPractice playing", () =>
                Services.Scenes.CurrentEntry is TargetPracticeEntry p && p.State == GameplayState.Playing &&
                !Services.Scenes.IsLoading, 30f);
            var entry = (TargetPracticeEntry)Services.Scenes.CurrentEntry;
            entry.SpawningEnabled = false;
            await WaitFrames(3);
            await CaptureAsync("targetpractice-playing", "en", "TargetPractice HUD (base GameplayChrome, SpawningEnabled=false)");

            bool pauseClicked = await SmokeTest.PressAsync(entry.Chrome.PauseButton);
            await WaitOrThrow("TargetPractice paused", () => pauseClicked && entry.State == GameplayState.Paused && entry.PausePanel != null, 5f);
            await WaitReal(0.2f);
            await CaptureAsync("targetpractice-pause", "en", "GameplayPausePanel window from Pause button");
            await SetLanguageAsync("zh");
            await WaitReal(0.3f);
            await CaptureAsync("targetpractice-pause", "zh", "GameplayPausePanel window from Pause button");
            await SetLanguageAsync("en");
            await WaitReal(0.2f);
            bool resumeClicked = await SmokeTest.PressAsync(entry.PausePanel.ResumeButton);
            await WaitOrThrow("TargetPractice resumed", () => resumeClicked && entry.State == GameplayState.Playing && entry.PausePanel == null, 5f);
            await WaitFrames(2);

            entry.EndRoundSoon();
            await WaitOrThrow("TargetPractice finished", () => entry.State == GameplayState.Finished && entry.ResultPanel != null, 5f);
            await SmokeTest.WaitFor(() => entry.ResultPanel == null || entry.ResultPanel.RewardText != GameplayEntry.ClaimingRewardText || PlayerSession.IsActive == false, 6f);
            await WaitReal(0.3f);
            string rewardEn = entry.ResultPanel != null ? entry.ResultPanel.RewardText : "";
            await CaptureAsync("targetpractice-result", "en", "GameplayResultPanel window from round end (score entry path; reward row='" + rewardEn + "')");
            await SmokeTest.PressAsync(entry.ResultPanel != null ? entry.ResultPanel.BackButton : null);
            await WaitOrThrow("back to Main after TargetPractice", () =>
                Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && Services.Scenes.CurrentEntry is MainEntry && !Services.Scenes.IsLoading, 30f);
            await WaitFrames(3);

            // zh pass: fresh round so the code-set result strings are Chinese
            await SetLanguageAsync("zh");
            await ClickMainButtonAsync(EntryTargetPracticeKey);
            await WaitOrThrow("TargetPractice playing (zh)", () =>
                Services.Scenes.CurrentEntry is TargetPracticeEntry p && p.State == GameplayState.Playing &&
                !Services.Scenes.IsLoading, 30f);
            var entryZh = (TargetPracticeEntry)Services.Scenes.CurrentEntry;
            entryZh.SpawningEnabled = false;
            await WaitFrames(2);
            entryZh.EndRoundSoon();
            await WaitOrThrow("TargetPractice finished (zh)", () => entryZh.State == GameplayState.Finished && entryZh.ResultPanel != null, 5f);
            await SmokeTest.WaitFor(() => entryZh.ResultPanel == null || entryZh.ResultPanel.RewardText != GameplayEntry.ClaimingRewardText, 6f);
            await WaitReal(0.3f);
            string rewardZh = entryZh.ResultPanel != null ? entryZh.ResultPanel.RewardText : "";
            await CaptureAsync("targetpractice-result", "zh", "GameplayResultPanel window from round end (zh; reward row='" + rewardZh + "')");
            await SmokeTest.PressAsync(entryZh.ResultPanel != null ? entryZh.ResultPanel.BackButton : null);
            await WaitOrThrow("back to Main after TargetPractice (zh)", () =>
                Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && Services.Scenes.CurrentEntry is MainEntry && !Services.Scenes.IsLoading, 30f);
            await SetLanguageAsync("en");
            await WaitFrames(3);
        }

        // ---- helpers ----

        async UniTask SetLanguageAsync(string language)
        {
            if (GameText.Language != language) GameText.SetLanguage(language, false);
            await WaitFrames(2);
            await WaitReal(0.15f);
        }

        async UniTask CapturePairAsync(string state, Func<bool> ready, string note)
        {
            await SetLanguageAsync("en");
            await WaitOrThrow(state + " ready (en)", ready, 10f);
            await CaptureAsync(state, "en", note);
            await SetLanguageAsync("zh");
            await WaitOrThrow(state + " ready (zh)", ready, 10f);
            await CaptureAsync(state, "zh", note);
            await SetLanguageAsync("en");
        }

        async UniTask CaptureAsync(string state, string language, string note, string kind = null)
        {
            await WaitFrames(3);
            string file = state + "-" + language + ".png";
            string mode = SystemSettings.Current.ScreenMode == ScreenMode.Landscape ? "landscape" : "portrait";
            string utc = UtcNow();
            Log($"META state={state} lang={language} file={file} res={Screen.width}x{Screen.height} screen_mode={mode} utc={utc} " +
                $"kind={kind ?? "shot"} note={note.Replace('\n', ' ')}");
            if (_external)
            {
                _waitingAdvance = true;
                _advanceRequested = false;
                Log($"READY state={state} lang={language} file={file} res={Screen.width}x{Screen.height} screen_mode={mode} utc={utc}");
                float deadline = Time.realtimeSinceStartup + 240f;
                while (!_advanceRequested && Time.realtimeSinceStartup < deadline) await UniTask.NextFrame();
                _waitingAdvance = false;
                if (!_advanceRequested) throw new TimeoutException($"external capture did not advance for {state} {language}");
                _advanceRequested = false;
                Log($"ADVANCED state={state} lang={language}");
                return;
            }

            string pathForApi;
            string checkPath;
            if (Application.platform == RuntimePlatform.Android)
            {
                pathForApi = "uiShots/" + file;
                string dir = Path.Combine(Application.persistentDataPath, "uiShots");
                Directory.CreateDirectory(dir);
                checkPath = Path.Combine(dir, file);
            }
            else
            {
                Directory.CreateDirectory(_dir);
                checkPath = Path.Combine(_dir, file);
                pathForApi = checkPath;
            }
            try
            {
                if (File.Exists(checkPath)) File.Delete(checkPath);
            }
            catch (Exception)
            {
            }
            ScreenCapture.CaptureScreenshot(pathForApi);
            float captureDeadline = Time.realtimeSinceStartup + 12f;
            while (Time.realtimeSinceStartup < captureDeadline)
            {
                if (File.Exists(checkPath))
                {
                    try
                    {
                        var info = new FileInfo(checkPath);
                        if (info.Length > 0)
                        {
                            string capturedUtc = UtcNow();
                            long bytes = info.Length;
                            Log($"CAPTURED state={state} lang={language} file={file} bytes={bytes} res={Screen.width}x{Screen.height} utc={capturedUtc}");
                            AppendCaptureLog(state, language, file, mode, capturedUtc, kind ?? "shot", note);
                            await UniTask.NextFrame();
                            return;
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
                await UniTask.NextFrame();
            }
            throw new TimeoutException($"ScreenCapture did not write {checkPath} within 12 s");
        }

        void AppendCaptureLog(string state, string language, string file, string mode, string utc, string kind, string note)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            if (string.IsNullOrEmpty(_captureLogPath)) return;
            try
            {
                string line = $"{state}\t{language}\t{file}\t{Screen.width}x{Screen.height}\t{mode}\t{utc}\t{kind}\t{note.Replace('\n', ' ')}\n";
                File.AppendAllText(_captureLogPath, line, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} could not append capture log: {e.Message}");
            }
#endif
        }

        static void ClosePanel(UiPanel panel)
        {
            if (panel != null && !panel.IsClosed) panel.Close();
        }

        static string UtcNow() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        static async UniTask WaitFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.NextFrame();
        }

        static async UniTask WaitReal(float seconds)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end) await UniTask.NextFrame();
        }

        static async UniTask WaitOrThrow(string what, Func<bool> condition, float seconds)
        {
            if (!await SmokeTest.WaitFor(condition, seconds))
                throw new TimeoutException($"timed out waiting for {what} ({seconds:0.#} s)");
        }

        static void Log(string message) => Debug.Log($"{Tag} {message}");
    }
}
#endif
