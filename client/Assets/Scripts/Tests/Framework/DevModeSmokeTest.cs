using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.EventSystems;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 DevMode 组：测开发者模式的开关、开发者面板和对话框、角上连点打开面板、启动失败时的提示。
    /// 不挂在场景里：它会切换全局的开发者模式、弹对话框，自动运行会干扰别的测试。
    /// 用法：从 Boot 启动进入 Play 后执行 new GameObject("DevModeSmokeTest").AddComponent&lt;DevModeSmokeTest&gt;()，
    /// 结果看 Console 里的 [DevModeSmokeTest] 日志。
    /// 预期的额外日志：2 条 "simulated init failure" 异常（两次模拟初始化失败）、1 条 "Test/MissingFirstScene" 异常（进第一个场景失败）、
    /// 1 条 "simulated post-first-scene bookkeeping failure" 的 [Boot] 警告（首场景已进、记账失败），
    /// 以及重复 EventSystem 引起的 2 条警告（Unity 自己的 "There can be only one active Event System." 和我们的 [UI] 警告），其余不应出现。
    /// </summary>
    public class DevModeSmokeTest : MonoBehaviour
    {
        const string Tag = "[DevModeSmokeTest]";

        static readonly string[] ThreeButtons = { "Retry", "Skip", "Skip All" };
        static readonly string[] OkButton = { "OK" };

        async void Start()
        {
            bool initial = DevMode.Enabled;
            var overlay = DevOverlay.Instance;
            try
            {
#if UNITY_EDITOR
                // Editor 窗口失焦时 Play 模式帧循环会停；仅运行时生效，不改项目设置。
                Application.runInBackground = true;
#endif
                if (overlay == null)
                {
                    Debug.LogError("[DevModeSmokeTest] FAIL: DevOverlay missing, start Play from the Boot scene");
                    return;
                }

                DefaultsAndEvents();
                await HooksForwardToDevFeatures(overlay);
                await LogPage(overlay);
                CornerTaps();
                await DialogWhenDisabled();
                await DialogClickAndQueue(overlay);
                await DialogDisabledWhileShowing(overlay);
                await DialogCancelled(overlay);
                await DetailsTruncated(overlay);
                PanelAndBadge(overlay);
                HiddenTapOpensPanel(overlay);
                await PanelGroups(overlay);
                await PanelGroupsScroll(overlay);
                await PanelSettingRow(overlay);
                await PanelDialogWithDevModeOff(overlay);
                EventSystemDuplicates();
                await InitFailureInDevMode(overlay);
                await InitFailureInNormalModeThenEnable(overlay);
                await FirstSceneFailure(overlay);
                await BookkeepingFailure();

                Debug.Log("[DevModeSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[DevModeSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                // SmokeTestRunner 等的是 DONE 或者这个物体被销毁：出了异常也要销毁，不然整套测试停在这里。
                DevMode.Enabled = initial;
                if (overlay != null) overlay.ClosePanel();
                Destroy(gameObject);
            }
        }

        static void DefaultsAndEvents()
        {
            Debug.Log("[DevModeSmokeTest] -- DefaultsAndEvents");
            Check(DevMode.DefaultEnabled == Debug.isDebugBuild, "DefaultEnabled follows Debug.isDebugBuild");
            Check(DevMode.Enabled == DevMode.DefaultEnabled, "starts at the default value (not persisted)");

            int count = 0;
            bool last = false;
            Action<bool> handler = value =>
            {
                count++;
                last = value;
            };
            DevMode.Enabled = true;
            DevMode.Changed += handler;
            try
            {
                DevMode.Enabled = false;
                Check(count == 1 && !last, "turning off raises Changed(false) once");
                DevMode.Enabled = false;
                Check(count == 1, "setting the same value does not raise Changed");
                DevMode.Enabled = true;
                Check(count == 2 && last, "turning on raises Changed(true)");
            }
            finally
            {
                DevMode.Changed -= handler;
            }
        }

        /// <summary>业务代码只认 DevHooks：开发包里它转到开发者模式和开发者界面上。</summary>
        static async UniTask HooksForwardToDevFeatures(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- HooksForwardToDevFeatures");
            int raised = 0;
            bool last = false;
            Action<bool> handler = value =>
            {
                raised++;
                last = value;
            };
            DevMode.Enabled = true;
            DevHooks.EnabledChanged += handler;
            try
            {
                DevMode.Enabled = false;
                Check(!DevHooks.Enabled && raised == 1 && !last, "DevHooks.Enabled and EnabledChanged follow the developer mode (off)");
                DevMode.Enabled = true;
                Check(DevHooks.Enabled && raised == 2 && last, "DevHooks.Enabled and EnabledChanged follow the developer mode (on)");
            }
            finally
            {
                DevHooks.EnabledChanged -= handler;
            }

            var ask = DevHooks.AskAsync("Hook", "asked through DevHooks", ThreeButtons, 1);
            Check(DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle == "Hook" && DevHooks.IsCoveringScreen,
                "DevHooks.AskAsync shows the developer dialog, and IsCoveringScreen follows it");
            overlay.ClickDialogButton(0);
            Check(await ask == 0 && !DevHooks.IsCoveringScreen, "the answer comes back through DevHooks");
        }

        /// <summary>日志页：GameLog 的日志进缓冲区，按级别、标签筛选，面板上的 Log 按钮能打开、关闭。</summary>
        static async UniTask LogPage(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- LogPage");
            string marker = "[DevLogProbe] hello " + Guid.NewGuid().ToString("N");
            GameLog.Info(marker);
            var all = DevLog.Snapshot();
            var newest = all.Count > 0 ? all[all.Count - 1] : default;
            Check(newest.Message == marker && newest.Tag == "DevLogProbe" && newest.Level == DevLog.Level.Info, "GameLog.Info reaches the log page buffer with its tag");
            Check(!DevLog.Snapshot(DevLog.Level.Warning).Exists(e => e.Message == marker), "the Warning+ filter hides Info entries");
            var tagged = DevLog.Snapshot(DevLog.Level.Info, "DevLogProbe");
            Check(tagged.Count == 1 && DevLog.Tags().Contains("DevLogProbe"), "the tag filter shows only that tag, and the tag is listed");

            DevMode.Enabled = true;
            var before = DevLog.Snapshot();
            string latest = before[before.Count - 1].Message;
            overlay.ClickAction(DevOverlay.LogAction);
            await UniTask.Yield();
            string details = overlay.CurrentDialogDetails ?? "";
            Check(DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle.StartsWith("Log:")
                  && details.Split('\n')[0].EndsWith(latest) && details.Contains(marker), "the Log button shows the latest entries first");
            overlay.ClickDialogButton(3);
            await UniTask.Yield();
            Check(!DevOverlay.IsDialogShowing, "Close closes the log page");
        }

        static void CornerTaps()
        {
            Debug.Log("[DevModeSmokeTest] -- CornerTaps");
            // 安全区 1000x500，角落方块边长 = 500 * 0.2 = 100，即 x∈[0,100]、y∈[400,500]。
            var safe = new Rect(0, 0, 1000, 500);
            var corner = new Vector2(50, 450);
            var elsewhere = new Vector2(500, 250);
            var detector = new CornerTapDetector();

            Check(TapTimes(detector, safe, corner, 0f, 0.3f, 0.6f, 0.9f, 1.2f), "5 taps in the corner within 2s trigger");
            Check(!detector.Tap(corner, safe, 1.3f), "the count restarts after a trigger");

            detector.Reset();
            Check(!TapTimes(detector, safe, corner, 0f, 0.3f, 0.6f, 0.9f), "4 taps do not trigger");

            detector.Reset();
            TapTimes(detector, safe, corner, 0f, 0.3f, 0.6f, 0.9f);
            detector.Tap(elsewhere, safe, 1.0f);
            Check(!detector.Tap(corner, safe, 1.1f), "a tap elsewhere resets the count");

            detector.Reset();
            Check(!TapTimes(detector, safe, corner, 0f, 0.6f, 1.2f, 1.8f, 2.4f), "5 taps spread over 2.4s do not trigger");
            Check(detector.Tap(corner, safe, 2.5f), "old taps expire: the 5 taps within the last 2s trigger");

            var offset = new Rect(100, 50, 800, 400); // 角落：x∈[100,180]、y∈[370,450]
            Check(CornerTapDetector.IsInCorner(new Vector2(150, 420), offset), "corner is measured inside the safe area");
            Check(!CornerTapDetector.IsInCorner(new Vector2(50, 440), offset), "outside the safe area is not the corner");
            Check(!CornerTapDetector.IsInCorner(new Vector2(150, 300), offset), "below the corner square is not the corner");
        }

        static async UniTask DialogWhenDisabled()
        {
            Debug.Log("[DevModeSmokeTest] -- DialogWhenDisabled");
            DevMode.Enabled = false;
            var task = DevOverlay.ShowDialogAsync("Hidden", "details", ThreeButtons, 1);
            Check(task.Status == UniTaskStatus.Succeeded && !DevOverlay.IsDialogShowing, "dev mode off: no dialog, completes immediately");
            Check(await task == 1, "dev mode off: returns the fallback index");
            DevMode.Enabled = true;

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var cancelled = DevOverlay.ShowDialogAsync("Cancelled", "", OkButton, 0, cts.Token);
                Check(cancelled.Status == UniTaskStatus.Canceled && !DevOverlay.IsDialogShowing, "an already-cancelled token: no dialog, cancelled task");
            }
        }

        static async UniTask DialogClickAndQueue(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- DialogClickAndQueue");
            var first = DevOverlay.ShowDialogAsync("First", "details 1", ThreeButtons, 1);
            var second = DevOverlay.ShowDialogAsync("Second", "details 2", OkButton, 0);
            Check(DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle == "First" && overlay.PendingDialogCount == 1,
                "the first dialog shows, the second waits in the queue");
            Check(first.Status == UniTaskStatus.Pending, "the caller waits until a button is clicked");

            overlay.ClickDialogButton(2);
            Check(await first == 2, "clicking button 2 returns 2");
            Check(overlay.CurrentDialogTitle == "Second" && overlay.CurrentDialogDetails == "details 2", "the next dialog shows after the first is answered");

            overlay.ClickDialogButton(0);
            Check(await second == 0 && !DevOverlay.IsDialogShowing, "answering the last dialog hides the dialog");
        }

        static async UniTask DialogDisabledWhileShowing(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- DialogDisabledWhileShowing");
            var showing = DevOverlay.ShowDialogAsync("A", "", ThreeButtons, 1);
            var queued = DevOverlay.ShowDialogAsync("B", "", ThreeButtons, 0);
            DevMode.Enabled = false;
            Check(await showing == 1 && await queued == 0, "turning dev mode off answers the showing and queued dialogs with their fallbacks");
            Check(!DevOverlay.IsDialogShowing && overlay.PendingDialogCount == 0, "turning dev mode off hides the dialog");
            DevMode.Enabled = true;
        }

        static async UniTask DialogCancelled(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- DialogCancelled");
            using (var cts = new CancellationTokenSource())
            {
                var cancelled = DevOverlay.ShowDialogAsync("A", "", ThreeButtons, 1, cts.Token);
                var next = DevOverlay.ShowDialogAsync("B", "", OkButton, 0);
                cts.Cancel();

                bool threw = false;
                try { await cancelled; }
                catch (OperationCanceledException) { threw = true; }
                Check(threw, "cancelling the token throws OperationCanceledException to the caller");
                Check(overlay.CurrentDialogTitle == "B", "cancelling closes that dialog and shows the next one");

                overlay.ClickDialogButton(0);
                await next;
            }
        }

        static async UniTask DetailsTruncated(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- DetailsTruncated");
            var task = DevOverlay.ShowDialogAsync("Long", new string('x', 20000), OkButton, 0);
            var shown = overlay.CurrentDialogDetails;
            Check(shown.Length < 13000 && shown.Contains("more characters"), $"very long details are truncated for display ({shown.Length} chars shown)");
            overlay.ClickDialogButton(0);
            await task;
        }

        static void PanelAndBadge(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- PanelAndBadge");
            DevMode.Enabled = true;
            Check(overlay.IsBadgeVisible, "the DEV badge is visible when dev mode is on");

            overlay.ClickBadge();
            Check(overlay.IsPanelOpen && overlay.PanelToggleIsOn, "clicking the badge opens the panel, its toggle shows ON");
            Check(DevOverlay.IsCoveringScreen, "an open panel counts as covering the screen");

            overlay.ClickPanelToggle();
            Check(!DevMode.Enabled && !overlay.IsBadgeVisible, "the panel toggle turns dev mode off and hides the badge");

            DevMode.Enabled = true;
            Check(overlay.PanelToggleIsOn && overlay.IsBadgeVisible, "setting DevMode.Enabled in code updates the toggle and the badge");

            overlay.ClosePanel();
            Check(!overlay.IsPanelOpen && !DevOverlay.IsCoveringScreen, "Close hides the panel");
        }

        static void HiddenTapOpensPanel(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- HiddenTapOpensPanel");
            DevMode.Enabled = false;
            overlay.ClosePanel();

            var safe = Screen.safeArea;
            var corner = new Vector2(safe.xMin + 5, safe.yMax - 5);
            float t0 = Time.unscaledTime + 10f; // 与真实点击的时间错开，免得混进之前的计数
            for (int i = 0; i < CornerTapDetector.RequiredTaps; i++)
                overlay.HandleTap(corner, t0 + i * 0.1f);
            Check(overlay.IsPanelOpen && !DevMode.Enabled, "the hidden gesture opens the panel even with dev mode off, without switching the mode itself");

            overlay.ClickPanelToggle();
            Check(DevMode.Enabled, "turning dev mode on from the panel works");
            overlay.ClosePanel();
        }

        /// <summary>
        /// 面板按用途分组：登记的按钮都有分组和说明（不给说明登记不上）；左边的组按顺序；
        /// 和玩家一样经射线点 Status 组，右边换成那一组（有 Event Bus，按文字排好）；再打开面板回到上次看的组。
        /// </summary>
        static async UniTask PanelGroups(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- PanelGroups");
            var actions = DevOverlay.RegisteredActions;
            var missing = actions.Where(a => string.IsNullOrWhiteSpace(a.Group) || string.IsNullOrWhiteSpace(a.Description)).Select(a => a.Label).ToList();
            Check(actions.Count > 0 && missing.Count == 0,
                $"every registered button has a group and a description ({actions.Count} buttons{(missing.Count > 0 ? "; missing: " + string.Join(", ", missing) : "")})");

            const string probe = "Test: No Description";
            bool threw = false;
            try
            {
                DevOverlay.RegisterAction(DevGroups.Status, probe, " ", () => { });
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Check(threw && DevOverlay.RegisteredActions.Count == actions.Count && !DevOverlay.ActionLabels.Contains(probe),
                "registering a button without a description throws and adds nothing");

            DevMode.Enabled = true;
            overlay.OpenPanel();
            await UniTask.NextFrame();
            var known = KnownGroups.Select(g => g.Name).ToList();
            var order = overlay.GroupNames.Select(g => known.IndexOf(g)).Where(i => i >= 0).ToList();
            bool ordered = order.Zip(order.Skip(1), (a, b) => a < b).All(x => x);
            Check(overlay.GroupNames.Contains(DevGroups.Status.Name) && ordered, $"the groups are listed in their order ({string.Join(", ", overlay.GroupNames)})");

            bool clicked = SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.Status.Name));
            await UniTask.NextFrame();
            var labels = overlay.VisibleActionLabels;
            bool sorted = labels.Zip(labels.Skip(1), (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0).All(x => x);
            Check(clicked && overlay.IsPanelOpen && overlay.SelectedGroup == DevGroups.Status.Name && labels.Contains(DevOverlay.EventBusAction) && sorted,
                $"clicking the Status group (through the EventSystem) lists its buttons, sorted by text ({string.Join(", ", labels)})");

            overlay.ClosePanel();
            overlay.OpenPanel();
            Check(overlay.SelectedGroup == DevGroups.Status.Name, "opening the panel again comes back to the last group");
            overlay.ClosePanel();
        }

        /// <summary>
        /// 分组多到左边一列放不下时能滚动（组以后会多）：临时登记 15 个组（顺序号排在最后），左边的内容比视口高，
        /// 最后一组在视口外面、经射线点不到；和用滚轮一样往下滚到底以后点得到、右边换成它（手机上是拖动，同一个 ScrollRect）。测完去掉这些组。
        /// </summary>
        static async UniTask PanelGroupsScroll(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- PanelGroupsScroll");
            const int extra = 15;
            string last = $"Test Group {extra - 1:00}";
            var labels = new List<string>();
            for (int i = 0; i < extra; i++)
            {
                string label = $"Test: Scroll Group {i:00}";
                DevOverlay.RegisterAction(new DevGroup($"Test Group {i:00}", 100000 + i), label, "A temporary group for the scroll test.", () => { });
                labels.Add(label);
            }
            try
            {
                DevMode.Enabled = true;
                overlay.OpenPanel();
                await UniTask.NextFrame();
                var scroll = overlay.GroupsScroll;
                bool overflows = scroll.content.rect.height > scroll.viewport.rect.height + 1f;
                bool hidden = !SmokeTest.RaycastClick(overlay.GroupButtonRect(last));
                for (int i = 0; i < 30 && scroll.verticalNormalizedPosition > 0.001f; i++)
                {
                    ExecuteEvents.Execute(scroll.gameObject, new PointerEventData(EventSystem.current) { scrollDelta = new Vector2(0f, -10f) }, ExecuteEvents.scrollHandler);
                    await UniTask.NextFrame();
                }
                bool clicked = SmokeTest.RaycastClick(overlay.GroupButtonRect(last));
                await UniTask.NextFrame();
                Check(overflows && hidden && clicked && overlay.SelectedGroup == last,
                    $"with more groups than the left column can show it scrolls: the last group starts out of view ({hidden}), scrolling down brings it in and it can be clicked ({clicked}, selected '{overlay.SelectedGroup}')");
            }
            finally
            {
                foreach (var label in labels) DevOverlay.UnregisterAction(label);
                overlay.ClosePanel();
            }
            overlay.OpenPanel();
            bool removed = !overlay.GroupNames.Contains(last) && overlay.SelectedGroup == DevGroups.TestsAndScenes.Name;
            overlay.ClosePanel();
            Check(removed, "unregistering the temporary buttons removes their groups; the panel falls back to Tests & Scenes");
        }

        static readonly DevGroup[] KnownGroups =
        {
            DevGroups.TestsAndScenes, DevGroups.Status, DevGroups.ScreenAndGraphics, DevGroups.Audio, DevGroups.Input,
            DevGroups.Network, DevGroups.LoginAndSdk, DevGroups.ServerTime, DevGroups.Gameplay, DevGroups.Benchmarks,
        };

        /// <summary>
        /// 轮换行：经射线点 Quality: Render Scale，面板不关、那一行的 Now 变成新的值；点满 5 下（1 / 0.85 / 0.7 / 0.5 / 按档位）回到原来的值。
        /// 不改存档、不转屏。
        /// </summary>
        static async UniTask PanelSettingRow(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- PanelSettingRow");
            const string label = QualityDevActions.RenderScaleAction;
            overlay.OpenPanel();
            await UniTask.NextFrame();
            SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.ScreenAndGraphics.Name));
            await UniTask.NextFrame();
            string original = overlay.NowTextOf(label);
            bool clicked = SmokeTest.RaycastClick(overlay.ActionButtonRect(label));
            string changed = overlay.NowTextOf(label);
            Check(clicked && overlay.IsPanelOpen && changed != null && changed != original && changed == DevOverlay.CurrentValueOf(label),
                $"clicking a setting row (through the EventSystem) keeps the panel open and shows the new value ('{original}' -> '{changed}')");

            for (int i = 1; i < 5; i++)
            {
                await UniTask.NextFrame();
                SmokeTest.RaycastClick(overlay.ActionButtonRect(label));
            }
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(overlay.IsPanelOpen && overlay.NowTextOf(label) == original && DevOverlay.CurrentValueOf(label) == original,
                $"5 clicks go through the 5 render scales and back to '{original}'");
            overlay.ClosePanel();
        }

        /// <summary>
        /// 面板对话框：开发者模式关着时，经射线点 Status 组的 Event Bus 照样弹它的对话框（面板先关）；
        /// 它开着时关掉开发者模式，它还在，排在后面的业务对话框照旧按预设结束。
        /// </summary>
        static async UniTask PanelDialogWithDevModeOff(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- PanelDialogWithDevModeOff");
            DevMode.Enabled = false;
            overlay.OpenPanel();
            await UniTask.NextFrame();
            SmokeTest.RaycastClick(overlay.GroupButtonRect(DevGroups.Status.Name));
            await UniTask.NextFrame();
            bool clicked = SmokeTest.RaycastClick(overlay.ActionButtonRect(DevOverlay.EventBusAction));
            Check(clicked && !overlay.IsPanelOpen && DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle == DevOverlay.EventBusAction,
                "dev mode off: a panel button (clicked through the EventSystem) closes the panel and still shows its dialog");

            DevMode.Enabled = true;
            var queued = DevOverlay.ShowDialogAsync("Queued", "", ThreeButtons, 2);
            bool waiting = queued.Status == UniTaskStatus.Pending && overlay.PendingDialogCount == 1;
            DevMode.Enabled = false;
            bool kept = DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle == DevOverlay.EventBusAction;
            bool fellBack = queued.Status == UniTaskStatus.Succeeded && await queued == 2 && overlay.PendingDialogCount == 0;
            Check(waiting && kept && fellBack, "turning dev mode off keeps the panel's dialog; a business dialog queued behind it ends with its fallback");
            if (DevOverlay.IsDialogShowing) overlay.ClickDialogButton(0);
            DevMode.Enabled = true;
        }

        static void EventSystemDuplicates()
        {
            Debug.Log("[DevModeSmokeTest] -- EventSystemDuplicates (expect Unity's 'only one active Event System' warning + 1 [UI] warning)");
            var all = FindObjectsOfType<EventSystem>(true);
            Check(all.Length == 1 && all[0].gameObject.scene.name == "DontDestroyOnLoad", $"exactly one persistent EventSystem (found {all.Length})");

            var duplicate = new GameObject("DuplicateEventSystem");
            duplicate.AddComponent<EventSystem>();
            duplicate.AddComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            int removed = PersistentEventSystem.RemoveDuplicates();
            Check(removed == 1 && duplicate.GetComponent<EventSystem>() == null && duplicate.GetComponent<BaseInputModule>() == null,
                "an extra EventSystem is removed (components only)");
            Check(duplicate != null, "the extra EventSystem's GameObject is kept");
            Destroy(duplicate);
            // 换成 Input System 的界面输入模块以后：删掉的那个模块会销毁共用的默认动作，常驻的要用自己的一份才不受影响
            Check(PersistentEventSystem.InputModuleReady, "the persistent EventSystem's input module still has its own actions enabled after the extra one is removed");
        }

        static async UniTask InitFailureInDevMode(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- InitFailureInDevMode (expect 1 'simulated init failure' exception)");
            DevMode.Enabled = true;
            await WithServicesCleared(async () =>
            {
                var go = new GameObject("FailingBootstrap");
                var boot = go.AddComponent<FailingBootstrap>();
                await SmokeTest.WaitUntil(Tag, () => boot.State == BootState.Failed, 5f);
                Check(boot.State == BootState.Failed && !Services.IsReady, "init failure: state Failed, Services not published");
                Check(overlay.CurrentDialogTitle == "Initialization failed"
                      && overlay.CurrentDialogDetails.Contains("simulated init failure")
                      && overlay.CurrentDialogDetails.Contains("Platform:"),
                    "dev mode: the failure dialog shows the exception and environment details");

                overlay.ClickDialogButton(0);
                Check(!DevOverlay.IsDialogShowing, "Close hides the failure dialog");

                DevMode.Enabled = false;
                DevMode.Enabled = true;
                Check(overlay.CurrentDialogTitle == "Initialization failed", "turning dev mode off and on shows the failure again");
                overlay.ClickDialogButton(0);

                Destroy(go);
                LoadingScreen.Instance.Hide(); // 失败提示留在 Loading 界面上，测试结束收起来
                await UniTask.Yield();
            });
        }

        static async UniTask InitFailureInNormalModeThenEnable(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- InitFailureInNormalModeThenEnable (expect 1 'simulated init failure' exception)");
            DevMode.Enabled = false;
            await WithServicesCleared(async () =>
            {
                var go = new GameObject("FailingBootstrap");
                var boot = go.AddComponent<FailingBootstrap>();
                await SmokeTest.WaitUntil(Tag, () => boot.State == BootState.Failed, 5f);
                Check(boot.State == BootState.Failed && !DevOverlay.IsDialogShowing && !DevOverlay.IsCoveringScreen,
                    "normal mode: no dialog, nothing covers the one-line failure message");
                Check(LoadingScreen.Instance.Message == Bootstrap.FailedMessage,
                    $"normal mode: the loading screen shows only the one-line message ('{LoadingScreen.Instance.Message}')");

                DevMode.Enabled = true; // 相当于在失败画面上用隐藏操作打开开发者模式
                Check(overlay.CurrentDialogTitle == "Initialization failed", "turning dev mode on after the failure shows the details right away");
                overlay.ClickDialogButton(0);

                Destroy(go);
                LoadingScreen.Instance.Hide();
                await UniTask.Yield();
            });
        }

        /// <summary>
        /// 进第一个场景失败（配置了不存在的 key）：和初始化失败一样，普通模式只显示一行提示，开发者模式弹详情。
        /// Services 已就绪，所以新的 Bootstrap 跳过初始化、直接进第一个场景。
        /// </summary>
        static async UniTask FirstSceneFailure(DevOverlay overlay)
        {
            Debug.Log("[DevModeSmokeTest] -- FirstSceneFailure (expect 1 exception about 'Test/MissingFirstScene')");
            DevMode.Enabled = false;
            string sceneBefore = Services.Scenes.CurrentSceneKey;
            string firstBefore = Bootstrap.FirstSceneKey;

            var go = new GameObject("MissingFirstSceneBootstrap");
            var boot = go.AddComponent<Bootstrap>();
            // Start 在下一帧才跑，这之前把第一个场景换成不存在的 key。
            typeof(Bootstrap).GetField("_firstSceneKey", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(boot, "Test/MissingFirstScene");
#if JUNOFRAMEWORK_OFFLINE
            // 离线包优先读 _offlineFirstSceneKey（3a-3a）；测试用的 Bootstrap 也填上同一个缺失 key，
            // 否则 Bootstrap 会先打一条 "[Offline] _offlineFirstSceneKey is empty" 回退警告（正常启动不告警）。
            typeof(Bootstrap).GetField("_offlineFirstSceneKey", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(boot, "Test/MissingFirstScene");
#endif
            await SmokeTest.WaitUntil(Tag, () => boot.State == BootState.Failed, 5f);

            Check(boot.State == BootState.Failed && !DevOverlay.IsDialogShowing && LoadingScreen.Instance.Message == Bootstrap.FailedMessage,
                $"normal mode: a missing first scene fails the boot with only the one-line message ('{LoadingScreen.Instance.Message}')");
            Check(Services.IsReady && Services.Scenes.CurrentSceneKey == sceneBefore && Bootstrap.FirstSceneKey == firstBefore,
                "the current scene and the recorded first scene are untouched (a failed boot does not overwrite them)");

            DevMode.Enabled = true; // 相当于在失败画面上用隐藏操作打开开发者模式
            Check(overlay.CurrentDialogTitle == Bootstrap.FirstSceneFailedTitle
                  && overlay.CurrentDialogDetails.Contains("First scene: Test/MissingFirstScene")
                  && overlay.CurrentDialogDetails.Contains("was not found"),
                "dev mode: the dialog names the first scene key and shows the exception");
            overlay.ClickDialogButton(0);

            Destroy(go);
            LoadingScreen.Instance.Hide();
            await UniTask.Yield();
        }

        /// <summary>
        /// 首场景成功后的记账失败：覆写 AfterFirstSceneAsync 抛异常。启动要保持 Ready、LastTiming 已写、不弹"进入首场景失败"，
        /// 只打一条 [Boot] 警告。物体保持不激活：只调首场景后的收尾，不跑 Start、不真的切场景。
        /// </summary>
        static async UniTask BookkeepingFailure()
        {
            Debug.Log("[DevModeSmokeTest] -- BookkeepingFailure (expect 1 '[Boot]' warning about 'simulated post-first-scene bookkeeping failure')");
            DevMode.Enabled = false;
            string timingBefore = Bootstrap.LastTiming;

            var go = new GameObject("BookkeepingFailureBootstrap");
            go.SetActive(false);
            var boot = go.AddComponent<BookkeepingFailureBootstrap>();
            try
            {
                using (var log = new SmokeTest.LogScope())
                {
                    bool threw = false;
                    try
                    {
                        await boot.RunBookkeepingAsync();
                    }
                    catch (Exception e)
                    {
                        threw = true;
                        Debug.Log($"[DevModeSmokeTest] the post-first-scene bookkeeping seam threw (old behaviour): {e.GetType().Name}: {e.Message}");
                    }
                    bool ready = boot.State == BootState.Ready;
                    bool timing = !string.IsNullOrEmpty(Bootstrap.LastTiming) && Bootstrap.LastTiming.Contains("first scene") &&
                                  Bootstrap.LastTiming != timingBefore;
                    bool noFailure = boot.Error == null && !DevOverlay.IsDialogShowing &&
                                     LoadingScreen.Instance.Message != Bootstrap.FailedMessage;
                    int warnings = log.Count(LogType.Warning, "[Boot]");
                    bool oneWarning = warnings == 1 &&
                                      log.FirstMatch(LogType.Warning, "recording the verified content failed") != null;
                    Check(!threw && ready && timing && noFailure && oneWarning,
                        $"bookkeeping failure: the seam returned ({!threw}), state Ready ({boot.State}), LastTiming written ('{Bootstrap.LastTiming}'), " +
                        $"no first-scene failure (error '{boot.Error}', dialog {DevOverlay.IsDialogShowing}, message '{LoadingScreen.Instance.Message}'), " +
                        $"exactly one [Boot] warning ({warnings}, found {log.FirstMatch(LogType.Warning, "recording the verified content failed") != null})");
                }
            }
            finally
            {
                Destroy(go);
                SetLastTiming(timingBefore);
            }
            await UniTask.Yield();
        }

        /// <summary>覆写记账钩子抛异常；RunBookkeepingAsync 走真实的收尾路径（Ready、LastTiming、警告）。</summary>
        sealed class BookkeepingFailureBootstrap : Bootstrap
        {
            public async UniTask RunBookkeepingAsync()
            {
                var timing = new StageTimer();
                timing.Mark("first scene");
                await FinishAfterFirstSceneAsync(timing, null, null, null, false);
            }

            protected override UniTask AfterFirstSceneAsync(PatchManifest firstSceneManifest, HotUpdateFlow hotUpdate,
                IAssetManager manager, bool catalogChanged, StageTimer timing) =>
                UniTask.FromException(new InvalidOperationException("simulated post-first-scene bookkeeping failure"));
        }

        static void SetLastTiming(string value) =>
            typeof(Bootstrap).GetField("<LastTiming>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)
                .SetValue(null, value);

        /// <summary>模拟"还没初始化"：临时清空 Services，结束后原样还原。</summary>
        static async UniTask WithServicesCleared(Func<UniTask> body)
        {
            var field = typeof(Services).GetField("_assets", BindingFlags.NonPublic | BindingFlags.Static);
            var saved = field.GetValue(null);
            field.SetValue(null, null);
            try
            {
                await body();
            }
            finally
            {
                field.SetValue(null, saved);
            }
        }

        static bool TapTimes(CornerTapDetector detector, Rect safe, Vector2 position, params float[] times)
        {
            bool fired = false;
            foreach (var t in times) fired = detector.Tap(position, safe, t);
            return fired;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
