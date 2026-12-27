using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Main;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Ui 组：测界面系统的窗口栈、打开中的窗口、返回键、确认框、飘字和换场景时关窗口。
    /// 第 21 项改成界面栈。测的是：UI 相机挂在场景主相机上、场景界面走 UI 相机；
    /// **界面栈**（按打开的先后、每个界面一段排序号、关一个先从上往下关掉它上面的、再打开回到它、多份的界面、同时打开同一个 key）；
    /// **关闭的那一刻生命周期就结束**（Lifetime、绑定、挡住玩法输入）；**正在打开的**（显示顺序按调用的先后、下面的界面被关了就作废、切场景作废、
    /// 过渡挡板挡住窗口栈和下面但挡不住系统栈、等久了出转圈、返回键先给系统栈再取消这一次打开）；返回键（先系统栈、再窗口栈、没有界面时交给场景：
    /// 主场景确认退出，第 5 项补充 2）；确认框（叠两个各自回各自的、三种结果）；提示层（多条叠放、同样的文字只留一条、最多 3 条、屏幕正中、不拦截点击、淡出，
    /// 第 6 项补充 / 补充 2）；NoticeEvent；中文提示（第 8 项）；关闭后资源释放；外部销毁；打不开时的处理（类型不对在副作用之前查、OnOpen 抛异常、层和接口对不上）；
    /// 切场景时关掉窗口栈（系统栈、提示留着）、UI 相机挂到新场景；两根手指同一帧点主界面的两个入口只开一个窗口；单指触控时另一根手指点不开入口。
    /// 不挂在场景里：它会切场景。用法：从 Boot 启动、进了通用主场景后执行 new GameObject("UiSmokeTest").AddComponent&lt;UiSmokeTest&gt;()
    /// （Run Smoke Tests 会自动跑，前一组 LoginSmokeTest 停在主场景）；测试结束时停在通用主场景。
    /// 结果看 Console 里的 [UiSmokeTest] 日志。预期的额外日志：13 条 [UI] 错误（组内原有 10 条 + SlowOpenBranches 3 条；加上 GrowthLogic 的 4 条，全局共 17 条）。
    /// 原有 10 条：不存在的 key 普通模式 / 开发者模式 / SlowOpenLog 各一次、第一次打开类型不对、已经开着时类型不对、OnOpen 抛异常、按窗口打开了提示层的界面、SlowOpenLog 的类型不对和 OnOpen 抛异常、
    /// CreateScopeFailure 的建作用域失败；
    /// SlowOpenBranches 3 条：分支 A 首开类型不对、重开类型不对、_assets 未绑定。
    /// 2 条 [UI] 警告（外部销毁、缺字），以及 Addressables 自己打的 3 条 InvalidKeyException（不存在的 key 那三次）；
    /// SlowOpenLog 另有 11 条、SlowOpenBranches 另有 9 条 [UI] 慢打开警告（假时钟，见这两个方法）。
    /// 两根手指、单指那三项用自己加的触屏设备（照平台的样子发事件，TestTouches），期间输入设置换成"不管焦点都收"、本机真实的指针设备关掉（和输入组一样），测完还原。所有平台 72 项。
    /// </summary>
    public class UiSmokeTest : MonoBehaviour
    {
        const string Tag = "[UiSmokeTest]";

        const string WindowKey = AssetKeys.Test_TestUiWindow;
        const string PopupKey = AssetKeys.Test_TestUiPopup; // 可以开多份的测试界面
        const string PlaceholderKey = AssetKeys.UI_PlaceholderPanel;

        static readonly TextKey EntryGrowth = new TextKey("Main.EntryGrowth");
        static readonly TextKey EntryGrowthB = new TextKey("Main.EntryGrowthB");

        UiManager _ui;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool devMode = DevMode.Enabled;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _ui = UiManager.Instance;
                if (!Services.IsReady || _ui == null || DevOverlay.Instance == null)
                {
                    Debug.LogError("[UiSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                if (Services.Scenes.CurrentSceneKey != AssetKeys.Scene_Main) await GameFlow.ReturnToMainAsync();

                CameraAndCanvases();
                await StackOrder();
                await CloseIsImmediate();
                await PendingOpens();
                await BlockerAndSystemStack();
                await SlowOpenLog();
                await SlowOpenBranches();
                await BackKey();
                await RootBack();
                await Confirm();
                await NoticesStackAndFade();
                await NoticeFromAnyThread();
                await ChineseNotices();
                await ReleaseAndExternalDestroy();
                await Failures();
                await CreateScopeFailure();
                await SceneSwitch();
                await TwoFingers();

                Debug.Log("[UiSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[UiSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                DevMode.Enabled = devMode;
                TestUiPanel.ThrowOnOpen = false;
                TestUiPanel.CloseOnOpen = false;
                TestUiPanel.CloseOnReopen = false;
                TestUiPanel.OnCloseHook = null;
                TestUiPanel.ThrowOnAllowMultiple = false;
                if (_ui != null)
                {
                    _ui.DevSimulateOpenDelay(0f);
                    _ui.CloseSceneUi();
                    _ui.DevCloseSystem();
                }
                Destroy(gameObject);
            }
        }

        void CameraAndCanvases()
        {
            Debug.Log("[UiSmokeTest] -- CameraAndCanvases");
            var sceneCamera = UiManager.FindMainCamera(SceneManager.GetActiveScene());
            // 界面相机的结构按屏幕模式定：竖屏叠加在主相机的栈里，横屏是单独的基础相机；IsAttachedTo 按现在的结构查
            bool attached = _ui.IsAttachedTo(sceneCamera);
            int loadingLayers = (1 << UiManager.UiRenderLayer) | UiManager.LayerBit(UiManager.LoadingStageLayer) | UiManager.LayerBit(UiManager.LoadingUiLayer)
                                | UiManager.LayerBit(UiManager.NoticeRenderLayer);
            Check(attached && _ui.AttachedCamera == sceneCamera && _ui.SceneCamera == sceneCamera && sceneCamera.enabled
                  && _ui.Camera.cullingMask == UiManager.NormalCameraMask && (sceneCamera.cullingMask & loadingLayers) == 0,
                $"the UI camera (UI + notice layers, {(_ui.UsesSeparateCamera ? "a separate base camera" : "an overlay stacked on it")}) follows the scene's main camera, " +
                "which no longer renders the UI / notice / Loading layers");

            var hud = (Services.Scenes.CurrentEntry as MainEntry)?.Hud;
            var canvas = hud != null ? hud.GetComponent<Canvas>() : null;
            Check(canvas != null && canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera == _ui.Camera
                  && canvas.gameObject.layer == UiManager.UiRenderLayer && canvas.sortingOrder <= UiManager.SceneSortingMax,
                "the main scene's HUD is rendered by the UI camera (Screen Space - Camera, UI layer, scene sorting range)");
        }

        /// <summary>界面栈：按打开的先后叠、每个界面一段排序号、关一个先从上往下关掉它上面的、再打开回到它、多份的、同时打开同一个 key。</summary>
        async UniTask StackOrder()
        {
            Debug.Log("[UiSmokeTest] -- StackOrder");
            var window = await _ui.OpenAsync<TestUiPanel>(WindowKey, "w");
            var hudCanvas = (Services.Scenes.CurrentEntry as MainEntry)?.Hud?.GetComponent<Canvas>();
            bool ownCanvas = window != null && window.TryGetComponent<Canvas>(out var canvas) && canvas.overrideSorting && canvas.sortingOrder == window.SortingOrder;
            Check(window != null && window.OpenCount == 1 && Equals(window.LastArgs, "w") && window.transform.parent == _ui.GetLayerRoot(UiLayer.Window)
                  && window.gameObject.layer == UiManager.UiRenderLayer && ownCanvas && window.SortingOrder == UiManager.WindowSorting + 1
                  && hudCanvas != null && window.SortingOrder > hudCanvas.sortingOrder && !window.InSystemStack,
                $"OpenAsync puts a window at the bottom of the window stack with its own canvas (sorting {window?.SortingOrder}, above the scene HUD) and passes the args to OnOpen");

            var q1 = await _ui.OpenAsync<TestUiPanel>(PopupKey, "q1");
            var q2 = await _ui.OpenAsync<TestUiPanel>(PopupKey, "q2");
            var panels = _ui.OpenPanels;
            Check(q1 != null && q2 != null && q1 != q2 && _ui.WindowCount == 3 && _ui.TopWindow == q2 && _ui.BackTarget == q2
                  && window.SortingOrder < q1.SortingOrder && q1.SortingOrder < q2.SortingOrder && q2.SortingOrder - q1.SortingOrder == 10
                  && panels[panels.Count - 1] == q2,
                $"panels stack in open order, one sorting band each ({window?.SortingOrder}, {q1?.SortingOrder}, {q2?.SortingOrder}); a panel that allows several copies opens a new one each time");

            TestUiPanel.ClosedOrder.Clear();
            q1.Close();
            Check(q1.IsClosed && q2.IsClosed && TestUiPanel.ClosedOrder.Count == 2 && TestUiPanel.ClosedOrder[0] == "q2" && TestUiPanel.ClosedOrder[1] == "q1"
                  && !window.IsClosed && _ui.TopWindow == window && _ui.WindowCount == 1,
                $"closing a panel closes the ones above it first, top down ({string.Join(", ", TestUiPanel.ClosedOrder)}); the one below stays");

            var placeholder = await _ui.OpenAsync<PlaceholderPanel>(PlaceholderKey, "Placeholder");
            bool placeholderOnTop = _ui.TopWindow == placeholder;
            var again = await _ui.OpenAsync<TestUiPanel>(WindowKey, "w2");
            Check(placeholderOnTop && placeholder.IsClosed && again == window && window.OpenCount == 1 && window.ReopenCount == 1 && Equals(window.LastArgs, "w2")
                  && _ui.TopWindow == window && _ui.WindowCount == 1,
                "opening a key already in the stack goes back to it: the panels above it close, OnReopen gets the new args, OnOpen is not called again");

            _ui.CloseSceneUi();
            var first = _ui.OpenAsync(WindowKey);
            var second = _ui.OpenAsync(WindowKey);
            var a = await first;
            var b = await second;
            Check(a != null && a == b && CountKey(WindowKey) == 1 && _ui.WindowCount == 1,
                "opening the same key twice at once gives one instance");
            _ui.CloseSceneUi();
            await UniTask.NextFrame();
        }

        /// <summary>关闭的那一刻（同一帧）这一次打开的生命周期就结束（审查 C1）：Lifetime、绑定、挡住玩法输入的申请。</summary>
        async UniTask CloseIsImmediate()
        {
            Debug.Log("[UiSmokeTest] -- CloseIsImmediate");
            int blocksBefore = GameInput.BlockCount;
            var window = await _ui.OpenAsync<TestUiPanel>(WindowKey, "lifetime");
            var value = new ObservableValue<int>(0, "UiSmokeTest.Value");
            int calls = 0;
            value.Bind(_ => calls++, window.Lifetime);
            bool bound = value.BindingCount == 1 && GameInput.BlockCount == blocksBefore + 1;
            window.Close();
            int callsAtClose = calls;
            value.Value = 1;
            Check(bound && window.LifetimeEndedBeforeOnClose && window.Lifetime.IsCancellationRequested && value.BindingCount == 0 && calls == callsAtClose
                  && !window.gameObject.activeSelf && GameInput.BlockCount == blocksBefore,
                "the moment a panel closes (same frame) its Lifetime is cancelled before OnClose: bindings are gone, it is hidden, its gameplay-input block is released");
            await UniTask.NextFrame();
        }

        /// <summary>正在打开的：显示顺序按调用的先后；下面的界面在打开途中被关了就作废；切场景作废。</summary>
        async UniTask PendingOpens()
        {
            Debug.Log("[UiSmokeTest] -- PendingOpens");
            _ui.DevSimulateOpenDelay(0.3f);
            var slowTask = _ui.OpenAsync<TestUiPanel>(PopupKey, "slow");
            _ui.DevSimulateOpenDelay(0f);
            var fast = await _ui.OpenAsync<TestUiPanel>(WindowKey, "fast");
            var slow = await slowTask;
            Check(slow != null && fast != null && _ui.WindowCount == 2 && _ui.TopWindow == fast && slow.SortingOrder < fast.SortingOrder,
                "the stack follows the order of the calls, not of the loads: a slow open called first ends up below a fast one called later");
            _ui.CloseSceneUi();
            await UniTask.NextFrame();

            var below = await _ui.OpenAsync<TestUiPanel>(WindowKey, "below");
            _ui.DevSimulateOpenDelay(0.5f);
            var aboveTask = _ui.OpenAsync(PopupKey, "above");
            _ui.DevSimulateOpenDelay(0f);
            bool blocking = _ui.IsOpeningWindow && _ui.TransitionBlocker.IsBlocking;
            below.Close();
            var above = await aboveTask;
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(blocking && above == null && _ui.WindowCount == 0 && GlobalRef(PopupKey) == 0 && !_ui.IsOpeningWindow && !_ui.TransitionBlocker.IsBlocking,
                "a window opening on top of one that closes while it loads is dropped (null, nothing left open, assets released, the blocker comes down)");

            _ui.DevSimulateOpenDelay(0.5f);
            var droppedTask = _ui.OpenAsync(WindowKey, "dropped");
            _ui.DevSimulateOpenDelay(0f);
            _ui.CloseSceneUi();
            var dropped = await droppedTask;
            Check(dropped == null && _ui.WindowCount == 0 && GlobalRef(WindowKey) == 0, "a window still loading when the scene's UI is closed (scene switch) is dropped");
        }

        /// <summary>
        /// 过渡挡板和系统栈：窗口正在打开时挡板挡住窗口栈和下面，系统栈的确认框在挡板上面照样能点、返回键先给它；
        /// 等久了挡板上出转圈；这时返回键取消这一次打开，挡板撤掉。
        /// </summary>
        async UniTask BlockerAndSystemStack()
        {
            Debug.Log("[UiSmokeTest] -- BlockerAndSystemStack");
            var systemTask = _ui.SystemConfirmAsync("System", "above the blocker");
            var systemPopup = await WaitForPopup(p => p.TitleText == "System");
            // 刚打开的界面这一帧还没画过、射线检测碰不到它（这正是过渡挡板要替新窗口挡一帧的原因）：等它画过一次再看
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            _ui.DevSimulateOpenDelay(1.5f);
            var slowTask = _ui.OpenAsync(WindowKey, "slow");
            _ui.DevSimulateOpenDelay(0f);
            var hit = TopHitAtCenter();
            Check(systemPopup != null && systemPopup.InSystemStack && _ui.IsOpeningWindow && hit != null && hit.transform.IsChildOf(systemPopup.transform)
                  && systemPopup.SortingOrder > UiManager.BlockerSorting,
                $"while a window opens, a system popup stays clickable above the transition blocker (top hit '{(hit != null ? hit.name : "none")}')");

            bool backToSystem = _ui.HandleBack();
            bool declined = !await systemTask;
            hit = TopHitAtCenter();
            bool blockerOnTop = hit != null && hit == _ui.TransitionBlocker.Graphic.gameObject;
            bool spinner = await SmokeTest.WaitFor(() => _ui.TransitionBlocker.IsIndicatorShowing, 2f);
            Check(backToSystem && declined && slowTask.Status == UniTaskStatus.Pending && blockerOnTop && spinner,
                $"the back key goes to the system popup first; then the blocker is the top hit (got '{(hit != null ? hit.name : "none")}') " +
                $"and after {SystemSettings.Current.UiOpeningIndicatorDelaySeconds} s it shows a spinner");

            bool cancelled = _ui.HandleBack();
            var slow = await slowTask;
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            Check(cancelled && slow == null && !_ui.IsOpeningWindow && !_ui.TransitionBlocker.IsBlocking && !_ui.TransitionBlocker.IsIndicatorShowing
                  && _ui.WindowCount == 0 && GlobalRef(WindowKey) == 0,
                "the back key while a window opens cancels that open; the blocker and the spinner go away");
        }

        /// <summary>
        /// 慢打开日志：用假时钟把每次打开的测量耗时推到 1.5 秒（时钟单位是秒），覆盖 plan 第 10 节矩阵的九行、八种结局；
        /// A2：假时钟不动时正常打开不出警告。日志采集只把行存进列表，不在回调里打日志——回显本身也含过滤词，会被同一个回调再次收集
        /// （01 手测因此把 Editor 卡死）；回显在退订之后才打。多调用的行先发起该行所有调用、再把时钟推到 1.5，等待者才量得到 wait。
        /// 每行开始时清窗口栈和系统栈；进入时打开诊断、关掉 DevMode（失败用例不弹开发者框），finally 还原成入口值。
        /// </summary>
        async UniTask SlowOpenLog()
        {
            Debug.Log("[UiSmokeTest] -- SlowOpenLog");
            bool devMode = DevMode.Enabled;
            bool diagnostics = UiManager.DevOpenDiagnostics;
            Func<double> clock = UiManager.DevOpenDiagnosticsClock;
            double fakeNow = 0;
            var lines = new List<string>();
            Application.LogCallback capture = (message, stackTrace, type) =>
            {
                if (type == LogType.Warning && message.StartsWith("[UI] Slow open", StringComparison.Ordinal))
                    lines.Add(message);
            };
            Application.logMessageReceived += capture;
            try
            {
                DevMode.Enabled = false;
                UiManager.DevOpenDiagnostics = true;
                UiManager.DevOpenDiagnosticsClock = () => fakeNow;
                _ui.DevSimulateOpenDelay(0f);
                ResetUi();

                // A2：假时钟不动，正常打开（0 ms）不出慢打开警告
                var normal = await _ui.OpenAsync<TestUiPanel>(WindowKey, "slow-log normal");
                normal?.Close();
                await UniTask.NextFrame();
                Check(lines.Count == 0, $"A2: a normal open (0 ms measured) logs no slow-open warning (got {lines.Count})");

                // 第 1 行：1.5 秒打开 → Opened
                int start = lines.Count;
                ResetUi();
                fakeNow = 0;
                _ui.DevSimulateOpenDelay(0.1f);
                var opening = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 1");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                var opened = await opening;
                opened?.Close();
                await UniTask.NextFrame();
                List<SlowLine> rows1;
                Check(Parsed(lines, start, out rows1) && rows1.Count == 1
                      && SlowShape(FindRow(rows1, "Opened"), WindowKey, "Window", "Opened", waiting: false),
                    $"row 1: a 1.5 s open logs one Opened warning with wait/reopen/instantiate/OnOpen 0 and load > 0 (got {DescribeRows(lines, start)})");

                // 第 2 行：1.5 秒首开 + 第二个调用等它，成功后重开 → Opened + Reopened
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                _ui.DevSimulateOpenDelay(0.1f);
                var firstOpen = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 2 first");
                _ui.DevSimulateOpenDelay(0f);
                var waiter = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 2 waiter");
                fakeNow = 1.5;
                await firstOpen;
                var reopened = await waiter;
                reopened?.Close();
                await UniTask.NextFrame();
                List<SlowLine> rows2;
                Check(Parsed(lines, start, out rows2) && rows2.Count == 2
                      && SlowShape(FindRow(rows2, "Opened"), WindowKey, "Window", "Opened", waiting: false)
                      && SlowShape(FindRow(rows2, "Reopened"), WindowKey, "Window", "Reopened", waiting: true),
                    $"row 2: a slow first open plus a waiter that reopens logs Opened (load only) and Reopened (wait only) (got {DescribeRows(lines, start)})");

                // 第 3 行：1.5 秒 + OnOpen 里自己关掉 → ClosedItself
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                TestUiPanel.CloseOnOpen = true;
                _ui.DevSimulateOpenDelay(0.1f);
                var closing = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 3");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                var closedItself = await closing;
                TestUiPanel.CloseOnOpen = false;
                await UniTask.NextFrame();
                List<SlowLine> rows3;
                Check(closedItself == null && Parsed(lines, start, out rows3) && rows3.Count == 1
                      && SlowShape(FindRow(rows3, "ClosedItself"), WindowKey, "Window", "ClosedItself", waiting: false),
                    $"row 3: a panel that closes itself in OnOpen logs ClosedItself and returns null (got {DescribeRows(lines, start)})");

                // 第 4 行：1.5 秒打开不存在的 key → Failed（另加 1 条 [UI] 错误、1 条 Addressables）
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                _ui.DevSimulateOpenDelay(0.1f);
                var missing = _ui.OpenAsync("Test/MissingPanel");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                var missingPanel = await missing;
                await UniTask.NextFrame();
                List<SlowLine> rows4;
                Check(missingPanel == null && Parsed(lines, start, out rows4) && rows4.Count == 1
                      && SlowShape(FindRow(rows4, "Failed"), "Test/MissingPanel", "Window", "Failed", waiting: false),
                    $"row 4: a missing key logs one Failed warning with the missing key (got {DescribeRows(lines, start)})");

                // 第 5 行：1.5 秒 + OnOpen 抛异常 → Failed（另加 1 条 [UI] 错误）
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                TestUiPanel.ThrowOnOpen = true;
                _ui.DevSimulateOpenDelay(0.1f);
                var throwing = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 5");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                var thrown = await throwing;
                TestUiPanel.ThrowOnOpen = false;
                await UniTask.NextFrame();
                List<SlowLine> rows5;
                Check(thrown == null && Parsed(lines, start, out rows5) && rows5.Count == 1
                      && SlowShape(FindRow(rows5, "Failed"), WindowKey, "Window", "Failed", waiting: false),
                    $"row 5: OnOpen throwing logs one Failed warning and returns null (got {DescribeRows(lines, start)})");

                // 第 6 行：1.5 秒 + 类型不对 → WrongArgs（另加 1 条 [UI] 错误）
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                _ui.DevSimulateOpenDelay(0.1f);
                var wrongType = _ui.OpenAsync<PlaceholderPanel>(WindowKey, "row 6");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                var wrong = await wrongType;
                await UniTask.NextFrame();
                List<SlowLine> rows6;
                Check(wrong == null && Parsed(lines, start, out rows6) && rows6.Count == 1
                      && SlowShape(FindRow(rows6, "WrongArgs"), WindowKey, "Window", "WrongArgs", waiting: false),
                    $"row 6: asking for the wrong type logs one WrongArgs warning and returns null (got {DescribeRows(lines, start)})");

                // 第 7 行：1.5 秒 + 调用方的 ct 在飞行中取消 → Cancelled
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                var cts = new CancellationTokenSource();
                _ui.DevSimulateOpenDelay(0.1f);
                var cancelling = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 7", cts.Token);
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                cts.Cancel();
                bool cancelled = false;
                try
                {
                    await cancelling;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                cts.Dispose();
                await UniTask.NextFrame();
                List<SlowLine> rows7;
                Check(cancelled && Parsed(lines, start, out rows7) && rows7.Count == 1
                      && SlowShape(FindRow(rows7, "Cancelled"), WindowKey, "Window", "Cancelled", waiting: false),
                    $"row 7: a caller cancellation in flight logs one Cancelled warning and throws (got {DescribeRows(lines, start)})");

                // 第 8 行：1.5 秒 + 打开途中关掉下面的界面 → Voided
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                var below = await _ui.OpenAsync<TestUiPanel>(PopupKey, "row 8 below");
                _ui.DevSimulateOpenDelay(0.1f);
                var voiding = _ui.OpenAsync<TestUiPanel>(WindowKey, "row 8");
                _ui.DevSimulateOpenDelay(0f);
                fakeNow = 1.5;
                below?.Close();
                var voided = await voiding;
                await UniTask.NextFrame();
                List<SlowLine> rows8;
                Check(voided == null && Parsed(lines, start, out rows8) && rows8.Count == 1
                      && SlowShape(FindRow(rows8, "Voided"), WindowKey, "Window", "Voided", waiting: false),
                    $"row 8: closing the panel below while it loads logs one Voided warning and returns null (got {DescribeRows(lines, start)})");

                // 第 9 行：1.5 秒首开 + 等待者 + 返回键取消首开（下面界面还开着）→ Voided + Skipped
                start = lines.Count;
                ResetUi();
                fakeNow = 0;
                var below9 = await _ui.OpenAsync<TestUiPanel>(PopupKey, "row 9 below");
                _ui.DevSimulateOpenDelay(0.1f);
                var first9 = _ui.OpenAsync(WindowKey, "row 9 first");
                _ui.DevSimulateOpenDelay(0f);
                var waiter9 = _ui.OpenAsync(WindowKey, "row 9 waiter");
                fakeNow = 1.5;
                bool backHandled = _ui.HandleBack();
                var first9Panel = await first9;
                var skipped = await waiter9;
                bool belowStillOpen = below9 != null && !below9.IsClosed;
                await UniTask.NextFrame();
                List<SlowLine> rows9;
                Check(backHandled && first9Panel == null && skipped == null && belowStillOpen
                      && Parsed(lines, start, out rows9) && rows9.Count == 2
                      && SlowShape(FindRow(rows9, "Voided"), WindowKey, "Window", "Voided", waiting: false)
                      && SlowShape(FindRow(rows9, "Skipped"), WindowKey, "Window", "Skipped", waiting: true),
                    $"row 9: the back key cancelling the first open logs Voided (first) and Skipped (waiter), and the panel below stays open (got {DescribeRows(lines, start)})");

                Check(lines.Count == 11, $"SlowOpenLog covers the whole matrix: 11 slow-open warnings in 9 rows (got {lines.Count})");
            }
            finally
            {
                Application.logMessageReceived -= capture;
                UiManager.DevOpenDiagnosticsClock = clock;
                UiManager.DevOpenDiagnostics = diagnostics;
                DevMode.Enabled = devMode;
                TestUiPanel.CloseOnOpen = false;
                TestUiPanel.ThrowOnOpen = false;
                _ui.DevSimulateOpenDelay(0f);
                ResetUi();
                for (int i = 0; i < lines.Count; i++) Debug.Log($"[UiSmokeTest] slow-open line[{i}] {lines[i]}");
            }
        }

        /// <summary>
        /// 慢打开日志的分支补充：wait→load 的分段、回到已经开着的界面时类型不对（WrongArgs）、
        /// 等待中调用方取消、OnReopen 自关（ClosedItself）、切场景早退（Skipped）、入口 _assets == null（Failed）、入口兜底 catch（Failed）。
        /// 和 SlowOpenLog 一样：采集只把行存进列表、不在回调里打日志，退订后才回显；每行开始时清窗口栈和系统栈。
        /// 时钟按次递增：多调用行先发起全部调用再跳 1.5 s，让等待者的 wait 和首开的 load 都量得到；同步路径（重开、自关、
        /// 切场景早退、入口失败）把每次读数推 0.6 s，总耗时刚好到阈值。诊断开关/时钟/DevMode 和测试替身开关在 finally 还原。
        /// </summary>
        async UniTask SlowOpenBranches()
        {
            Debug.Log("[UiSmokeTest] -- SlowOpenBranches");
            bool devMode = DevMode.Enabled;
            bool diagnostics = UiManager.DevOpenDiagnostics;
            Func<double> clock = UiManager.DevOpenDiagnosticsClock;
            double now = 0;
            double tick = 0;
            double Clock()
            {
                double value = now;
                now += tick;
                return value;
            }
            var lines = new List<string>();
            Application.LogCallback capture = (message, stackTrace, type) =>
            {
                if (type == LogType.Warning && message.StartsWith("[UI] Slow open", StringComparison.Ordinal))
                    lines.Add(message);
            };
            Application.logMessageReceived += capture;
            try
            {
                DevMode.Enabled = false;
                UiManager.DevOpenDiagnostics = true;
                UiManager.DevOpenDiagnosticsClock = Clock;
                _ui.DevSimulateOpenDelay(0f);
                ResetUi();

                // A：首开类型不对（WrongArgs）+ 等待者开成（Opened）。两个调用都发起后再跳 1.5 s；
                //    时钟每读一次前进 1 ms，所以等待者的 wait/load/instantiate/OnOpen 都 > 0，段和与 total 差 1 ms。
                int start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0.001;
                _ui.DevSimulateOpenDelay(0.1f);
                var firstWrong = _ui.OpenAsync<PlaceholderPanel>(WindowKey, "branches wait first");
                _ui.DevSimulateOpenDelay(0f);
                var slowWaiter = _ui.OpenAsync<TestUiPanel>(WindowKey, "branches wait waiter");
                now += 1.5;
                var firstWrongPanel = await firstWrong;
                var slowWaiterPanel = await slowWaiter;
                bool slowWaiterOpened = slowWaiterPanel != null; // 关闭后 Unity 对象 == null，先记下来
                slowWaiterPanel?.Close();
                await UniTask.NextFrame();
                List<SlowLine> rowsA;
                bool parsedA = Parsed(lines, start, out rowsA);
                Check(firstWrongPanel == null && parsedA && rowsA.Count == 2
                      && BranchShape(FindRow(rowsA, "WrongArgs"), WindowKey, "WrongArgs"),
                    $"branches wait→load: the first open (wrong type) logs WrongArgs and returns null (got {DescribeRows(lines, start)})");
                Check(slowWaiterOpened && parsedA
                      && BranchShape(FindRow(rowsA, "Opened"), WindowKey, "Opened")
                      && WaiterSegments(FindRow(rowsA, "Opened")),
                    $"branches wait→load: the waiter logs Opened with wait > 0, load > 0, instantiate > 0, OnOpen > 0 and the five segments within 3 ms of total (got {DescribeRows(lines, start)})");

                // B：已经开着 + 类型不对 → WrongArgs，面板不关、不重开。先正常打开（时钟不动，不出警告）再换类型。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0;
                var kept = await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches reopen kept");
                bool baseQuiet = lines.Count == start;
                int keptOpens = kept != null ? kept.OpenCount : -1;
                int keptReopens = kept != null ? kept.ReopenCount : -1;
                tick = 0.6;
                var wrongReopen = await _ui.OpenAsync<PlaceholderPanel>(WindowKey, "branches reopen wrong");
                tick = 0;
                await UniTask.NextFrame();
                List<SlowLine> rowsB;
                Check(wrongReopen == null && kept != null && baseQuiet && !kept.IsClosed && kept.OpenCount == keptOpens && kept.ReopenCount == keptReopens
                      && _ui.TopWindow == kept && _ui.WindowCount == 1
                      && Parsed(lines, start, out rowsB) && rowsB.Count == 1
                      && BranchShape(rowsB[0], WindowKey, "WrongArgs"),
                    $"branches reopen: the wrong type on an open panel logs WrongArgs and returns null, the panel stays open and is not reopened (got {DescribeRows(lines, start)})");

                // C：等待中调用方取消 → 等待者 Cancelled（不是 Voided/Failed），首开照常开成、清理干净。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0.001;
                var cts = new CancellationTokenSource();
                _ui.DevSimulateOpenDelay(0.1f);
                var cancelFirst = _ui.OpenAsync<TestUiPanel>(WindowKey, "branches cancel first");
                _ui.DevSimulateOpenDelay(0f);
                var cancelWaiter = _ui.OpenAsync<TestUiPanel>(WindowKey, "branches cancel waiter", cts.Token);
                now += 1.5;
                cts.Cancel();
                bool waiterCancelled = false;
                try
                {
                    await cancelWaiter;
                }
                catch (OperationCanceledException)
                {
                    waiterCancelled = true;
                }
                cts.Dispose();
                var cancelFirstPanel = await cancelFirst;
                bool firstStillOpen = cancelFirstPanel != null && !cancelFirstPanel.IsClosed && _ui.WindowCount == 1;
                cancelFirstPanel?.Close();
                await UniTask.NextFrame();
                List<SlowLine> rowsC;
                Check(waiterCancelled && firstStillOpen && Parsed(lines, start, out rowsC) && rowsC.Count == 2
                      && BranchShape(FindRow(rowsC, "Cancelled"), WindowKey, "Cancelled")
                      && BranchShape(FindRow(rowsC, "Opened"), WindowKey, "Opened"),
                    $"branches cancel: cancelling the waiter logs Cancelled (not Voided/Failed), the first open still logs Opened and its panel is cleaned up (got {DescribeRows(lines, start)})");

                // D：OnReopen 里自己关掉 → ClosedItself、返回 null；reopen 段 > 0，段和≈total。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0;
                var reopenBase = await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches self base");
                bool reopenBaseOpened = reopenBase != null; // 关闭后 Unity 对象 == null，先记下来
                TestUiPanel.CloseOnReopen = true;
                tick = 0.6;
                var selfClosed = await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches self reopen");
                tick = 0;
                TestUiPanel.CloseOnReopen = false;
                await UniTask.NextFrame();
                List<SlowLine> rowsD;
                Check(selfClosed == null && reopenBaseOpened && _ui.WindowCount == 0 && !_ui.IsOpen(WindowKey)
                      && Parsed(lines, start, out rowsD) && rowsD.Count == 1
                      && BranchShape(rowsD[0], WindowKey, "ClosedItself")
                      && rowsD[0].Reopen > 0 && SumClose(rowsD[0]),
                    $"branches self reopen: closing the panel in OnReopen logs ClosedItself with reopen > 0 and returns null (got {DescribeRows(lines, start)})");

                // E：切场景关闭界面时，OnClose 里同步再打开一次 → 入口早退 Skipped、返回 null。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0;
                var scenePanel = await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches scene panel");
                bool scenePanelOpened = scenePanel != null; // 切场景后会被销毁，Unity 对象 == null，先记下来
                UniTask<TestUiPanel> sceneOpen = default;
                bool hookRan = false;
                TestUiPanel.OnCloseHook = () =>
                {
                    hookRan = true;
                    sceneOpen = _ui.OpenAsync<TestUiPanel>(WindowKey, "branches scene skipped");
                };
                tick = 0.6;
                _ui.CloseSceneUi();
                TestUiPanel.OnCloseHook = null;
                var sceneSkipped = await sceneOpen;
                await UniTask.NextFrame();
                List<SlowLine> rowsE;
                Check(scenePanelOpened && hookRan && sceneSkipped == null && _ui.WindowCount == 0 && !_ui.IsOpen(WindowKey)
                      && Parsed(lines, start, out rowsE) && rowsE.Count == 1
                      && BranchShape(rowsE[0], WindowKey, "Skipped"),
                    $"branches scene switch: opening from OnClose while CloseSceneUi runs logs Skipped and returns null (got {DescribeRows(lines, start)})");

                // F：入口 _assets == null → Failed（临时解绑再恢复；这条会多 1 条 [UI] 错误）。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0.6;
                var assetsField = typeof(UiManager).GetField("_assets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                object savedAssets = assetsField?.GetValue(_ui);
                bool fieldFound = assetsField != null && savedAssets != null;
                UiPanel noAssetsPanel = null;
                try
                {
                    assetsField?.SetValue(_ui, null);
                    noAssetsPanel = await _ui.OpenAsync(WindowKey, "branches no assets");
                }
                finally
                {
                    assetsField?.SetValue(_ui, savedAssets);
                }
                await UniTask.NextFrame();
                List<SlowLine> rowsF;
                Check(fieldFound && assetsField.GetValue(_ui) == savedAssets && noAssetsPanel == null
                      && Parsed(lines, start, out rowsF) && rowsF.Count == 1
                      && BranchShape(rowsF[0], WindowKey, "Failed"),
                    $"branches no assets: an open before the asset manager is bound logs Failed and the manager is restored (got {DescribeRows(lines, start)})");

                // G：入口代码抛异常（读 AllowMultiple 时抛）→ 入口 catch 记 Failed 后原样抛，已有界面不受影响。
                start = lines.Count;
                ResetUi();
                now = 0;
                tick = 0;
                var catchBase = await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches catch base");
                TestUiPanel.ThrowOnAllowMultiple = true;
                tick = 0.6;
                bool entryThrew = false;
                try
                {
                    await _ui.OpenAsync<TestUiPanel>(WindowKey, "branches catch entry");
                }
                catch (InvalidOperationException)
                {
                    entryThrew = true;
                }
                finally
                {
                    TestUiPanel.ThrowOnAllowMultiple = false;
                }
                tick = 0;
                await UniTask.NextFrame();
                List<SlowLine> rowsG;
                Check(entryThrew && catchBase != null && !catchBase.IsClosed
                      && Parsed(lines, start, out rowsG) && rowsG.Count == 1
                      && BranchShape(rowsG[0], WindowKey, "Failed"),
                    $"branches entry catch: an exception in the entry code logs Failed and is rethrown; the open panel is untouched (got {DescribeRows(lines, start)})");

                Check(lines.Count == 9, $"SlowOpenBranches covers the branch matrix: 9 slow-open warnings in 7 rows (got {lines.Count})");
            }
            finally
            {
                Application.logMessageReceived -= capture;
                UiManager.DevOpenDiagnosticsClock = clock;
                UiManager.DevOpenDiagnostics = diagnostics;
                DevMode.Enabled = devMode;
                TestUiPanel.CloseOnReopen = false;
                TestUiPanel.OnCloseHook = null;
                TestUiPanel.ThrowOnAllowMultiple = false;
                _ui.DevSimulateOpenDelay(0f);
                ResetUi();
                for (int i = 0; i < lines.Count; i++) Debug.Log($"[UiSmokeTest] slow-open branch line[{i}] {lines[i]}");
            }
        }

        void ResetUi()
        {
            _ui.CloseSceneUi();
            _ui.DevCloseSystem();
        }

        sealed class SlowLine
        {
            public string Key { get; set; }
            public string Target { get; set; }
            public string Outcome { get; set; }
            public int Total { get; set; }
            public int Wait { get; set; }
            public int Reopen { get; set; }
            public int Load { get; set; }
            public int Instantiate { get; set; }
            public int OnOpen { get; set; }
        }

        /// <summary>把一条 [UI] Slow open 行拆开（格式见 UiManager.Finish）；拆不开返回 false。</summary>
        static bool TryReadSlow(string line, out SlowLine slow)
        {
            slow = new SlowLine();
            const string prefix = "[UI] Slow open '";
            if (line == null || !line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int at = prefix.Length;
            int end = line.IndexOf("' (", at, StringComparison.Ordinal);
            if (end < 0) return false;
            slow.Key = line.Substring(at, end - at);
            at = end + 3;
            end = line.IndexOf("): ", at, StringComparison.Ordinal);
            if (end < 0) return false;
            slow.Target = line.Substring(at, end - at);
            at = end + 3;
            end = line.IndexOf(" ms; wait ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int total)) return false;
            slow.Total = total;
            at = end + " ms; wait ".Length;
            end = line.IndexOf(", reopen ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int wait)) return false;
            slow.Wait = wait;
            at = end + ", reopen ".Length;
            end = line.IndexOf(", load ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int reopen)) return false;
            slow.Reopen = reopen;
            at = end + ", load ".Length;
            end = line.IndexOf(", instantiate ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int load)) return false;
            slow.Load = load;
            at = end + ", instantiate ".Length;
            end = line.IndexOf(", OnOpen ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int instantiate)) return false;
            slow.Instantiate = instantiate;
            at = end + ", OnOpen ".Length;
            end = line.IndexOf("; outcome ", at, StringComparison.Ordinal);
            if (end < 0 || !TryReadInt(line, at, end, out int onOpen)) return false;
            slow.OnOpen = onOpen;
            at = end + "; outcome ".Length;
            if (!line.EndsWith(".", StringComparison.Ordinal)) return false;
            slow.Outcome = line.Substring(at, line.Length - at - 1);
            return slow.Outcome.Length > 0;
        }

        static bool TryReadInt(string line, int start, int end, out int value) =>
            int.TryParse(line.Substring(start, end - start), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out value);

        static bool Parsed(List<string> lines, int start, out List<SlowLine> rows)
        {
            rows = new List<SlowLine>();
            for (int i = start; i < lines.Count; i++)
            {
                if (!TryReadSlow(lines[i], out var row)) return false;
                rows.Add(row);
            }
            return true;
        }

        static SlowLine FindRow(List<SlowLine> rows, string outcome)
        {
            foreach (var row in rows)
                if (row.Outcome == outcome) return row;
            return null;
        }

        /// <summary>一条慢打开行对不对：key/target/outcome、总耗时 ≥1500 ms、没走的段为 0、五段之和与 total 差 ≤3 ms；
        /// waiting 那条是等待者（wait > 0、load 必须是 0：缓存命中时等待者不加载），其余是首开（wait 0、load > 0）。</summary>
        static bool SlowShape(SlowLine row, string key, string target, string outcome, bool waiting)
        {
            if (row == null || row.Key != key || row.Target != target || row.Outcome != outcome) return false;
            if (row.Total < 1500) return false;
            if (waiting)
            {
                if (row.Wait <= 0 || row.Load != 0) return false;
            }
            else
            {
                if (row.Wait != 0 || row.Load <= 0) return false;
            }
            if (row.Reopen != 0 || row.Instantiate != 0 || row.OnOpen != 0) return false;
            int sum = row.Wait + row.Reopen + row.Load + row.Instantiate + row.OnOpen;
            return Math.Abs(sum - row.Total) <= 3;
        }

        /// <summary>SlowOpenBranches 的一行：key/target/outcome 对、总耗时到阈值。</summary>
        static bool BranchShape(SlowLine row, string key, string outcome) =>
            row != null && row.Key == key && row.Target == "Window" && row.Outcome == outcome && row.Total >= 500;

        /// <summary>等待者那一行：wait/load/instantiate/OnOpen 都 > 0（reopen 在等待后加载的路线里是 0），段和与 total 差 ≤3 ms。</summary>
        static bool WaiterSegments(SlowLine row) =>
            row != null && row.Wait > 0 && row.Load > 0 && row.Instantiate > 0 && row.OnOpen > 0 && SumClose(row);

        /// <summary>五段之和与 total 差 ≤3 ms（各段单独四舍五入）。</summary>
        static bool SumClose(SlowLine row) =>
            row != null && Math.Abs(row.Wait + row.Reopen + row.Load + row.Instantiate + row.OnOpen - row.Total) <= 3;

        static string DescribeRows(List<string> lines, int start)
        {
            if (lines.Count <= start) return "none";
            var parts = new List<string>();
            for (int i = start; i < lines.Count; i++) parts.Add(lines[i]);
            return string.Join(" | ", parts);
        }

        async UniTask BackKey()
        {
            Debug.Log("[UiSmokeTest] -- BackKey");
            TestUiPanel.CloseCount = 0;
            var window = await _ui.OpenAsync<TestUiPanel>(WindowKey);
            var popup = await _ui.OpenAsync<TestUiPanel>(PopupKey);
            _ui.ShowToast("toast during back test", 30f);
            await SmokeTest.WaitUntil(Tag, () => _ui.IsOpen(UiManager.ToastKey), 5f);
            await UniTask.NextFrame();

            bool first = _ui.HandleBack();
            bool popupClosed = popup == null || popup.IsClosed;
            bool second = _ui.HandleBack();
            bool windowClosed = window == null || window.IsClosed;
            // 界面都关了之后的返回键交给场景（主场景 = 确认退出），见 RootBack。
            Check(first && popupClosed && second && windowClosed && TestUiPanel.CloseCount == 2 && _ui.IsOpen(UiManager.ToastKey),
                "the back key closes the top of the window stack, then the next one; toasts are ignored");

            var again = await _ui.OpenAsync<TestUiPanel>(WindowKey);
            LoadingScreen.Instance.Begin();
            bool duringLoading = _ui.HandleBack();
            await LoadingScreen.Instance.EndAsync();
            Check(!duringLoading && again != null && !again.IsClosed, "the back key does nothing while the loading screen is showing");

            var overlay = await _ui.OpenSystemAsync(AssetKeys.UI_ReconnectOverlay);
            bool handled = _ui.HandleBack();
            Check(overlay != null && overlay.InSystemStack && handled && !overlay.IsClosed && again != null && !again.IsClosed && _ui.BackTarget == overlay
                  && overlay.SortingOrder >= UiManager.SystemSorting,
                "the system stack takes the back key first: the reconnect overlay swallows it, the window below stays");
            _ui.DevCloseSystem();
            _ui.CloseSceneUi();
            CloseToast(); // 提示层不随 CloseSceneUi 关
        }

        /// <summary>
        /// 没有界面时返回键交给场景（第 5 项补充 2）：主场景弹"退出游戏？"，再按返回键取消、不退出；点确定调用退出动作（测试里替换成计数）。
        /// WebGL 上网页不能自己关：不弹、不处理。两种平台都是 2 项 PASS。
        /// </summary>
        async UniTask RootBack()
        {
            Debug.Log("[UiSmokeTest] -- RootBack");
            _ui.CloseSceneUi();
            int quits = 0;
            var original = GameFlow.QuitAction;
            GameFlow.QuitAction = () => quits++;
            try
            {
                bool handled = _ui.HandleBack();
                if (GameFlow.CanQuit)
                {
                    var popup = await WaitForPopup();
                    bool asked = handled && popup != null && popup.TitleText == GameFlow.QuitTitle;
                    bool cancelled = _ui.HandleBack() && !_ui.IsOpen(UiManager.ConfirmPopupKey);
                    await UniTask.NextFrame(); // 让确认的结果传回 GameFlow
                    Check(asked && cancelled && quits == 0,
                        "in the main scene with nothing open, the back key asks to quit; back again cancels without quitting");

                    _ui.HandleBack();
                    popup = await WaitForPopup();
                    if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
                    await UniTask.NextFrame();
                    await UniTask.NextFrame();
                    Check(quits == 1 && !_ui.IsOpen(UiManager.ConfirmPopupKey), "confirming quits (the quit action runs once)");
                }
                else
                {
                    await UniTask.NextFrame();
                    Check(!handled && !_ui.IsOpen(UiManager.ConfirmPopupKey),
                        "this platform can't quit (WebGL): the back key does nothing in the main scene");
                    Check(quits == 0, "this platform can't quit (WebGL): nothing quits");
                }
            }
            finally
            {
                GameFlow.QuitAction = original;
                _ui.CloseSceneUi();
            }
        }

        async UniTask Confirm()
        {
            Debug.Log("[UiSmokeTest] -- Confirm");
            var okTask = _ui.ConfirmAsync("Title", "Question?", "Yes", "No");
            var popup = await WaitForPopup();
            bool texts = popup != null && popup.TitleText == "Title" && popup.MessageText == "Question?" && popup.Layer == UiLayer.Window && !popup.InSystemStack;
            if (popup != null) await SmokeTest.PressAsync(popup.OkButton);
            bool ok = await okTask;
            Check(texts && ok && !_ui.IsOpen(UiManager.ConfirmPopupKey), "ConfirmAsync shows the popup on the window stack and returns true on OK; the popup closes");

            var cancelTask = _ui.ConfirmAsync("Title", "Cancel me");
            popup = await WaitForPopup();
            if (popup != null) await SmokeTest.PressAsync(popup.CancelButton);
            bool cancelled = await cancelTask;
            var backTask = _ui.ConfirmAsync("Title", "Back me");
            await WaitForPopup();
            _ui.HandleBack();
            bool backed = await backTask;
            Check(!cancelled && !backed && !_ui.IsOpen(UiManager.ConfirmPopupKey), "Cancel and the back key both return false");

            var firstTask = _ui.ConfirmAsync("First", "stays");
            var first = await WaitForPopup(p => p.TitleText == "First");
            var secondTask = _ui.ConfirmAsync("Second", "answered");
            var second = await WaitForPopup(p => p.TitleText == "Second");
            bool both = first != null && second != null && first != second && !first.IsClosed && second.SortingOrder > first.SortingOrder && _ui.TopWindow == second;
            if (second != null) await SmokeTest.PressAsync(second.OkButton);
            bool secondResult = await secondTask;
            bool firstStill = first != null && !first.IsClosed && firstTask.Status == UniTaskStatus.Pending;
            if (first != null) await SmokeTest.PressAsync(first.CancelButton);
            bool firstResult = await firstTask;
            Check(both && secondResult && firstStill && !firstResult,
                "a second confirm stacks on top of the first (it no longer replaces it); each popup answers for itself");

            var cts = new CancellationTokenSource();
            var cancelledTask = _ui.ConfirmAsync("Title", "cancel token", ct: cts.Token);
            await WaitForPopup();
            cts.Cancel();
            bool threw = false;
            try { await cancelledTask; }
            catch (OperationCanceledException) { threw = true; }
            Check(threw && !_ui.IsOpen(UiManager.ConfirmPopupKey), "cancelling the token closes the popup and throws OperationCanceledException");
            cts.Dispose();

            var below = await _ui.OpenAsync<TestUiPanel>(WindowKey, "below the confirm");
            var declinedTask = _ui.ConfirmResultAsync("Result", "back");
            await WaitForPopup(p => p.TitleText == "Result");
            _ui.HandleBack();
            var declined = await declinedTask;
            var dismissedTask = _ui.ConfirmResultAsync("Result", "closed with the window below");
            await WaitForPopup(p => p.MessageText == "closed with the window below");
            below.Close();
            var dismissed = await dismissedTask;
            Check(declined == UiConfirmResult.Declined && dismissed == UiConfirmResult.Dismissed && !_ui.IsOpen(UiManager.ConfirmPopupKey) && _ui.WindowCount == 0,
                $"ConfirmResultAsync tells the player's answer from a close: back = {declined}, closed with the window below it = {dismissed}");
        }

        /// <summary>
        /// 提示层（第 6 项补充、补充 2）：同一帧的多条都显示、新的在正中旧的往上；同样的文字只留一条、在最新位置；最多 3 条；
        /// 在屏幕正中、不拦截点击；停留后淡出，全部消失后自己关闭。
        /// </summary>
        async UniTask NoticesStackAndFade()
        {
            Debug.Log("[UiSmokeTest] -- NoticesStackAndFade");
            CloseToast();
            await UniTask.NextFrame();

            // 同一帧两条（飘字界面还没打开：原来第二条的参数会丢）。
            _ui.ShowToast("A", 3f);
            _ui.ShowToast("B", 3f);
            var toast = await WaitForToast(t => t.VisibleCount == 2);
            bool stacked = toast != null && SameTexts(toast.VisibleTexts, "B", "A") && toast.Layer == UiLayer.Notice && !toast.HandlesBack
                           && toast.transform.parent == _ui.GetLayerRoot(UiLayer.Notice) && toast.gameObject.layer == UiManager.NoticeRenderLayer;
            bool slidUp = await SmokeTest.WaitFor(() => toast != null && AtSlot(toast, "A", 1) && AtSlot(toast, "B", 0), 2f);
            Check(stacked && slidUp, "two notices in the same frame both show on the notice layer: the newest in the middle, the older one slot above");

            // A 又来（中间隔着 B）：只留一条 A、放到正中，B 往上一格。再连着来一条 A：原地重新计时，不加。
            // 飘字界面开着时 ShowToast 是同步生效的（OnReopen），调用后马上检查，不隔帧（不受偶发的卡顿影响）。
            _ui.ShowToast("A", 3f);
            string afterA = Describe(toast);
            bool newestPlace = toast != null && SameTexts(toast.VisibleTexts, "A", "B");
            bool moved = await SmokeTest.WaitFor(() => toast != null && AtSlot(toast, "A", 0) && AtSlot(toast, "B", 1), 2f);
            string afterMove = Describe(toast);
            await SmokeTest.WaitUntil(Tag, () => toast == null || toast.Remaining < 2.7f, 2f);
            _ui.ShowToast("A", 3f);
            bool refreshed = toast != null && SameTexts(toast.VisibleTexts, "A", "B") && toast.Remaining > 2.99f && AtSlot(toast, "A", 0);
            Check(newestPlace && moved && refreshed,
                "the same text keeps one copy in the newest place: A, B, A shows A in the middle and B above; A again right away just restarts its time"
                + (newestPlace && moved && refreshed ? "" : $" [newest {newestPlace} ({afterA}), moved {moved} ({afterMove}), refreshed {refreshed} ({Describe(toast)})]"));

            // 最多 3 条：再来 C、D，最旧的 B 被挤掉。
            _ui.ShowToast("C", 3f);
            _ui.ShowToast("D", 3f);
            bool capped = toast != null && SameTexts(toast.VisibleTexts, "D", "C", "A") && toast.VisibleCount == toast.MaxVisible;
            Check(capped, $"at most {(toast != null ? toast.MaxVisible : 0)} notices: a 4th pushes the oldest out (D, C, A shown; B dropped)");
            CloseToast();
            await UniTask.NextFrame();

            // 第 6 项补充：屏幕正中、不拦截点击（视觉上可以盖住界面，下面照常能点）、最后淡出。
            _ui.ShowToast("fade", 1.6f);
            toast = await WaitForToast(t => t.VisibleCount == 1);
            if (toast == null)
            {
                Check(false, "the toast opened again");
                return;
            }
            await UniTask.NextFrame();
            var box = toast.Box;
            Vector2 center = RectTransformUtility.WorldToScreenPoint(_ui.Camera, box.TransformPoint(box.rect.center));
            bool centered = Mathf.Abs(center.x - Screen.width * 0.5f) < 2f && Mathf.Abs(center.y - Screen.height * 0.5f) < 2f;
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = center }, hits);
            bool passThrough = hits.TrueForAll(h => !h.gameObject.transform.IsChildOf(toast.transform));
            Check(centered && passThrough,
                $"a toast shows in the middle of the screen ({center} of {Screen.width}x{Screen.height}) and never takes clicks: a pointer at its center hits none of it");

            // 每帧在所有 Update 之后采样（PostLateUpdate：透明度和剩余时间是同一帧算的），一直采到消失；不受偶发卡顿影响。
            int holdSamples = 0, fadeSamples = 0;
            bool holdOk = true, fadeOk = true;
            string firstBad = null;
            float deadline = Time.realtimeSinceStartup + 4f;
            while (Time.realtimeSinceStartup < deadline)
            {
                await UniTask.Yield(PlayerLoopTiming.PostLateUpdate);
                if (toast == null || !_ui.IsOpen(UiManager.ToastKey) || toast.VisibleCount == 0) break;
                float remaining = toast.Remaining, alpha = toast.Alpha;
                if (remaining > toast.FadeOutSeconds + 0.05f && remaining < 1.6f - toast.FadeInSeconds - 0.05f)
                {
                    holdSamples++;
                    if (alpha != 1f && holdOk) firstBad = $"hold: {Describe(toast)}";
                    holdOk &= alpha == 1f;
                }
                else if (remaining > 0.05f && remaining < toast.FadeOutSeconds - 0.05f)
                {
                    fadeSamples++;
                    if (!(alpha > 0f && alpha < 1f) && fadeOk) firstBad = $"fade: {Describe(toast)}";
                    fadeOk &= alpha > 0f && alpha < 1f;
                }
            }
            bool closed = await SmokeTest.WaitFor(() => !_ui.IsOpen(UiManager.ToastKey), 3f);
            bool ok = holdSamples > 0 && holdOk && fadeSamples > 0 && fadeOk && closed;
            Check(ok, $"it stays fully visible, fades out at the end (real time) and then closes ({holdSamples} hold / {fadeSamples} fade frames)"
                      + (ok ? "" : $" [first bad sample {firstBad ?? "none"}; closed {closed}]"));
        }

        /// <summary>NoticeEvent（第 6 项补充 2）：任何线程 Post 一条提示，全局提示处理显示它。WebGL 没有线程，从主线程发（同样 1 项）。</summary>
        async UniTask NoticeFromAnyThread()
        {
            Debug.Log("[UiSmokeTest] -- NoticeFromAnyThread");
            CloseToast();
            await UniTask.NextFrame();
#if UNITY_WEBGL && !UNITY_EDITOR
            const string text = "notice posted on the main thread";
            EventBus.Global.Post(new NoticeEvent(text, 2f));
#else
            const string text = "notice posted from a worker thread";
            await UniTask.RunOnThreadPool(() => EventBus.Global.Post(new NoticeEvent(text, 2f)));
#endif
            var toast = await WaitForToast(t => t.VisibleTexts.Contains(text));
            Check(toast != null && NoticeCenter.LastText == text, $"NoticeEvent posted ({text}) is shown by the global notice handler");
            CloseToast();
            await UniTask.NextFrame();
        }

        /// <summary>
        /// 中文提示：飘字是 TextMeshPro + 样式 Notice；中文补充字体进主场景前已经挂上，服务器下发的任意中文每个字都找得到字形；
        /// 摘掉补充字体时中文找不到字形（显示成空白），重新挂上后正在显示的同一条提示自动补上；两个字体里都没有的字打缺字警告（第 3 步）。
        /// </summary>
        async UniTask ChineseNotices()
        {
            Debug.Log("[UiSmokeTest] -- ChineseNotices");
            CloseToast();
            await UniTask.NextFrame();

            var cjk = UiFonts.CjkFont;
            Check(UiFonts.IsCjkReady && cjk != null && TMPro.TMP_Settings.fallbackFontAssets.Contains(cjk),
                $"the CJK fallback font is attached before the main scene ({(cjk != null ? cjk.name : "none")})");

            const string text = "服务器公告：今晚维护";
            NoticeCenter.Show(text, 5f);
            var toast = await WaitForToast(t => t.VisibleTexts.Contains(text));
            var label = LabelOf(toast, text);
            var style = label != null ? label.GetComponent<Game.UI.Controls.UiTextStyle>() : null;
            Check(label != null && style != null && style.Style == "Notice" && label.font == style.Sheet.Font
                  && label.fontSharedMaterial == style.Sheet.Find("Notice").Material,
                "the notice text is TextMeshPro with the Notice style (main font, the style's outline material)");
            Check(AllGlyphsFound(label, text, out string detail), $"a Chinese notice from the server finds a glyph for every character ({detail})");

            // 摘掉补充字体：新出现的中文找不到字形；重新挂上后，正在显示的这一条自动补上（UiFonts.RefreshTexts）。
            UiFonts.Unregister();
            const string later = "补充字体挂上之前";
            NoticeCenter.Show(later, 5f);
            toast = await WaitForToast(t => t.VisibleTexts.Contains(later));
            var laterLabel = LabelOf(toast, later);
            bool blankBefore = laterLabel != null && !AllGlyphsFound(laterLabel, later, out _);
            await UiFonts.EnsureCjkAsync();
            await UniTask.NextFrame();
            await UniTask.Yield(PlayerLoopTiming.PostLateUpdate);
            bool filledAfter = laterLabel != null && AllGlyphsFound(laterLabel, later, out _, reparse: false); // 不自己重建：验证的是 RefreshTexts
            Check(blankBefore && filledAfter && UiFonts.IsCjkReady,
                "without the CJK font the Chinese text has no glyphs; attaching it refreshes the text already on screen");
            CloseToast();
            await UniTask.NextFrame();

            // 缺字警告（第 8 项第 3 步，Editor 和开发包里）：GB2312 以外的字（龘 U+9F98）两个字体里都没有，显示成空白，打一条 [UI] Missing glyph 警告；
            // 同一条里的常用字不报。到这里为止整个冒烟测试只应该报这一个字（报多了说明别处有误报或真的缺字）。
            const string rare = "罕见字：龘";
            NoticeCenter.Show(rare, 5f);
            toast = await WaitForToast(t => t.VisibleTexts.Contains(rare));
            var rareLabel = LabelOf(toast, rare);
            if (rareLabel != null) rareLabel.ForceMeshUpdate(true);
            var reported = UiFonts.MissingGlyphsReported;
            Check(rareLabel != null && reported.Count == 1 && System.Linq.Enumerable.Contains(reported, 0x9F98),
                $"a character outside both fonts logs one missing-glyph warning, the common ones in the same notice don't (reported {reported.Count})");
            CloseToast();
            await UniTask.NextFrame();
        }

        static TMPro.TMP_Text LabelOf(Toast toast, string text)
        {
            var box = toast != null ? toast.BoxOf(text) : null;
            return box != null ? box.GetComponentInChildren<TMPro.TMP_Text>(true) : null;
        }

        /// <summary>文字里每个字都用到了它自己的字形（没有被换成缺字符号，也没有找不到）。reparse：先强制重建网格再看。</summary>
        static bool AllGlyphsFound(TMPro.TMP_Text label, string text, out string detail, bool reparse = true)
        {
            detail = "no text";
            if (label == null) return false;
            if (reparse) label.ForceMeshUpdate(true);
            var info = label.textInfo;
            if (info.characterCount != text.Length)
            {
                detail = $"{info.characterCount} characters for {text.Length}";
                return false;
            }
            var fonts = new HashSet<string>();
            for (int i = 0; i < info.characterCount; i++)
            {
                var element = info.characterInfo[i].textElement;
                if (element == null || element.unicode != text[i])
                {
                    detail = $"'{text[i]}' has no glyph";
                    return false;
                }
                if (info.characterInfo[i].fontAsset != null) fonts.Add(info.characterInfo[i].fontAsset.name);
            }
            detail = "fonts: " + string.Join(", ", fonts);
            return true;
        }

        async UniTask ReleaseAndExternalDestroy()
        {
            Debug.Log("[UiSmokeTest] -- ReleaseAndExternalDestroy (expect 1 [UI] warning)");
            _ui.CloseSceneUi();
            await UniTask.NextFrame();
            var window = await _ui.OpenAsync(WindowKey);
            int held = GlobalRef(WindowKey);
            window.Close();
            await UniTask.NextFrame();
            Check(held == 1 && GlobalRef(WindowKey) == 0 && window == null, "closing a panel destroys it and releases its assets");

            var destroyed = await _ui.OpenAsync(WindowKey);
            Destroy(destroyed.gameObject);
            await UniTask.NextFrame();
            Check(!_ui.IsOpen(WindowKey) && GlobalRef(WindowKey) == 0 && _ui.WindowCount == 0,
                "a panel destroyed from outside is forgotten (taken out of the stack, a [UI] warning) and its assets are released");
        }

        async UniTask Failures()
        {
            Debug.Log("[UiSmokeTest] -- Failures (expect 6 [UI] errors)");
            DevMode.Enabled = false;
            bool sawDialog = false;
            var task = _ui.OpenAsync("Test/MissingPanel");
            while (task.Status == UniTaskStatus.Pending)
            {
                sawDialog |= DevOverlay.IsDialogShowing;
                await UniTask.Yield();
            }
            var missing = await task;
            Check(missing == null && !sawDialog && _ui.WindowCount == 0, "normal mode: a missing key returns null and only logs an error");

            DevMode.Enabled = true;
            var devTask = _ui.OpenAsync("Test/MissingPanel");
            var overlay = DevOverlay.Instance;
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 5f);
            bool dialog = DevOverlay.IsDialogShowing && overlay.CurrentDialogTitle.StartsWith("UI open failed");
            if (DevOverlay.IsDialogShowing) overlay.ClickDialogButton(0);
            Check(await devTask == null && dialog, "developer mode: the failure also shows a dialog with the details");
            DevMode.Enabled = false;

            // 类型不对在有副作用之前查（审查 B1）：第一次打开时不实例化；已经开着时不调 OnReopen、不关它上面的。
            var wrongType = await _ui.OpenAsync<ConfirmPopup>(WindowKey);
            bool noInstance = FindObjectsOfType<TestUiPanel>(true).Length == 0;
            await UniTask.NextFrame();
            Check(wrongType == null && noInstance && !_ui.IsOpen(WindowKey) && GlobalRef(WindowKey) == 0,
                "opening a key whose panel is not the requested type returns null without creating it, and releases the asset");

            var kept = await _ui.OpenAsync<TestUiPanel>(WindowKey, "kept");
            var above = await _ui.OpenAsync<TestUiPanel>(PopupKey, "above");
            int reopens = kept.ReopenCount;
            var wrongReopen = await _ui.OpenAsync<ConfirmPopup>(WindowKey);
            Check(wrongReopen == null && !kept.IsClosed && kept.ReopenCount == reopens && !above.IsClosed && _ui.TopWindow == above,
                "opening an open panel's key as the wrong type fails before any side effect: OnReopen is not called, the panel above it stays");
            _ui.CloseSceneUi();

            TestUiPanel.ThrowOnOpen = true;
            var thrown = await _ui.OpenAsync(WindowKey, "throws");
            TestUiPanel.ThrowOnOpen = false;
            await UniTask.NextFrame();
            Check(thrown == null && !_ui.IsOpen(WindowKey) && GlobalRef(WindowKey) == 0 && _ui.WindowCount == 0,
                "a panel whose OnOpen throws counts as not opened: it is closed, null comes back, its assets are released");

            CloseToast();
            var wrongLayer = await _ui.OpenAsync(UiManager.ToastKey, new Toast.Options("not a window", 1f));
            Check(wrongLayer == null && !_ui.IsOpen(UiManager.ToastKey) && _ui.WindowCount == 0,
                "opening a notice-layer panel with OpenAsync (the window stack) fails: null, nothing opened");
        }

        /// <summary>
        /// 建作用域失败：这一次打开返回 null、打一条 [UI] 错误、不留登记（_pending / _opening / 令牌）；
        /// 同 key 的下一次打开有界完成（3 秒）并正常打开——旧实现把作用域建在 try 之外，这一次打开永远不完成，下一次会一直等它。
        /// 用测试替身包住真实资源管理器，让它下一次 CreateScope 抛异常；finally 还原资源管理器，并清掉旧实现失败时可能留下的登记（测试卫生，新实现本来就没有）。
        /// 不只数登记条数，还直接查令牌和作用域——重开成功后它的令牌已释放、作用域还活着，关掉窗口后作用域释放；
        /// 加载中途被调用方取消时，令牌已取消并释放、作用域已释放。旧实现第一次失败留下的令牌是未释放的（DescribeLeftoverOpens 报出来）。
        /// </summary>
        async UniTask CreateScopeFailure()
        {
            Debug.Log("[UiSmokeTest] -- CreateScopeFailure (expect 1 [UI] error)");
            _ui.CloseSceneUi();
            await UniTask.NextFrame();
            var assetsField = typeof(UiManager).GetField("_assets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            object savedAssets = assetsField?.GetValue(_ui);
            var flaky = savedAssets != null ? new FlakyAssetManager((JunoFramework.Core.Assets.IAssetManager)savedAssets) : null;
            TestUiPanel first = null, second = null;
            bool firstThrew = false, retryThrew = false, retryBounded = false, retryOpened = false;
            string leftover = "not checked";
            CancellationTokenSource retryToken = null, cancelToken = null;
            JunoFramework.Core.Assets.AssetScope retryScope = null, cancelScope = null;
            CancellationTokenSource cancelSource = null;
            bool retryTokenDisposed = false, retryScopeAlive = false, retryScopeReleased = false;
            bool cancelThrew = false, cancelTokenCancelled = false, cancelTokenDisposed = false, cancelScopeDisposed = false;
            try
            {
                if (flaky == null)
                {
                    leftover = "the UI has no asset manager to wrap";
                }
                else
                {
                    flaky.CreateScopeFailures = 1;
                    // 第一次 LoadStarted 是建作用域失败之后的重开；第二次是加载中途取消那一次。这时打开已登记，抓令牌和作用域。
                    flaky.LoadStarted = key =>
                    {
                        if (key != WindowKey) return;
                        if (retryToken == null)
                        {
                            retryToken = PendingToken();
                            retryScope = flaky.LastScope;
                        }
                        else if (cancelToken == null)
                        {
                            cancelToken = PendingToken();
                            cancelScope = flaky.LastScope;
                            cancelSource?.Cancel();
                        }
                    };
                    assetsField.SetValue(_ui, flaky);
                    try
                    {
                        first = await _ui.OpenAsync<TestUiPanel>(WindowKey, "scope create failure");
                    }
                    catch (Exception e)
                    {
                        firstThrew = true;
                        Debug.Log($"[UiSmokeTest] a failed CreateScope escaped as an exception (the fix returns null): {e.GetType().Name}: {e.Message}");
                    }
                    leftover = DescribeLeftoverOpens();
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                    {
                        try
                        {
                            second = await _ui.OpenAsync<TestUiPanel>(WindowKey, "scope create retry", cts.Token);
                            retryBounded = !cts.IsCancellationRequested;
                        }
                        catch (Exception e)
                        {
                            retryThrew = true;
                            Debug.Log($"[UiSmokeTest] the open after a failed CreateScope did not finish within 3 s (a leftover registration): " +
                                      $"{e.GetType().Name}: {e.Message}");
                        }
                    }
                    retryOpened = second != null && second.OpenCount == 1;
                    retryTokenDisposed = IsTokenDisposed(retryToken);
                    retryScopeAlive = retryScope != null && !retryScope.IsDisposed;
                    second?.Close();
                    await UniTask.NextFrame();
                    retryScopeReleased = retryScope != null && retryScope.IsDisposed;

                    // 加载已经开始、打开已登记之后取消调用方令牌：这一次打开按取消收尾，作用域和令牌都要释放，且不算 [UI] 错误。
                    // 只在重开真的成功时做：旧实现第一次失败就留下登记、重开会一直等，后面的场景没有意义（前面的断言已经红）。
                    if (retryToken != null && retryOpened)
                    {
                        flaky.DelayFrames = 100;
                        using (var caller = new CancellationTokenSource())
                        {
                            cancelSource = caller;
                            // 看门狗用主线程的 PlayerLoop 计时：超时后也在主线程取消，避免计时器线程恢复 UniTask 续体（Unity API 不是线程安全的）。
                            var openTask = _ui.OpenAsync<TestUiPanel>(WindowKey, "cancel while loading", caller.Token).Preserve();
                            try
                            {
                                var (finished, _) = await UniTask.WhenAny(openTask, UniTask.Delay(TimeSpan.FromSeconds(3), DelayType.Realtime));
                                if (!finished) caller.Cancel();
                                await openTask;
                            }
                            catch (OperationCanceledException)
                            {
                                cancelThrew = true;
                            }
                            finally
                            {
                                cancelSource = null;
                            }
                        }
                        flaky.DelayFrames = 0;
                        cancelTokenCancelled = cancelToken != null && cancelToken.IsCancellationRequested;
                        cancelTokenDisposed = IsTokenDisposed(cancelToken);
                        cancelScopeDisposed = cancelScope != null && cancelScope.IsDisposed;
                    }
                }
            }
            finally
            {
                if (assetsField != null && savedAssets != null) assetsField.SetValue(_ui, savedAssets);
                ClearLeftoverOpens();
                flaky?.ResetSimulation();
                _ui.CloseSceneUi();
            }

            Check(flaky != null && !firstThrew && first == null && leftover == "none" && !retryThrew && retryBounded && retryOpened
                  && retryToken != null && retryTokenDisposed && !retryToken.IsCancellationRequested && retryScopeAlive && retryScopeReleased
                  && cancelThrew && cancelTokenCancelled && cancelTokenDisposed && cancelScopeDisposed
                  && DescribeLeftoverOpens() == "none",
                $"a failed CreateScope returns null and leaves no open registered ({leftover}); the next open of the same key finishes within 3 s and opens " +
                $"(first threw: {firstThrew}, retry threw: {retryThrew}, retry opened: {retryOpened}); " +
                $"retry token disposed: {retryTokenDisposed}, retry scope alive while open: {retryScopeAlive}, released after close: {retryScopeReleased}; " +
                $"cancel while loading: cancelled: {cancelThrew}, token cancelled: {cancelTokenCancelled}, token disposed: {cancelTokenDisposed}, " +
                $"scope disposed: {cancelScopeDisposed}");
        }

        /// <summary>正在登记的那一次打开的令牌（按 key 找；这时打开已进 _pending）。</summary>
        CancellationTokenSource PendingToken()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (typeof(UiManager).GetField("_pending", flags)?.GetValue(_ui) is System.Collections.IList pending)
                foreach (var opening in pending)
                {
                    string key = opening?.GetType().GetField("Key")?.GetValue(opening) as string;
                    if (key == WindowKey) return OpeningToken(opening);
                }
            return null;
        }

        static CancellationTokenSource OpeningToken(object opening) =>
            opening?.GetType().GetField("Cts")?.GetValue(opening) as CancellationTokenSource;

        /// <summary>已释放的令牌：Dispose 之后读 Token 会抛 ObjectDisposedException。</summary>
        static bool IsTokenDisposed(CancellationTokenSource cts)
        {
            if (cts == null) return false;
            try
            {
                _ = cts.Token;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        /// <summary>还有多少次打开登记着：_pending 条数、_opening 里各层的条数、其中令牌还没释放的条数（新实现失败后应该都是 0）。</summary>
        string DescribeLeftoverOpens()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            int pending = (typeof(UiManager).GetField("_pending", flags)?.GetValue(_ui) as System.Collections.IList)?.Count ?? 0;
            int registered = 0;
            int undisposed = 0;
            if (typeof(UiManager).GetField("_pending", flags)?.GetValue(_ui) is System.Collections.IList list)
                foreach (var opening in list)
                    if (!IsTokenDisposed(OpeningToken(opening))) undisposed++;
            if (typeof(UiManager).GetField("_opening", flags)?.GetValue(_ui) is Array maps)
                foreach (var map in maps)
                    if (map is System.Collections.IDictionary dictionary)
                        foreach (System.Collections.DictionaryEntry entry in dictionary)
                        {
                            registered++;
                            if (!IsTokenDisposed(OpeningToken(entry.Value))) undisposed++;
                        }
            return pending == 0 && registered == 0 ? "none" : $"{pending} pending, {registered} registered, {undisposed} token(s) not disposed";
        }

        /// <summary>清掉打开登记（测试卫生）：只有旧实现会留下，新实现失败时 finally 已经清完。</summary>
        void ClearLeftoverOpens()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (typeof(UiManager).GetField("_pending", flags)?.GetValue(_ui) is System.Collections.IList pending)
            {
                foreach (var opening in pending)
                {
                    var cts = opening?.GetType().GetField("Cts")?.GetValue(opening) as CancellationTokenSource;
                    cts?.Dispose();
                }
                pending.Clear();
            }
            if (typeof(UiManager).GetField("_opening", flags)?.GetValue(_ui) is Array maps)
                foreach (var map in maps) (map as System.Collections.IDictionary)?.Clear();
        }

        async UniTask SceneSwitch()
        {
            Debug.Log("[UiSmokeTest] -- SceneSwitch");
            const string notice = "notice across the switch";
            await _ui.OpenAsync(WindowKey);
            await _ui.OpenAsync(PopupKey);
            var overlay = await _ui.OpenSystemAsync(AssetKeys.UI_ReconnectOverlay);
            _ui.ShowToast(notice, 30f);
            await WaitForToast(t => t.VisibleTexts.Contains(notice));
            var oldCamera = _ui.SceneCamera;
            await Services.Scenes.LoadAsync(SmokeTestRunner.FlowSceneKey);
            await UniTask.NextFrame();
            var newCamera = UiManager.FindMainCamera(SceneManager.GetActiveScene());
            var toast = _ui.Find(UiManager.ToastKey) as Toast;
            Check(_ui.WindowCount == 0 && GlobalRef(WindowKey) == 0 && GlobalRef(PopupKey) == 0,
                "switching scenes closes the whole window stack and releases its assets");
            Check(overlay != null && !overlay.IsClosed && _ui.SystemCount == 1 && _ui.Find(AssetKeys.UI_ReconnectOverlay) == overlay,
                "the system stack is not touched by the scene switch (only the framework closes it)");
            _ui.DevCloseSystem();
            Check(toast != null && toast.VisibleTexts.Contains(notice), "notices are not closed by the scene switch (the notice layer stays, above Loading)");
            CloseToast();
            Check(oldCamera == null && newCamera != null && _ui.SceneCamera == newCamera && _ui.AttachedCamera == newCamera && newCamera.enabled
                  && _ui.IsAttachedTo(newCamera),
                "after the switch the UI camera follows the new scene's main camera");

            bool back = await GameFlow.ReturnToMainAsync();
            Check(back && _ui.AttachedCamera == UiManager.FindMainCamera(SceneManager.GetActiveScene()), "back in the main scene the UI camera follows again");
        }

        /// <summary>
        /// 防止界面被同时点两下：用自己加的触屏设备在主界面的两个入口上点。入口的窗口是预加载的，点的那一帧就同步开完：
        /// 第一根手指的点击立起过渡挡板，同一帧后面那根做射线检测时碰到挡板、点击不成立（新窗口自己的遮罩这一帧还没画过、挡不住）。
        /// </summary>
        async UniTask TwoFingers()
        {
            Debug.Log("[UiSmokeTest] -- TwoFingers");
            var hud = (Services.Scenes.CurrentEntry as MainEntry)?.Hud;
            var growth = hud != null ? hud.FindButton(GameText.Get(EntryGrowth)) : null;
            var other = hud != null ? hud.FindButton(GameText.Get(EntryGrowthB)) : null;
            var settingsBefore = InputSystem.settings;
            var disabled = new List<InputDevice>();
            var singleTouchBefore = GameInput.DevSingleTouch;
            Touchscreen touch = null;
            try
            {
                GameInput.DevSetSingleTouch(null); // 开发者面板上强制过的话先放开：前两项是多指，单指那一项用申请切
                // 和输入组一样：不管焦点都收输入、本机真实的指针设备关掉（鼠标一动界面输入模块会丢掉测试的触摸）、URP 渲染调试界面的三指手势关着
                var settings = ScriptableObject.Instantiate(settingsBefore);
                settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
                settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
                InputSystem.settings = settings;
                foreach (var device in InputSystem.devices)
                    if (device.native && device.enabled && device is Pointer) disabled.Add(device);
                foreach (var device in disabled) InputSystem.DisableDevice(device);
                JunoFramework.Game.Quality.RenderingDebugger.DevClose(); // 它的快捷方式默认关了，兜底再关一次；测完不还原
                touch = InputSystem.AddDevice<Touchscreen>("UiSmokeTouchscreen");
                if (growth == null || other == null)
                {
                    Check(false, "two fingers: the main screen's two growth entries were not found");
                    Check(false, "a second finger on the same entry: the main screen's growth entry was not found");
                    Check(false, "single touch on the main screen: the main screen's growth entry was not found");
                    return;
                }
                CloseWindows();
                await NextFrames(2);

                Vector2 a = ScreenCenter(growth), b = ScreenCenter(other);
                TouchAt(touch, 1, UnityEngine.InputSystem.TouchPhase.Began, a);
                TouchAt(touch, 2, UnityEngine.InputSystem.TouchPhase.Began, b);
                await NextFrames(2);
                TouchAt(touch, 1, UnityEngine.InputSystem.TouchPhase.Ended, a);
                TouchAt(touch, 2, UnityEngine.InputSystem.TouchPhase.Ended, b);
                bool opened = await SmokeTest.WaitFor(() => _ui.WindowCount > 0, 2f);
                await NextFrames(3);
                int count = _ui.WindowCount;
                string which = _ui.TopWindow != null ? _ui.TopWindow.Key : "none";
                Check(opened && count == 1, $"two fingers lifting off two main screen entries in the same frame open one window ({count} open, top '{which}')");
                CloseWindows();
                await NextFrames(2);

                // 第一根抬起（点击、窗口当场开完）的同一帧第二根按下同一个入口，过两帧抬起
                TouchAt(touch, 3, UnityEngine.InputSystem.TouchPhase.Began, a);
                await NextFrames(2);
                TouchAt(touch, 3, UnityEngine.InputSystem.TouchPhase.Ended, a);
                TouchAt(touch, 4, UnityEngine.InputSystem.TouchPhase.Began, a);
                await NextFrames(2);
                TouchAt(touch, 4, UnityEngine.InputSystem.TouchPhase.Ended, a);
                await NextFrames(4);
                count = _ui.WindowCount;
                which = _ui.TopWindow != null ? _ui.TopWindow.Key : "none";
                Check(count == 1 && which == AssetKeys.UI_GrowthWindow,
                    $"a second finger pressing the same entry in the frame the first one clicks it does not open it again ({count} open, top '{which}')");
                CloseWindows();
                await NextFrames(2);

                // 单指触控：一根手指按在界面外面不放，另一根点入口打不开；松开后再点能打开
                var outside = new Vector2(-50f, -50f); // 屏幕外：下面没有界面
                using (var singleCts = new CancellationTokenSource())
                using (GameInput.RequireSingleTouch("test: single touch on the main screen", singleCts.Token))
                {
                    TouchAt(touch, 5, UnityEngine.InputSystem.TouchPhase.Began, outside);
                    await NextFrames(2);
                    TouchAt(touch, 6, UnityEngine.InputSystem.TouchPhase.Began, a);
                    await NextFrames(2);
                    TouchAt(touch, 6, UnityEngine.InputSystem.TouchPhase.Ended, a);
                    await NextFrames(4);
                    int whileHeld = _ui.WindowCount;
                    TouchAt(touch, 5, UnityEngine.InputSystem.TouchPhase.Ended, outside);
                    await NextFrames(2);
                    TouchAt(touch, 7, UnityEngine.InputSystem.TouchPhase.Began, a);
                    await NextFrames(2);
                    TouchAt(touch, 7, UnityEngine.InputSystem.TouchPhase.Ended, a);
                    bool openedAfter = await SmokeTest.WaitFor(() => _ui.WindowCount > 0, 2f);
                    await NextFrames(2);
                    which = _ui.TopWindow != null ? _ui.TopWindow.Key : "none";
                    Check(whileHeld == 0 && openedAfter && which == AssetKeys.UI_GrowthWindow,
                        $"with single touch, while one finger is down off the UI another finger's tap on an entry is ignored ({whileHeld} open); after it lifts the entry opens (top '{which}')");
                }
                CloseWindows();
            }
            finally
            {
                if (touch != null && touch.added) InputSystem.RemoveDevice(touch);
                foreach (var device in disabled)
                    if (device.added && !device.enabled) InputSystem.EnableDevice(device);
                InputSystem.settings = settingsBefore;
                GameInput.DevSetSingleTouch(singleTouchBefore);
            }
        }

        // ---- 工具 ----

        /// <summary>照平台的样子发一根手指的事件（36 字节，TestTouches）。</summary>
        static void TouchAt(Touchscreen touch, int id, UnityEngine.InputSystem.TouchPhase phase, Vector2 position) => TestTouches.Queue(touch, id, phase, position);

        static Vector2 ScreenCenter(Component component)
        {
            var rect = (RectTransform)component.transform;
            return RectTransformUtility.WorldToScreenPoint(UiManager.Instance.Camera, rect.TransformPoint(rect.rect.center));
        }

        static async UniTask NextFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.Yield(PlayerLoopTiming.PostLateUpdate);
        }

        void CloseWindows()
        {
            int guard = 32;
            while (_ui.TopWindow != null && guard-- > 0) _ui.TopWindow.Close();
        }

        /// <summary>屏幕（画面区域）正中的射线检测最上面那个，没有时为 null。</summary>
        static GameObject TopHitAtCenter()
        {
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = GameScreen.ContentRect.center }, hits);
            return hits.Count > 0 ? hits[0].gameObject : null;
        }

        async UniTask<ConfirmPopup> WaitForPopup(Func<ConfirmPopup, bool> condition = null)
        {
            ConfirmPopup popup = null;
            await SmokeTest.WaitFor(() =>
            {
                popup = _ui.Find(UiManager.ConfirmPopupKey) as ConfirmPopup;
                return popup != null && (condition == null || condition(popup));
            }, 5f);
            return popup;
        }

        void CloseToast() => _ui.Find(UiManager.ToastKey)?.Close();

        /// <summary>提示层当前的状态（失败时打出来看）：每条的文字、位置、透明度，最新一条还剩多久。</summary>
        static string Describe(Toast toast)
        {
            if (toast == null) return "no toast";
            var parts = new List<string>();
            foreach (var text in toast.VisibleTexts)
            {
                var box = toast.BoxOf(text);
                parts.Add($"{text}@y{(box != null ? box.anchoredPosition.y : -1f):F1} a{toast.AlphaOf(text):F2}");
            }
            return $"[{string.Join(", ", parts)}] remaining {toast.Remaining:F2}, frame {Time.frameCount}, dt {Time.unscaledDeltaTime:F3}";
        }

        async UniTask<Toast> WaitForToast(Func<Toast, bool> condition)
        {
            Toast toast = null;
            await SmokeTest.WaitFor(() => (toast = _ui.Find(UiManager.ToastKey) as Toast) != null && condition(toast), 5f);
            return toast != null && condition(toast) ? toast : null;
        }

        static bool SameTexts(List<string> actual, params string[] expected)
        {
            if (actual.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (actual[i] != expected[i]) return false;
            return true;
        }

        /// <summary>这段文字的那条提示已经移到第 slot 格（0 = 正中）。</summary>
        static bool AtSlot(Toast toast, string text, int slot)
        {
            var box = toast.BoxOf(text);
            return box != null && Mathf.Abs(box.anchoredPosition.y - slot * toast.SlotSpacing) < 0.01f;
        }

        int CountKey(string key)
        {
            int n = 0;
            foreach (var panel in _ui.OpenPanels)
                if (panel.Key == key) n++;
            return n;
        }

        static int GlobalRef(string key)
        {
            int total = 0;
            foreach (var info in Services.Assets.Snapshot())
                if (info.Key == key) total += info.RefCount;
            return total;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
