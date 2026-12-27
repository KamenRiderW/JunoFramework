using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Login;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Gameplay.Service;
using JunoFramework.Gameplay.TargetPractice;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 玩法窗口行为断言组：TargetPractice 按新窗口栈断言。
    /// 基础 TargetPractice 覆盖：
    /// - Playing 只开着非阻塞暂停按钮窗口 GameplayChrome（不挡输入、不接返回键、不要光标、只有 PauseButton 接收射线）；
    ///   暂停/继续走 GameplayPausePanel 模态窗口（HandlesPauseKey/HandlesBack → Resume、退出按钮），返回键/暂停键/按钮矩阵；
    ///   EnterDeath 的 DeathPanelKey==null 分支（不开死亡窗、兜底挡住输入、暂停按钮保持可见；从 Playing/Paused 两路；Respawn/按钮回 Playing）；
    ///   结算 GameplayResultPanel（奖励行 Claiming→+N Gold/失败文案、离场晚到、未登录空行、返回按钮/返回键）；
    ///   ConfirmPopup 在顶时暂停键被吞、返回键取消弹框；
    ///   异步/失败路径（DevSimulateOpenDelay 下 pending 临时挡板、Resume/切场景取消、错 key/空 key/OnOpen 抛异常时 [Gameplay] 错误 + 兜底 BlockCount 1 +
    ///   屏幕暂停按钮脱困；退出后状态方法被忽略并打 ignored after exit；QuitAsync 在途 Resume 被 _quitting 拦）；
    ///   CloseSceneUi 切场景清理（窗口栈/BlockCount/TimeScaleRequestCount/timeScale/AnyPanelNeedsCursor/光标）。
    /// 预期额外日志：新的 [Gameplay] 错误类别与失败注入触发的 [UI] 错误在 GameplayTestSuites provider 登记；其它断言或失败路径不产生未登记错误/警告。
    /// </summary>
    public class GameplayUiWindowSmokeTest : MonoBehaviour
    {
        const string Tag = "[GameplayUiWindowSmokeTest]";

        const string PracticeSceneKey = AssetKeys.Scene_TargetPractice;
        const string Account = PublicTestAccounts.UiWindow;
        const string Password = PublicTestAccounts.Password;

        HighScoreIsolation _highScores;
        bool _cleanedUp;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool ok = false;
            bool autoPause = GameplayEntry.AutoPauseEnabled;
            bool runInBackground = Application.runInBackground;
            string language = GameText.Language;
            bool devMode = DevMode.Enabled;
            GameplayEntry.AutoPauseEnabled = false;
            DevMode.Enabled = false;
            GameText.SetLanguage("en", false);
            _highScores = new HighScoreIsolation();
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady || Services.Ui == null)
                {
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first");
                }
                else
                {
                    Debug.Log($"{Tag} START scene={Services.Scenes.CurrentSceneKey} language={GameText.Language} unity={Application.unityVersion}");
                    await GameFlow.ReturnToLoginAsync();
                    await TargetPracticePlayingAndPauseButtons();
                    await TargetPracticeDeathNullBranch();
                    await TargetPracticeFinishedAndQuit();
                    await TargetPracticeConfirmPopup();
                    await TargetPracticeFailureAndAsync();
                    await TargetPracticeCloseSceneCleanup();
                    await TargetPracticeLifecycleAfterExit();
                    await RewardLineSuccessAndLateArrival();
                    Check(_highScores.RealKeyUnchanged,
                        "the rounds write only the injected in-memory best-score store; the real PlayerPrefs key is unchanged");
                    Debug.Log($"{Tag} DONE");
                    ok = true;
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                GameplayEntry.DevKeyOverride = null;
                GameplayEntry.DevThrowPausePanelOnOpen = false;
                try
                {
                    if (Services.IsReady && Services.Ui != null) Services.Ui.DevSimulateOpenDelay(0f);
                }
                catch (Exception)
                {
                }
                if (!_cleanedUp)
                {
                    try
                    {
                        GameServices.Net.DevServerCommand("delay", null, "0");
                        GameServices.Net.DevServerCommand("delete-account", null, Account);
                    }
                    catch (Exception)
                    {
                    }
                }
                _highScores?.Dispose();
                _highScores = null;
                if (GameText.Language != language) GameText.SetLanguage(language, false);
                GameplayEntry.AutoPauseEnabled = autoPause;
                DevMode.Enabled = devMode;
                Application.runInBackground = runInBackground;
            }
            if (!ok) await RecoverToMainAfterFailure();
            Destroy(gameObject);
        }

        async UniTask RecoverToMainAfterFailure()
        {
            try
            {
                if (!Services.IsReady) return;
                if (Services.Scenes.IsLoading) await SmokeTest.WaitFor(() => !Services.Scenes.IsLoading, 30f);
                Services.Ui?.CloseSceneUi();
                if (Services.Scenes.CurrentSceneKey != AssetKeys.Scene_Main) await GameFlow.ReturnToMainAsync();
                await SmokeTest.WaitFor(() => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);
                await SmokeTest.WaitFor(() => Time.timeScale == 1f, 5f);
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: failure cleanup did not finish: {e.Message}");
            }
        }

        // ---- 1. TargetPractice: Chrome/PausePanel windows, buttons, keys, auto pause ----

        async UniTask TargetPracticePlayingAndPauseButtons()
        {
            Debug.Log($"{Tag} -- TargetPracticePlayingAndPauseButtons");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the playing/pause window checks");
                return;
            }
            var ui = Services.Ui;
            var chrome = entry.Chrome;
            int rayTargets = 0;
            string rayName = "";
            if (chrome != null)
            {
                foreach (var g in chrome.GetComponentsInChildren<Graphic>(true))
                {
                    if (!g.raycastTarget) continue;
                    rayTargets++;
                    rayName = g.name;
                }
            }
            Check(chrome != null && entry.State == GameplayState.Playing && Time.timeScale == 1f
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && chrome.Layer == UiLayer.Window && !chrome.BlocksGameplayInput && !chrome.HandlesBack && !chrome.HandlesPauseKey
                  && !chrome.NeedsCursor && !chrome.AllowMultiple
                  && chrome.IsPauseButtonVisible && entry.PausePanel == null && entry.DeathPanel == null && entry.ResultPanel == null
                  && ui.WindowCount == 1 && ReferenceEquals(ui.TopWindow, chrome)
                  && rayTargets == 1 && rayName == "PauseButton",
                "TargetPractice Playing: Chrome is the only window (non-blocking, no back/pause/cursor, only PauseButton raycasts), block/time 0, pause button shown");

            bool pauseKeyPaused = ui.HandlePauseKey();
            await WaitFrames(1);
            Check(pauseKeyPaused && entry.State == GameplayState.Paused && Time.timeScale == 0f
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && entry.PausePanel != null && ReferenceEquals(ui.TopWindow, entry.PausePanel)
                  && entry.PausePanel.HandlesBack && entry.PausePanel.HandlesPauseKey && entry.PausePanel.BlocksGameplayInput
                  && !entry.PausePanel.AllowMultiple && !entry.PausePanel.NeedsCursor
                  && ui.WindowCount == 2 && StackNames(ui) == "GameplayChrome,GameplayPausePanel"
                  && !chrome.IsPauseButtonVisible,
                "HandlePauseKey in Playing pauses: PausePanel is the top modal (blocks input, handles back+pause, not cursor), BlockCount 1, TimeScaleRequestCount 1, timeScale 0, pause button hidden");

            entry.Pause();
            Check(entry.State == GameplayState.Paused && ui.WindowCount == 2 && entry.PausePanel != null
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "calling Pause again while Paused is ignored: still one PausePanel, BlockCount 1, TimeScaleRequestCount 1");

            bool pauseKeyResumed = ui.HandlePauseKey();
            await WaitFrames(1);
            Check(pauseKeyResumed && entry.State == GameplayState.Playing && Time.timeScale == 1f
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && entry.PausePanel == null && ui.WindowCount == 1 && chrome.IsPauseButtonVisible,
                "HandlePauseKey in Paused resumes through PausePanel.OnPauseKey: Playing, block/time released, PausePanel closed, pause button shown");

            entry.Resume();
            Check(entry.State == GameplayState.Playing && ui.WindowCount == 1
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "calling Resume while Playing is ignored: no extra window/block/time request");

            bool backPaused = ui.HandleBack();
            Check(backPaused && entry.State == GameplayState.Paused && Time.timeScale == 0f
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && entry.PausePanel != null && ReferenceEquals(ui.TopWindow, entry.PausePanel),
                "HandleBack in Playing pauses: PausePanel top window, one input block, one time request, timeScale 0");

            bool backResumed = ui.HandleBack();
            Check(backResumed && entry.State == GameplayState.Playing && Time.timeScale == 1f
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && entry.PausePanel == null && ui.WindowCount == 1,
                "HandleBack in Paused resumes through PausePanel.OnBack: block/time released, timeScale 1, PausePanel closed");

            bool pressPause = await SmokeTest.PressAsync(chrome.PauseButton);
            Check(pressPause && entry.State == GameplayState.Paused && entry.PausePanel != null
                  && entry.PausePanel.ResumeButton != null && entry.PausePanel.QuitButton != null
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "the pause button pauses: PausePanel shown with Resume/Quit buttons, one input block and one time request");

            bool pressResume = await SmokeTest.PressAsync(entry.PausePanel.ResumeButton);
            Check(pressResume && entry.State == GameplayState.Playing && entry.PausePanel == null
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "the resume button resumes: PausePanel closed, block/time requests released");

            GameplayEntry.AutoPauseEnabled = false;
            entry.HandleBackground();
            bool ignored = entry.State == GameplayState.Playing;
            GameplayEntry.AutoPauseEnabled = true;
            entry.HandleBackground();
            GameplayEntry.AutoPauseEnabled = false;
            Check(ignored && entry.State == GameplayState.Paused && entry.PausePanel != null
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "HandleBackground auto-pauses while Playing (ignored while auto-pause is off): PausePanel open, block/time 1");
            entry.Resume();
            Check(entry.State == GameplayState.Playing && entry.PausePanel == null && ui.WindowCount == 1
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "Resume after the auto-pause closes PausePanel and releases block/time requests");

            entry.Pause();
            bool quitPressed = await SmokeTest.PressAsync(entry.PausePanel.QuitButton);
            bool main = await WaitForMainAsync();
            Check(quitPressed && main && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && ui.WindowCount == 0,
                "the Quit button on the pause panel returns to Main with the window stack empty and block/time requests released");
        }

        // ---- 2. TargetPractice: DeathPanelKey == null branch ----

        async UniTask TargetPracticeDeathNullBranch()
        {
            Debug.Log($"{Tag} -- TargetPracticeDeathNullBranch");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the death null-branch checks");
                return;
            }
            var ui = Services.Ui;
            var chrome = entry.Chrome;
            entry.EnterDeath("TargetPractice", "no death panel");
            Check(entry.State == GameplayState.Dead && Time.timeScale == 0f
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && entry.DeathPanel == null && entry.PausePanel == null && entry.ResultPanel == null
                  && ui.WindowCount == 1 && chrome.IsPauseButtonVisible,
                "EnterDeath from Playing with DeathPanelKey==null: Dead, one fallback input block + one time request, no death window, pause button stays visible");

            bool pauseKeyDead = ui.HandlePauseKey();
            Check(!pauseKeyDead && entry.State == GameplayState.Dead && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "HandlePauseKey in Dead does nothing and keeps block/time requests");

            bool backDead = ui.HandleBack();
            Check(backDead && entry.State == GameplayState.Playing && Time.timeScale == 1f
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && ui.WindowCount == 1 && chrome.IsPauseButtonVisible && entry.PausePanel == null && entry.DeathPanel == null,
                "HandleBack in Dead respawns: Playing, block/time released, pause button shown, no panels");

            entry.Pause();
            entry.EnterDeath("TargetPractice", "from paused");
            Check(entry.State == GameplayState.Dead && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && entry.PausePanel == null && entry.DeathPanel == null && ui.WindowCount == 1
                  && chrome.IsPauseButtonVisible && Time.timeScale == 0f,
                "EnterDeath from Paused on base TargetPractice closes PausePanel, keeps one fallback input block and time request, and shows the pause button");

            bool pauseKeyDead2 = ui.HandlePauseKey();
            Check(!pauseKeyDead2 && entry.State == GameplayState.Dead && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "HandlePauseKey in Dead after Paused->Dead still does nothing and keeps block/time requests");

            bool respawnButton = await SmokeTest.PressAsync(chrome.PauseButton);
            await WaitFrames(1);
            Check(respawnButton && entry.State == GameplayState.Playing && Time.timeScale == 1f
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && chrome.IsPauseButtonVisible && ui.WindowCount == 1,
                "the screen pause button in Dead dispatches OnRespawnRequested (Respawn): Playing, block/time released");

            entry.EnterDeath("TargetPractice", "direct respawn");
            entry.Respawn();
            Check(entry.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && ui.WindowCount == 1 && chrome.IsPauseButtonVisible,
                "Respawn from Dead clears the fallback block and time request and returns to Playing");

            using (var logs = new SmokeTest.LogScope())
            {
                entry.Respawn();
                entry.EnterDeath("TargetPractice", "again");
                entry.EnterDeath("TargetPractice", "ignored while Dead");
                Check(entry.State == GameplayState.Dead && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                      && ui.WindowCount == 1
                      && logs.Count(LogType.Warning, "Respawn ignored") == 1
                      && logs.Count(LogType.Warning, "EnterDeath ignored") == 1,
                    "repeated Respawn/EnterDeath calls in the wrong state are ignored with the existing warning logs and do not add windows or holds");
            }
            entry.Respawn();
            Check(entry.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && ui.WindowCount == 1,
                "Respawn after the ignored calls still releases the fallback block/time request exactly once");
            await GameFlow.ReturnToMainAsync();
            await WaitForMainAsync();
        }

        // ---- 3. TargetPractice: Finished / result window / quit ----

        async UniTask TargetPracticeFinishedAndQuit()
        {
            Debug.Log($"{Tag} -- TargetPracticeFinishedAndQuit");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the result window checks");
                return;
            }
            var ui = Services.Ui;
            var chrome = entry.Chrome;
            Check(!PlayerSession.IsActive, "the round runs without a logged-in player (the reward line stays empty)");
            entry.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => entry.State == GameplayState.Finished, 2f);
            var result = entry.ResultPanel;
            Check(entry.State == GameplayState.Finished && Time.timeScale == 0f
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && result != null && ReferenceEquals(ui.TopWindow, result)
                  && result.HandlesBack && !result.HandlesPauseKey && result.BlocksGameplayInput && !result.NeedsCursor
                  && ui.WindowCount == 2 && StackNames(ui) == "GameplayChrome,GameplayResultPanel"
                  && !chrome.IsPauseButtonVisible && entry.PausePanel == null && entry.DeathPanel == null,
                "time-up on TargetPractice: Finished with GameplayResultPanel as the top modal window, one block/time request, timeScale 0, pause button hidden");

            Check(entry.RewardRequestId == 0 && result != null && result.RewardText == ""
                  && result.Title.Length > 0 && result.Summary.Contains("Score:"),
                "not logged in: finishing the round claims no reward, the reward line stays empty, title/summary filled");

            entry.Pause();
            entry.HandleBackground();
            Check(entry.State == GameplayState.Finished && ui.WindowCount == 2
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "Pause/auto-pause do nothing while Finished: same result window and holds");

            bool pauseKeyFinished = ui.HandlePauseKey();
            Check(!pauseKeyFinished && entry.State == GameplayState.Finished
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                "HandlePauseKey in Finished is swallowed by ResultPanel (HandlesBack only) and keeps block/time requests");

            bool resultBack = await SmokeTest.PressAsync(result != null ? result.BackButton : null);
            bool main = await WaitForMainAsync();
            Check(resultBack && main && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && ui.WindowCount == 0,
                "the result Back button returns to Main with the window stack empty and block/time requests released");

            var second = await EnterPracticeAsync();
            if (second == null)
            {
                Check(false, "re-entered TargetPractice for the Finished back-key check");
                return;
            }
            second.EndRoundSoon();
            await SmokeTest.WaitUntil(Tag, () => second.State == GameplayState.Finished, 2f);
            bool back = Services.Ui.HandleBack();
            bool main2 = await WaitForMainAsync();
            Check(back && main2 && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "HandleBack in Finished goes through ResultPanel.OnBack -> BackClicked and returns to Main with block/time requests released");

            GameplayEntry.DevKeyOverride = (slot, key) => slot == "Result" ? AssetKeys.UI_PlaceholderPanel : null;
            var failedEntry = await EnterPracticeAsync();
            if (failedEntry == null)
            {
                GameplayEntry.DevKeyOverride = null;
                Check(false, "entered TargetPractice for the result failure-exit check");
                return;
            }
            failedEntry.EndRoundSoon();
            bool failedFinished = await SmokeTest.WaitFor(() =>
                failedEntry.State == GameplayState.Finished && failedEntry.ResultPanel == null
                && failedEntry.Chrome != null && failedEntry.Chrome.IsPauseButtonVisible
                && !Services.Ui.IsOpeningWindow, 5f);
            GameplayEntry.DevKeyOverride = null;
            var failedChrome = failedEntry.Chrome;
            Check(failedFinished && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                  && Services.Ui.WindowCount == 1,
                "ResultPanel open failure (wrong key) keeps the state Finished with one fallback input block and the pause button visible as the way out");
            bool quitEscaped = await SmokeTest.PressAsync(failedChrome != null ? failedChrome.PauseButton : null);
            bool main3 = await WaitForMainAsync();
            Check(quitEscaped && main3 && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && Services.Ui.WindowCount == 0,
                "the pause button in a failed Finished state dispatches QuitAsync: returns to Main with window stack and holds released");
        }


        // ---- 4. TargetPractice: ConfirmPopup on top swallows pause and cancels on back ----

        async UniTask TargetPracticeConfirmPopup()
        {
            Debug.Log($"{Tag} -- TargetPracticeConfirmPopup");
            var confirmEntry = await EnterPracticeAsync();
            if (confirmEntry == null)
            {
                Check(false, "entered TargetPractice for the ConfirmPopup combination check");
                return;
            }
            var confirmTask = Services.Ui.ConfirmAsync("Confirm", "Pause blocked?");
            bool popupOpen = await SmokeTest.WaitFor(
                () => Services.Ui.Find(UiManager.ConfirmPopupKey) != null && !Services.Ui.IsOpeningWindow, 5f);
            bool pauseKeyPopup = Services.Ui.HandlePauseKey();
            bool popupStays = Services.Ui.Find(UiManager.ConfirmPopupKey) != null && confirmEntry.State == GameplayState.Playing;
            bool backPopup = Services.Ui.HandleBack();
            bool confirmResult = await confirmTask;
            await WaitFrames(1);
            Check(popupOpen && !pauseKeyPopup && popupStays && backPopup && !confirmResult
                  && confirmEntry.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "ConfirmPopup on top: HandlePauseKey is swallowed and HandleBack cancels the popup (returns false) without pausing the round");
            await GameFlow.ReturnToMainAsync();
            await WaitForMainAsync();
        }

        // ---- 5. TargetPractice: failure/async paths (OpenModal) + exit guards ----

        async UniTask TargetPracticeFailureAndAsync()
        {
            Debug.Log($"{Tag} -- TargetPracticeFailureAndAsync");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the failure/async modal checks");
                return;
            }
            var ui = Services.Ui;
            var chrome = entry.Chrome;

            ui.DevSimulateOpenDelay(0.35f);
            entry.Pause();
            bool pendingShape = entry.State == GameplayState.Paused && entry.PausePanel == null
                                && ui.WindowCount == 1 && GameInput.BlockCount == 1
                                && GameTime.TimeScaleRequestCount == 1 && !chrome.IsPauseButtonVisible;
            bool opened = await SmokeTest.WaitFor(() => entry.PausePanel != null && !ui.IsOpeningWindow, 3f);
            ui.DevSimulateOpenDelay(0f);
            Check(pendingShape && opened && entry.State == GameplayState.Paused && entry.PausePanel != null
                  && ui.WindowCount == 2 && ReferenceEquals(ui.TopWindow, entry.PausePanel)
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1 && !chrome.IsPauseButtonVisible,
                "DevSimulateOpenDelay + Pause(): while pending one temp input block (BlockCount 1, no panel), after completion PausePanel opens and BlockCount stays exactly 1");
            entry.Resume();
            Check(entry.State == GameplayState.Playing && entry.PausePanel == null && ui.WindowCount == 1
                  && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0 && chrome.IsPauseButtonVisible,
                "Resume after the delayed open closes PausePanel and releases block/time requests");

            ui.DevSimulateOpenDelay(0.35f);
            entry.Pause();
            bool pendingCancel = entry.State == GameplayState.Paused && entry.PausePanel == null
                                 && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1;
            entry.Resume();
            ui.DevSimulateOpenDelay(0f);
            await UniTask.Delay(TimeSpan.FromSeconds(0.5f), DelayType.Realtime);
            Check(pendingCancel && entry.State == GameplayState.Playing && entry.PausePanel == null
                  && ui.WindowCount == 1 && !ui.IsOpeningWindow && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && chrome.IsPauseButtonVisible,
                "Resume while the modal open is pending cancels it: no late PausePanel is instantiated and stack/block/time stay clean");

            ui.DevSimulateOpenDelay(0.35f);
            entry.Pause();
            bool leavingPending = entry.State == GameplayState.Paused && entry.PausePanel == null && GameInput.BlockCount == 1;
            bool left = await CallReturnToMainAsync();
            ui.DevSimulateOpenDelay(0f);
            await WaitFrames(3);
            Check(leavingPending && left && ui.WindowCount == 0 && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && Time.timeScale == 1f && !ui.AnyPanelNeedsCursor,
                "leaving the scene while a modal open is pending cancels it and CloseSceneUi leaves no windows/holds/cursor request in Main");

            GameplayEntry.DevKeyOverride = (slot, key) => slot == "Pause" ? "Test/MissingPanel" : null;
            var entryMissing = await EnterPracticeAsync();
            if (entryMissing != null)
            {
                using (var logs = new SmokeTest.LogScope())
                {
                    entryMissing.Pause();
                    bool failedVisible = await SmokeTest.WaitFor(() =>
                        entryMissing.Chrome != null && entryMissing.Chrome.IsPauseButtonVisible && !ui.IsOpeningWindow, 5f);
                    await WaitFrames(1);
                    bool stateOk = entryMissing.State == GameplayState.Paused && entryMissing.PausePanel == null
                                   && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                                   && ui.WindowCount == 1;
                    Check(failedVisible && stateOk && logs.Count(LogType.Error, "[Gameplay]") >= 1
                          && logs.Count(LogType.Error, "[UI] Failed to open") >= 1,
                        "PausePanel with a missing key: [UI]/[Gameplay] errors logged, Paused, one fallback input block, no panel, pause button restored");
                    bool escape = await SmokeTest.PressAsync(entryMissing.Chrome.PauseButton);
                    await WaitFrames(1);
                    Check(escape && entryMissing.State == GameplayState.Playing && entryMissing.PausePanel == null
                          && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                          && entryMissing.Chrome.IsPauseButtonVisible,
                        "in the failed PausePanel state the visible pause button dispatches Resume: Playing, fallback block/time released");
                }
                GameplayEntry.DevKeyOverride = null;
                await GameFlow.ReturnToMainAsync();
                await WaitForMainAsync();
            }
            else
            {
                GameplayEntry.DevKeyOverride = null;
                Check(false, "entered TargetPractice with the missing Pause key override");
            }

            GameplayEntry.DevThrowPausePanelOnOpen = true;
            var entryThrow = await EnterPracticeAsync();
            if (entryThrow != null)
            {
                using (var logs = new SmokeTest.LogScope())
                {
                    entryThrow.Pause();
                    bool failedVisible = await SmokeTest.WaitFor(() =>
                        entryThrow.Chrome != null && entryThrow.Chrome.IsPauseButtonVisible && entryThrow.PausePanel == null
                        && !Services.Ui.IsOpeningWindow, 5f);
                    await WaitFrames(1);
                    bool stateOk = entryThrow.State == GameplayState.Paused && entryThrow.PausePanel == null
                                   && Services.Ui.WindowCount == 1 && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1;
                    Check(failedVisible && stateOk && logs.Count(LogType.Error, "[Gameplay]") >= 1
                          && logs.Count(LogType.Error, "OnOpen threw") >= 1,
                        "PausePanel whose OnOpen throws: panel is closed, [UI] OnOpen threw + [Gameplay] error logged, one fallback block, pause button restored");
                    bool escape = await SmokeTest.PressAsync(entryThrow.Chrome.PauseButton);
                    await WaitFrames(1);
                    Check(escape && entryThrow.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                        "pause button escapes the OnOpen-throw failure: Resume to Playing with block/time released");
                }
                await GameFlow.ReturnToMainAsync();
                await WaitForMainAsync();
            }
            else
            {
                Check(false, "entered TargetPractice with PausePanel OnOpen throwing");
            }
            GameplayEntry.DevThrowPausePanelOnOpen = false;

            GameplayEntry.DevKeyOverride = (slot, key) => slot == "Pause" ? "" : null;
            var entryEmpty = await EnterPracticeAsync();
            if (entryEmpty != null)
            {
                using (var logs = new SmokeTest.LogScope())
                {
                    bool threw = false;
                    try
                    {
                        entryEmpty.Pause();
                    }
                    catch (Exception)
                    {
                        threw = true;
                    }
                    await WaitFrames(2);
                    Check(!threw && entryEmpty.State == GameplayState.Paused && entryEmpty.PausePanel == null
                          && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                          && entryEmpty.Chrome != null && entryEmpty.Chrome.IsPauseButtonVisible
                          && logs.Count(LogType.Error, "[Gameplay]") >= 1 && logs.Count(LogType.Error, "[UI] Failed to open") == 0,
                        "empty PausePanel key: ArgumentException is caught (not thrown to caller), [Gameplay] error logged, one fallback block, pause button restored");
                    bool escape = await SmokeTest.PressAsync(entryEmpty.Chrome.PauseButton);
                    await WaitFrames(1);
                    Check(escape && entryEmpty.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                        "pause button escapes the empty-key failure: Playing with holds released");
                }
                GameplayEntry.DevKeyOverride = null;
                await GameFlow.ReturnToMainAsync();
                await WaitForMainAsync();
            }
            else
            {
                GameplayEntry.DevKeyOverride = null;
                Check(false, "entered TargetPractice with the empty Pause key override");
            }

            GameplayEntry.DevKeyOverride = (slot, key) => slot == "Death" ? AssetKeys.UI_PlaceholderPanel : null;
            var entryDeathFail = await EnterPracticeAsync();
            if (entryDeathFail != null)
            {
                using (var logs = new SmokeTest.LogScope())
                {
                    entryDeathFail.EnterDeath("TargetPractice", "death panel failure");
                    bool failedVisible = await SmokeTest.WaitFor(() =>
                        entryDeathFail.Chrome != null && entryDeathFail.Chrome.IsPauseButtonVisible && !Services.Ui.IsOpeningWindow, 5f);
                    await WaitFrames(1);
                    Check(failedVisible && entryDeathFail.State == GameplayState.Dead && entryDeathFail.DeathPanel == null
                          && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                          && Services.Ui.WindowCount == 1 && logs.Count(LogType.Error, "[Gameplay]") >= 1,
                        "DeathPanel with a wrong key fails into the Dead failure exit: [Gameplay] error, one fallback block, no death window, pause button restored");
                    bool escape = await SmokeTest.PressAsync(entryDeathFail.Chrome.PauseButton);
                    await WaitFrames(1);
                    Check(escape && entryDeathFail.State == GameplayState.Playing && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                        "pause button in the failed Dead state dispatches OnRespawnRequested: Playing with block/time released");
                }
                GameplayEntry.DevKeyOverride = null;
                await GameFlow.ReturnToMainAsync();
                await WaitForMainAsync();
            }
            else
            {
                GameplayEntry.DevKeyOverride = null;
                Check(false, "entered TargetPractice with the Death key override");
            }

            var entryQuit = await EnterPracticeAsync();
            if (entryQuit == null)
            {
                Check(false, "entered TargetPractice for the QuitAsync/_quitting guard check");
                return;
            }
            entryQuit.Pause();
            var pending = new UniTaskCompletionSource<bool>();
            SceneFlow.SceneLoader = key => pending.Task;
            try
            {
                var quitTask = entryQuit.QuitAsync();
                entryQuit.Resume();
                bool blockedWhileQuitting = entryQuit.State == GameplayState.Paused && entryQuit.PausePanel != null
                                            && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1;
                bool secondQuit = await entryQuit.QuitAsync();
                pending.TrySetResult(true);
                bool quitOk = await quitTask;
                Check(blockedWhileQuitting && !secondQuit && quitOk && entryQuit.State == GameplayState.Paused && entryQuit.PausePanel != null
                      && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1,
                    "Resume while QuitAsync is in flight is blocked by _quitting (stays Paused with its panel/holds); a second QuitAsync returns false");
            }
            finally
            {
                SceneFlow.SceneLoader = null;
            }
            await GameFlow.ReturnToMainAsync();
            await WaitForMainAsync();
        }

        // ---- 6. CloseSceneUi cleanup on base TargetPractice ----

        async UniTask TargetPracticeCloseSceneCleanup()
        {
            Debug.Log($"{Tag} -- TargetPracticeCloseSceneCleanup");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the CloseSceneUi cleanup check");
                return;
            }
            var ui = Services.Ui;
            entry.Pause();
            bool paused = await SmokeTest.WaitFor(
                () => entry.State == GameplayState.Paused && entry.PausePanel != null && !ui.IsOpeningWindow, 5f);
            Check(paused && entry.State == GameplayState.Paused && entry.PausePanel != null && ui.WindowCount == 2
                  && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1 && Time.timeScale == 0f,
                "before leaving TargetPractice: Paused with PausePanel open, block/time 1, timeScale 0");

            bool main = await CallReturnToMainAsync();
            await WaitFrames(2);
            bool cursorOk = !(Application.isEditor || Application.platform == RuntimePlatform.WindowsPlayer)
                            || (Cursor.lockState == CursorLockMode.None && Cursor.visible);
            Check(main && ui.WindowCount == 0 && ui.OpenPanels.Count == 0
                  && !ui.AnyPanelNeedsCursor && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                  && Time.timeScale == 1f && cursorOk,
                "leaving the scene closes the scene UI (CloseSceneUi): all windows closed, no cursor request, block/time released, timeScale 1, cursor unlocked");
        }

        // ---- 7. State methods after OnExit ----

        async UniTask TargetPracticeLifecycleAfterExit()
        {
            Debug.Log($"{Tag} -- TargetPracticeLifecycleAfterExit");
            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice for the after-exit guard check");
                return;
            }
            bool main = await CallReturnToMainAsync();
            bool exited = entry.HasExited;
            using (var logs = new SmokeTest.LogScope())
            {
                entry.Pause();
                entry.Resume();
                entry.EnterDeath("TargetPractice", "after exit");
                entry.Respawn();
                entry.HandleBackground();
                Check(main && exited && entry.State == GameplayState.Playing && Services.Ui.WindowCount == 0
                      && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0
                      && logs.Count(LogType.Log, "ignored after exit") >= 5
                      && logs.Count(LogType.Error) == 0 && logs.Count(LogType.Warning) == 0,
                    "after OnExit, Pause/Resume/EnterDeath/Respawn/HandleBackground are ignored and log '[Gameplay] ... ignored after exit' without opening windows or holding input/time");
            }
        }

        // ---- 9. Result reward line: Claiming -> +N Gold, delayed reply arrives after leaving, failure event ----

        async UniTask RewardLineSuccessAndLateArrival()
        {
            Debug.Log($"{Tag} -- RewardLineSuccessAndLateArrival");
            await GameFlow.ReturnToLoginAsync();
            var (deleted, deleteMessage) = await DevCommand("delete-account", Account);
            bool loggedIn = await LoginFromLoginPageAsync(Account);
            Check(deleted && loggedIn && PlayerSession.IsActive && Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main,
                $"logged in with the reward test account and entered Main ({deleteMessage})");

            var entry = await EnterPracticeAsync();
            if (entry == null)
            {
                Check(false, "entered TargetPractice logged in for the reward claim");
                return;
            }
            bool hit = await HitAsync(entry);
            entry.EndRoundSoon();
            bool finished = await SmokeTest.WaitFor(() => entry.State == GameplayState.Finished, 2f);
            string rewardText = entry.ResultPanel != null ? entry.ResultPanel.RewardText : "";
            bool claiming = hit && entry.Score == 1 && finished && Time.timeScale == 0f
                            && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                            && entry.RewardRequestId != 0 && entry.ResultPanel != null
                            && rewardText == GameplayEntry.ClaimingRewardText;
            await SmokeTest.WaitUntil(Tag, () => entry.ResultPanel != null && entry.ResultPanel.RewardText != GameplayEntry.ClaimingRewardText, 5f);
            string rewardAfter = entry.ResultPanel != null ? entry.ResultPanel.RewardText : "";
            Check(claiming && rewardAfter == "+10 Gold" && Time.timeScale == 0f,
                $"finishing a logged-in round shows '{GameplayEntry.ClaimingRewardText}' then '+10 Gold' on the result panel " +
                $"while time is stopped ('{rewardAfter}')");
            bool resultBack = await SmokeTest.PressAsync(entry.ResultPanel != null ? entry.ResultPanel.BackButton : null);
            bool main = await WaitForMainAsync();
            Check(resultBack && main && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                "after claiming, the result Back button returns to Main with block/time requests released");

            var late = await EnterPracticeAsync();
            if (late == null)
            {
                Check(false, "re-entered TargetPractice for the late-reward check");
                return;
            }
            bool lateHit = await HitAsync(late);
            long goldBefore = GameplayServices.Growth.Growth.Value != null ? GameplayServices.Growth.Growth.Value.Gold : -1;
            GameServices.Net.DevServerCommand("delay", null, "1500");
            bool lateClaiming = false, handled = false, lateMain = false, lateArrived = false;
            int lateErrors = -1, lateWarnings = -1;
            GameplayResultPanel lateResult = null;
            try
            {
                late.EndRoundSoon();
                bool lateFinished = await SmokeTest.WaitFor(() => late.State == GameplayState.Finished, 2f);
                lateResult = late.ResultPanel;
                lateClaiming = lateHit && lateFinished && late.RewardRequestId != 0 && lateResult != null
                               && lateResult.RewardText == GameplayEntry.ClaimingRewardText && Time.timeScale == 0f;
                using (var logs = new SmokeTest.LogScope())
                {
                    handled = Services.Ui.HandleBack();
                    lateMain = await WaitForMainAsync();
                    lateArrived = await SmokeTest.WaitFor(
                        () => GameplayServices.Growth.Growth.Value != null && GameplayServices.Growth.Growth.Value.Gold == goldBefore + 10, 5f);
                    await WaitFrames(2);
                    lateErrors = logs.Count(LogType.Error) + logs.Count(LogType.Exception) + logs.Count(LogType.Assert);
                    lateWarnings = logs.Count(LogType.Warning);
                }
            }
            finally
            {
                await DevCommand("delay", "0");
            }
            long goldAfter = GameplayServices.Growth.Growth.Value != null ? GameplayServices.Growth.Growth.Value.Gold : -1;
            bool latePanelGone = lateResult == null || lateResult.IsClosed;
            Check(lateClaiming && handled && lateMain && lateArrived && goldBefore >= 0 && latePanelGone
                  && lateErrors == 0 && lateWarnings == 0,
                "leaving before the delayed reward arrives: back returns to Main, the result panel is closed, the late reward still updates the growth gold " +
                $"({goldBefore} -> {goldAfter}), no error/warning logs (errors={lateErrors}, warnings={lateWarnings})");

            var failedRound = await EnterPracticeAsync();
            if (failedRound == null)
            {
                Check(false, "re-entered TargetPractice for the reward failure branch");
                return;
            }
            bool failedHit = await HitAsync(failedRound);
            GameServices.Net.DevServerCommand("delay", null, "1500");
            bool failedClaiming = false, failureShown = false, failedStateOk = false;
            GameplayResultPanel failedResult = null;
            try
            {
                failedRound.EndRoundSoon();
                bool failedFinished = await SmokeTest.WaitFor(() => failedRound.State == GameplayState.Finished, 2f);
                failedResult = failedRound.ResultPanel;
                int failedRequestId = failedRound.RewardRequestId;
                failedClaiming = failedHit && failedFinished && failedRequestId != 0 && failedResult != null
                                 && failedResult.RewardText == GameplayEntry.ClaimingRewardText && Time.timeScale == 0f;
                EventBus.Global.Post(new GrowthRequestFailedEvent(GrowthRequest.ClaimGameplayReward, failedRequestId,
                    GrowthFailureReason.InvalidRequest, "injected failure for the reward line baseline"));
                failureShown = await SmokeTest.WaitFor(
                    () => failedResult != null && failedResult.RewardText == GameplayEntry.RewardFailedText, 3f);
                failedStateOk = failedRound.State == GameplayState.Finished && Time.timeScale == 0f
                                && GameInput.BlockCount == 1 && GameTime.TimeScaleRequestCount == 1
                                && failedResult != null && failedResult.IsClosed == false;
                Check(failedClaiming && failureShown && !string.IsNullOrEmpty(GameplayEntry.RewardFailedText),
                    $"a pending claim switches to the failure line '{GameplayEntry.RewardFailedText}' when GrowthRequestFailedEvent arrives " +
                    $"(text='{(failedResult != null ? failedResult.RewardText : "")}')");
                Check(failedStateOk,
                    "the injected reward failure keeps the round Finished with the result panel shown, time stopped and block/time requests 1");
                bool failedBack = Services.Ui.HandleBack();
                bool failedMain = await WaitForMainAsync();
                Check(failedBack && failedMain && Time.timeScale == 1f && GameInput.BlockCount == 0 && GameTime.TimeScaleRequestCount == 0,
                    "leaving the failed-claim result returns to Main with block/time requests released");
            }
            finally
            {
                await DevCommand("delay", "0");
            }
            await SmokeTest.WaitFor(() => !GameplayServices.Growth.Busy.Value, 5f);

            var (cleanupOk, cleanupMessage) = await DevCommand("delete-account", Account);
            Check(cleanupOk && cleanupMessage != null && cleanupMessage.StartsWith("deleted", StringComparison.Ordinal),
                $"the reward test account is deleted ({cleanupMessage})");
            _cleanedUp = true;
        }

        // ---- helpers ----

        async UniTask<TargetPracticeEntry> EnterPracticeAsync()
        {
            _highScores.EnsureInjected();
            bool ok = await GameFlow.EnterGameplayAsync(PracticeSceneKey);
            var entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
            bool entered = ok && entry != null && await SmokeTest.WaitFor(
                () => Services.Scenes.CurrentSceneKey == PracticeSceneKey && !Services.Scenes.IsLoading
                      && entry.HasEntered && entry.State == GameplayState.Playing && entry.Chrome != null, 30f);
            if (!entered) return null;
            entry.SpawningEnabled = false;
            return entry;
        }

        static string StackNames(UiManager ui)
        {
            var panels = ui.OpenPanels;
            var names = new List<string>(panels.Count);
            for (int i = 0; i < panels.Count; i++) names.Add(panels[i] != null ? panels[i].GetType().Name : "null");
            return string.Join(",", names);
        }

        static async UniTask<bool> HitAsync(TargetPracticeEntry entry)
        {
            int score = entry.Score;
            var target = entry.SpawnTarget(new Vector3(1f, 2f, 0f), Vector3.zero);
            var screen = entry.Camera.WorldToScreenPoint(target.transform.position);
            entry.FireAt(new Vector2(screen.x, screen.y));
            return await SmokeTest.WaitFor(() => entry.Score == score + 1, 3f);
        }

        static UniTask<bool> WaitForMainAsync() => SmokeTest.WaitFor(
            () => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading, 30f);

        static async UniTask<bool> CallReturnToMainAsync()
        {
            await GameFlow.ReturnToMainAsync();
            return await WaitForMainAsync();
        }

        static async UniTask<bool> LoginFromLoginPageAsync(string account)
        {
            var login = Services.Scenes.CurrentEntry as LoginEntry;
            if (login == null || login.Hud == null) return false;
            login.Hud.AccountField.text = account;
            login.Hud.PasswordField.text = Password;
            if (!await SmokeTest.PressAsync(login.Hud.LoginButton)) return false;
            return await SmokeTest.WaitFor(
                () => Services.Scenes.CurrentSceneKey == AssetKeys.Scene_Main && !Services.Scenes.IsLoading && PlayerSession.IsActive, 30f);
        }

        static async UniTask WaitFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.NextFrame();
        }

        static UniTask<(bool Ok, string Message)> DevCommand(string name, params string[] args) =>
            NetTestCommands.DevCommandAsync(Tag, GameServices.Net, name, args);

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
