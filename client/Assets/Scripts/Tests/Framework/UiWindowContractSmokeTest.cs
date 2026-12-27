using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using Unity.Profiling;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 框架窗口契约组：UiPanel 的暂停键与光标需求、UiManager 的暂停键路由和光标查询。
    /// 覆盖默认窗口吞暂停键、HandlesPauseKey 窗口收到 OnPauseKey、系统栈优先、透明窗口不挡路、
    /// 先定位再回调、OnPauseKey 抛异常由 SafeCall 接住且不回落场景入口、Loading/开发者界面/正在打开时不处理、
    /// 无处理者回落场景入口、AnyPanelNeedsCursor 的开关/关闭/切场景归零/系统栈与不进栈层计入/零分配。
    /// 在 PreloadFlowTest（没有自动冒烟组件的测试场景）的 TestSceneEntry 上测场景入口；结束恢复原场景和静态测试开关。
    /// 预期的额外日志：1 条 [UI] TestUiPanel.OnPauseKey threw（故意让 OnPauseKey 抛异常）。
    /// </summary>
    public sealed class UiWindowContractSmokeTest : MonoBehaviour
    {
        const string Tag = "[UiWindowContractSmokeTest]";
        const string WindowKey = AssetKeys.Test_TestUiWindow;
        const string PopupKey = AssetKeys.Test_TestUiPopup;

        UiManager _ui;
        string _previousSceneKey;
        readonly List<UiPanel> _opened = new List<UiPanel>();
        bool _loadingEntered;
        bool _devHooksInstalled;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
#if UNITY_EDITOR
            Application.runInBackground = true;
#endif
            try
            {
                _ui = UiManager.Instance;
                if (!Services.IsReady || _ui == null || Services.Scenes == null)
                {
                    Check(false, "Services and UiManager must be ready (start Play from Boot)");
                    return;
                }
                _previousSceneKey = Services.Scenes.CurrentSceneKey;
                if (!await EnsureTestEntryScene())
                {
                    Check(false, "a scene with an entered TestSceneEntry is needed");
                    return;
                }

                Defaults();
                await PauseKeyRouting();
                await TransparentAndTopmost();
                await SystemStackPriority();
                await LocateBeforeCallbackAndException();
                await ShortCircuitStates();
                await CursorQuery();
                await CursorSceneSwitch();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                await CleanupAsync();
                Debug.Log($"{Tag} DONE");
                Destroy(gameObject);
            }
        }

        async UniTask<bool> EnsureTestEntryScene()
        {
            var entry = Services.Scenes.CurrentEntry as TestSceneEntry;
            if (entry == null || !entry.HasEntered || entry.HasExited)
            {
                await Services.Scenes.LoadAsync(SmokeTestRunner.FlowSceneKey);
                entry = Services.Scenes.CurrentEntry as TestSceneEntry;
            }
            return entry != null && entry.HasEntered && !entry.HasExited;
        }

        void Defaults()
        {
            Debug.Log($"{Tag} -- Defaults");
            var fresh = new GameObject("UiWindowContractSmokeTest Default Panel").AddComponent<TestUiPanel>();
            bool defaultsOk = fresh.HandlesBack && !fresh.HandlesPauseKey && !fresh.NeedsCursor;
            fresh.Close();
            Check(defaultsOk, "an unconfigured TestUiPanel falls back to the UiPanel base defaults: HandlesBack=true, HandlesPauseKey=false, NeedsCursor=false");
        }

        async UniTask PauseKeyRouting()
        {
            Debug.Log($"{Tag} -- PauseKeyRouting");
            int entryBefore = TestSceneEntry.PauseKeyCalls;
            var window = await OpenWindowAsync(WindowKey);
            if (window == null)
            {
                Check(false, "opened a default TestUiPanel window");
                return;
            }

            bool defaultHandled = _ui.HandlePauseKey();
            Check(!defaultHandled && window.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore && !window.IsClosed,
                "a default window (HandlesBack=true, HandlesPauseKey=false) swallows the pause key: handled=false, OnPauseKey not called, the scene entry not called");

            window.Configure(handlesPauseKey: true);
            bool handled = _ui.HandlePauseKey();
            Check(handled && window.PauseKeyCount == 1 && TestSceneEntry.PauseKeyCalls == entryBefore && !window.IsClosed,
                "a HandlesPauseKey=true window receives OnPauseKey: handled=true, called once, the scene entry not called");

            window.Configure(handlesBack: false, handlesPauseKey: true);
            handled = _ui.HandlePauseKey();
            Check(handled && window.PauseKeyCount == 2 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "a HandlesBack=false, HandlesPauseKey=true window is still located as a pause handler: its OnPauseKey runs");

            window.Close();
            int entryBeforeFallback = TestSceneEntry.PauseKeyCalls;
            bool fallback = _ui.HandlePauseKey();
            Check(fallback && TestSceneEntry.PauseKeyCalls == entryBeforeFallback + 1 && window.PauseKeyCount == 2,
                "with no window handling the pause key it falls back to SceneEntry.PauseKey and returns its result");
        }

        async UniTask TransparentAndTopmost()
        {
            Debug.Log($"{Tag} -- TransparentAndTopmost");
            int entryBefore = TestSceneEntry.PauseKeyCalls;
            var bottom = await OpenWindowAsync(WindowKey);
            bottom.Configure(handlesPauseKey: true);
            var top = await OpenWindowAsync(PopupKey);
            top.Configure(handlesBack: false, handlesPauseKey: false);
            bool handled = _ui.HandlePauseKey();
            Check(handled && bottom.PauseKeyCount == 1 && top.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "a transparent top window (HandlesBack=false, HandlesPauseKey=false) does not block: the pause key reaches the lower HandlesPauseKey window");

            bottom.Close();
            handled = _ui.HandlePauseKey();
            Check(handled && top.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore + 1,
                "with only a transparent window open the pause key falls back to SceneEntry.PauseKey");
            top.Close();

            var lower = await OpenWindowAsync(WindowKey);
            lower.Configure(handlesPauseKey: true);
            var upper = await OpenWindowAsync(PopupKey);
            upper.Configure(handlesPauseKey: true);
            entryBefore = TestSceneEntry.PauseKeyCalls;
            handled = _ui.HandlePauseKey();
            Check(handled && upper.PauseKeyCount == 1 && lower.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "two HandlesPauseKey windows: only the top one receives OnPauseKey");
            upper.Close();
            handled = _ui.HandlePauseKey();
            Check(handled && lower.PauseKeyCount == 1 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "after the top window closes the next pause key reaches the lower HandlesPauseKey window");
            lower.Close();

            var swallowBottom = await OpenWindowAsync(WindowKey);
            swallowBottom.Configure(handlesPauseKey: true);
            var swallowTop = await OpenWindowAsync(PopupKey);
            entryBefore = TestSceneEntry.PauseKeyCalls;
            handled = _ui.HandlePauseKey();
            Check(!handled && swallowTop.PauseKeyCount == 0 && swallowBottom.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "a default top window (HandlesBack=true, HandlesPauseKey=false) above a HandlesPauseKey window swallows the pause key: handled=false, neither OnPauseKey nor the scene entry runs");
            swallowTop.Close();
            swallowBottom.Close();
        }

        async UniTask SystemStackPriority()
        {
            Debug.Log($"{Tag} -- SystemStackPriority");
            var window = await OpenWindowAsync(WindowKey);
            window.Configure(handlesPauseKey: true);
            var system = await OpenSystemAsync(PopupKey);
            system.Configure(handlesPauseKey: true);
            int entryBefore = TestSceneEntry.PauseKeyCalls;
            bool handled = _ui.HandlePauseKey();
            Check(handled && system.PauseKeyCount == 1 && window.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "the system stack is checked before the window stack: a HandlesPauseKey system panel receives OnPauseKey, the window panel does not");

            system.Close();
            handled = _ui.HandlePauseKey();
            Check(handled && window.PauseKeyCount == 1 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "with the system panel closed the same pause key reaches the window stack");

            var systemDefault = await OpenSystemAsync(PopupKey);
            int windowBefore = window.PauseKeyCount;
            handled = _ui.HandlePauseKey();
            Check(!handled && systemDefault.PauseKeyCount == 0 && window.PauseKeyCount == windowBefore && TestSceneEntry.PauseKeyCalls == entryBefore,
                "a default system panel (HandlesBack=true, HandlesPauseKey=false) swallows the pause key before the window stack is reached");
            systemDefault.Close();
            window.Close();
        }

        async UniTask LocateBeforeCallbackAndException()
        {
            Debug.Log($"{Tag} -- LocateBeforeCallbackAndException");
            var lower = await OpenWindowAsync(WindowKey);
            lower.Configure(handlesPauseKey: true);
            var upper = await OpenWindowAsync(PopupKey);
            upper.Configure(handlesPauseKey: true);
            int entryBefore = TestSceneEntry.PauseKeyCalls;
            TestUiPanel.OnPauseKeyHook = () => upper.Close();
            bool handled;
            try
            {
                handled = _ui.HandlePauseKey();
            }
            finally
            {
                TestUiPanel.OnPauseKeyHook = null;
            }
            Check(handled && upper.PauseKeyCount == 1 && upper.IsClosed && lower.PauseKeyCount == 0 && TestSceneEntry.PauseKeyCalls == entryBefore,
                "the target is located before the callback: when OnPauseKey closes its own panel the traversal does not continue to the lower HandlesPauseKey window");
            lower.Close();

            var throwing = await OpenWindowAsync(WindowKey);
            throwing.Configure(handlesPauseKey: true, throwOnPauseKey: true);
            entryBefore = TestSceneEntry.PauseKeyCalls;
            bool thrownHandled;
            int errors;
            string first;
            using (var logs = new SmokeTest.LogScope())
            {
                thrownHandled = _ui.HandlePauseKey();
                errors = logs.Count(LogType.Error, "[UI] TestUiPanel.OnPauseKey threw (Test/TestUiWindow)");
                first = logs.FirstMatch(LogType.Error, "[UI] TestUiPanel.OnPauseKey threw");
            }
            Check(thrownHandled && throwing.PauseKeyCount == 1 && !throwing.IsClosed && TestSceneEntry.PauseKeyCalls == entryBefore,
                "an OnPauseKey exception is caught by SafeCall: handled=true, no fallback to SceneEntry.PauseKey, the panel stays open");
            Check(errors == 1 && first != null && first.Contains("TestUiPanel: OnPauseKey throws on purpose"),
                $"the caught exception is logged once in the existing format ([UI] TestUiPanel.OnPauseKey threw (key): ...) ({errors})");
            throwing.Close();
        }

        async UniTask ShortCircuitStates()
        {
            Debug.Log($"{Tag} -- ShortCircuitStates");
            var window = await OpenWindowAsync(WindowKey);
            window.Configure(handlesPauseKey: true);
            int entryBefore = TestSceneEntry.PauseKeyCalls;
            int panelBefore = window.PauseKeyCount;

            var camera = _ui.SceneCamera;
            bool loadingEntered = false;
            bool loadingHandled = true;
            try
            {
                if (camera != null)
                {
                    _ui.EnterLoading(camera);
                    _loadingEntered = true;
                    loadingEntered = _ui.IsLoadingActive;
                    loadingHandled = _ui.HandlePauseKey();
                }
            }
            finally
            {
                if (_loadingEntered)
                {
                    _ui.ExitLoading();
                    _loadingEntered = false;
                }
            }
            Check(camera != null && loadingEntered && !loadingHandled && !_ui.IsLoadingActive
                  && window.PauseKeyCount == panelBefore && TestSceneEntry.PauseKeyCalls == entryBefore,
                "while Loading is active HandlePauseKey does nothing (false, no OnPauseKey, no scene entry); ExitLoading restores it");

            bool coveringHandled = true;
            try
            {
                DevHooks.Install(DevOverlay.ShowDialogAsync, () => DevMode.Enabled, () => true, () => DevOverlay.EnsureCreated());
                _devHooksInstalled = true;
                coveringHandled = _ui.HandlePauseKey();
            }
            finally
            {
                if (_devHooksInstalled)
                {
                    RestoreDevHooks();
                    _devHooksInstalled = false;
                }
            }
            Check(!coveringHandled && window.PauseKeyCount == panelBefore && TestSceneEntry.PauseKeyCalls == entryBefore,
                "while the developer UI covers the screen HandlePauseKey does nothing (false, no OnPauseKey, no scene entry)");

            bool openingWasActive = false;
            bool openingHandled = true;
            UniTask<UiPanel> openingTask = default;
            try
            {
                _ui.DevSimulateOpenDelay(0.2f);
                openingTask = _ui.OpenAsync(PopupKey);
                openingWasActive = _ui.IsOpeningWindow;
                openingHandled = _ui.HandlePauseKey();
            }
            finally
            {
                _ui.DevSimulateOpenDelay(0f);
            }
            var opened = await openingTask;
            Track(opened);
            Check(openingWasActive && !openingHandled && window.PauseKeyCount == panelBefore && TestSceneEntry.PauseKeyCalls == entryBefore,
                "while a window is opening HandlePauseKey does nothing (false, no OnPauseKey, no scene entry)");
            Check(opened != null && !_ui.IsOpeningWindow,
                "the delayed open completes normally after the skipped pause key and clears the opening state");
            if (opened != null) opened.Close();
            window.Close();
        }

        async UniTask CursorQuery()
        {
            Debug.Log($"{Tag} -- CursorQuery");
            Check(!_ui.AnyPanelNeedsCursor, "AnyPanelNeedsCursor is false with no panels open");

            var window = await OpenWindowAsync(WindowKey);
            Check(window != null && !window.NeedsCursor && !_ui.AnyPanelNeedsCursor,
                "a default open window does not need the cursor (NeedsCursor=false, AnyPanelNeedsCursor=false)");
            window.Configure(needsCursor: true);
            Check(window.NeedsCursor && _ui.AnyPanelNeedsCursor,
                "setting NeedsCursor=true on the window makes AnyPanelNeedsCursor true");
            window.Configure(needsCursor: false);
            Check(!_ui.AnyPanelNeedsCursor, "setting NeedsCursor=false again makes AnyPanelNeedsCursor false");

            window.Configure(needsCursor: true);
            var top = await OpenWindowAsync(PopupKey);
            Check(top != null && !top.NeedsCursor && _ui.AnyPanelNeedsCursor,
                "a NeedsCursor=true window below a default top window is still counted");
            window.Close();
            Check(window.IsClosed && !_ui.AnyPanelNeedsCursor,
                "closing the NeedsCursor window excludes it from AnyPanelNeedsCursor");
            if (top != null) top.Close();

            var system = await OpenSystemAsync(PopupKey);
            bool systemDefault = system != null && !system.NeedsCursor && !_ui.AnyPanelNeedsCursor;
            if (system != null) system.Configure(needsCursor: true);
            Check(systemDefault && system != null && _ui.AnyPanelNeedsCursor,
                "a panel in the system stack is counted by AnyPanelNeedsCursor");
            if (system != null) system.Close();
            Check(!_ui.AnyPanelNeedsCursor, "closing the system-stack NeedsCursor panel clears AnyPanelNeedsCursor");

            TestUiPanel.LayerOverride = UiLayer.Controls;
            var controls = await OpenControlsAsync(WindowKey);
            bool controlsOk = controls != null && controls.Layer == UiLayer.Controls && _ui.WindowCount == 0 && !_ui.AnyPanelNeedsCursor;
            if (controls != null) controls.Configure(needsCursor: true);
            Check(controlsOk && controls != null && _ui.AnyPanelNeedsCursor,
                "a Controls-layer test panel in the loose list is counted by AnyPanelNeedsCursor");
            if (controls != null) controls.Close();
            TestUiPanel.LayerOverride = null;
            Check(!_ui.AnyPanelNeedsCursor, "closing the Controls-layer NeedsCursor panel clears AnyPanelNeedsCursor");

            TestUiPanel.LayerOverride = UiLayer.Notice;
            var notice = await OpenNoticePanelAsync(WindowKey);
            bool noticeDefault = notice != null && notice.Layer == UiLayer.Notice && _ui.WindowCount == 0 && !_ui.AnyPanelNeedsCursor;
            if (notice != null) notice.Configure(needsCursor: true);
            Check(noticeDefault && notice != null && _ui.AnyPanelNeedsCursor,
                "a Notice-layer test panel in the loose list is counted by AnyPanelNeedsCursor");
            if (notice != null) notice.Close();
            TestUiPanel.LayerOverride = null;
            Check(!_ui.AnyPanelNeedsCursor, "closing the Notice-layer NeedsCursor panel clears AnyPanelNeedsCursor");

            var w = await OpenWindowAsync(WindowKey);
            var s = await OpenSystemAsync(PopupKey);
            TestUiPanel.LayerOverride = UiLayer.Controls;
            var c = await OpenControlsAsync(WindowKey);
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int attempts = 0;
            bool any = false;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                long before = recorder.CurrentValue;
                for (int i = 0; i < 1000; i++) any |= _ui.AnyPanelNeedsCursor;
                allocated = recorder.CurrentValue - before;
            }
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            Check(measurable && allocated == 0 && !any && w != null && s != null && c != null,
                $"AnyPanelNeedsCursor allocates no managed memory over 1000 queries with panels in the window stack, system stack and loose layer ({allocated} bytes on attempt {attempts}; the counter moves for 1000 arrays of 100 bytes {measurable})");
            if (c != null) c.Close();
            TestUiPanel.LayerOverride = null;
            if (s != null) s.Close();
            if (w != null) w.Close();
        }

        async UniTask CursorSceneSwitch()
        {
            Debug.Log($"{Tag} -- CursorSceneSwitch");
            var window = await OpenWindowAsync(PopupKey);
            if (window != null) window.Configure(needsCursor: true);
            TestUiPanel.LayerOverride = UiLayer.Controls;
            var controls = await OpenControlsAsync(WindowKey);
            if (controls != null) controls.Configure(needsCursor: true);
            bool before = window != null && controls != null && window.NeedsCursor && controls.NeedsCursor && _ui.AnyPanelNeedsCursor;
            bool listedBefore = window != null && controls != null && _ui.Find(PopupKey) == window && _ui.Find(WindowKey) == controls;
            await Services.Scenes.LoadAsync(SmokeTestRunner.FlowSceneKey);
            TestUiPanel.LayerOverride = null;
            var entry = Services.Scenes.CurrentEntry as TestSceneEntry;
            bool cleared = _ui.Find(PopupKey) == null && _ui.Find(WindowKey) == null && _ui.WindowCount == 0 && !_ui.AnyPanelNeedsCursor;
            Check(before && listedBefore && cleared && entry != null && entry.HasEntered && !entry.HasExited,
                "a scene switch closes the NeedsCursor window and Controls-layer panel (CloseSceneUi): AnyPanelNeedsCursor is false");
            int callsBefore = TestSceneEntry.PauseKeyCalls;
            bool fallback = _ui.HandlePauseKey();
            Check(fallback && TestSceneEntry.PauseKeyCalls == callsBefore + 1,
                "after the scene switch the new scene entry handles the pause key fallback");
        }

        async UniTask<TestUiPanel> OpenWindowAsync(string key)
        {
            var panel = await _ui.OpenAsync<TestUiPanel>(key);
            Track(panel);
            return panel;
        }

        async UniTask<TestUiPanel> OpenSystemAsync(string key)
        {
            var panel = (TestUiPanel)await _ui.OpenSystemAsync(key);
            Track(panel);
            return panel;
        }

        async UniTask<TestUiPanel> OpenControlsAsync(string key)
        {
            var panel = (TestUiPanel)await _ui.OpenControlsAsync(key);
            Track(panel);
            return panel;
        }

        /// <summary>
        /// 用真实打开路径把 TestUiPanel 开进提示层（不进栈的 Notice 层）：UiManager 没有公开的按 key 开提示层的接口
        /// （ShowToast 固定开 Toast 预制体），而 AnyPanelNeedsCursor 的契约明确包含 _loose 的提示层面板，所以经私有 OpenCoreAsync 走同一套加载/入表流程。
        /// </summary>
        async UniTask<TestUiPanel> OpenNoticePanelAsync(string key)
        {
            var method = typeof(UiManager).GetMethod("OpenCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            if (method == null) return null;
            var parameters = method.GetParameters();
            if (parameters.Length != 5) return null;
            object target = Enum.Parse(parameters[4].ParameterType, "Notice");
            var task = (UniTask<UiPanel>)method.Invoke(_ui, new object[] { key, null, CancellationToken.None, null, target });
            var panel = (await task) as TestUiPanel;
            Track(panel);
            return panel;
        }

        void Track(UiPanel panel)
        {
            if (panel != null) _opened.Add(panel);
        }

        static void RestoreDevHooks()
        {
            DevHooks.Install(DevOverlay.ShowDialogAsync, () => DevMode.Enabled, () => DevOverlay.IsCoveringScreen,
                () => DevOverlay.EnsureCreated());
        }

        async UniTask CleanupAsync()
        {
            try
            {
                if (_ui != null)
                {
                    if (_loadingEntered)
                    {
                        _ui.ExitLoading();
                        _loadingEntered = false;
                    }
                    foreach (var panel in _opened)
                        if (panel != null && !panel.IsClosed) panel.Close();
                    _opened.Clear();
                    _ui.DevSimulateOpenDelay(0f);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: cleaning up test panels failed: {e.Message}");
            }
            if (_devHooksInstalled)
            {
                RestoreDevHooks();
                _devHooksInstalled = false;
            }
            TestUiPanel.LayerOverride = null;
            TestUiPanel.DefaultHandlesBack = null;
            TestUiPanel.DefaultHandlesPauseKey = null;
            TestUiPanel.DefaultNeedsCursor = null;
            TestUiPanel.ThrowOnPauseKey = false;
            TestUiPanel.OnPauseKeyHook = null;
            try
            {
                // SampleScene 里挂着自动跑的冒烟组，重进会重复计数，所以不改回 SampleScene。
                if (_ui != null && Services.IsReady && Services.Scenes != null && !string.IsNullOrEmpty(_previousSceneKey)
                    && _previousSceneKey != SmokeTestRunner.SampleSceneKey
                    && Services.Scenes.CurrentSceneKey != _previousSceneKey && !Services.Scenes.IsLoading)
                {
                    await Services.Scenes.LoadAsync(_previousSceneKey);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: restoring the previous scene failed: {e.Message}");
            }
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
