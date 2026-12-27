using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 加载界面契约冒烟测试：按场景选择、本地直接/后台下载、边界交接、失败回退重试、提示桥接、窗口槽与移除回退。
    /// 用测试第三套界面夹具和临时场景映射，结束恢复原登记表并切回原场景。
    /// </summary>
    public sealed class LoadingInterfaceSmokeTest : MonoBehaviour
    {
        const string Tag = "[LoadingInterfaceSmokeTest]";
        const string TestInterfaceId = "TestInterface";
        const string AltInterfaceId = "TestAltInterface";
        const string BadInterfaceId = "TestBadInterface";
        const string RaceAId = "RaceA";
        const string RaceBId = "RaceB";
        const string RaceCId = "RaceC";
        const string SceneA = "Test/LoadingInterfaceSmoke/A";
        const string SceneB = "Test/LoadingInterfaceSmoke/B";
        const string SceneC = "Test/LoadingInterfaceSmoke/C";
        const string SceneBad = "Test/LoadingInterfaceSmoke/Bad";
        const string SceneUnknown = "Test/LoadingInterfaceSmoke/Unknown";

        LoadingScreen _screen;
        UiManager _ui;
        FlakyAssetManager _flaky;
        LoadingInterfaceTestAssetManager _testAssets;
        AssetScope _scope;
        LoadingInterfaceVisibilityProbe _probe;
        LoadingInterfaceSnapshot _originalSnapshot;
        string _originalStartup;
        string _originalSceneKey;
        float _originalSwapMax;
        bool _originalDevMode;
        readonly List<LoadingScreen.InterfaceActivation> _activations = new List<LoadingScreen.InterfaceActivation>();
        readonly List<string> _lines = new List<string>();
        int _pass;
        int _fail;

        sealed class DevAskCapture
        {
            public readonly struct Call
            {
                public Call(string title, string details, int fallbackIndex, bool enabled)
                {
                    Title = title;
                    Details = details;
                    FallbackIndex = fallbackIndex;
                    Enabled = enabled;
                }

                public string Title { get; }
                public string Details { get; }
                public int FallbackIndex { get; }
                public bool Enabled { get; }
            }

            public readonly List<Call> Calls = new List<Call>();

            public UniTask<int> Handle(string title, string details, IReadOnlyList<string> buttons, int fallbackIndex,
                CancellationToken ct)
            {
                Calls.Add(new Call(title, details, fallbackIndex, DevMode.Enabled));
                return UniTask.FromResult(fallbackIndex);
            }
        }

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _originalDevMode = DevMode.Enabled;
            _screen = LoadingScreen.Instance;
            _ui = UiManager.Instance;
            try
            {
                float readyDeadline = Time.unscaledTime + 120f;
                while ((!Services.IsReady || Services.Scenes == null || LoadingScreen.Instance == null
                        || UiManager.Instance == null || Bootstrap.FirstSceneKey == null
                        || Services.Scenes.IsLoading || Services.Scenes.CurrentEntry == null)
                       && Time.unscaledTime < readyDeadline)
                {
                    await UniTask.Yield();
                }
                _screen = LoadingScreen.Instance;
                _ui = UiManager.Instance;
                if (_screen == null || _ui == null || !Services.IsReady || Services.Scenes == null)
                {
                    Check(false, "Services, LoadingScreen and UiManager must be ready (start from Boot)");
                    return;
                }
                _originalSnapshot = LoadingInterfaceRegistry.Snapshot();
                _originalStartup = StartupSceneProvider.Current;
                _originalSwapMax = _screen.SwapMaxProgress;
                _originalSceneKey = Services.Scenes.CurrentSceneKey;
                _flaky = new FlakyAssetManager(Services.Assets);
                _testAssets = new LoadingInterfaceTestAssetManager(_flaky);
                long realTestPrefabDownloadBytes = 0;
                try
                {
                    realTestPrefabDownloadBytes = await Services.Assets.GetDownloadSizeAsync(new[] { AssetKeys.Test_TestLoadingInterface });
                }
                catch (Exception)
                {
                    realTestPrefabDownloadBytes = 0; // 查不到就按本地夹具的默认路径处理
                }
                _testAssets.TreatBundledTestPrefabAsLocal = realTestPrefabDownloadBytes != 0;
                Debug.Log(Tag + " -- Real test prefab download size: " + realTestPrefabDownloadBytes);
                _scope = _testAssets.CreateScope("LoadingInterfaceSmokeTest");
                _probe = gameObject.AddComponent<LoadingInterfaceVisibilityProbe>();
                _screen.InterfaceActivated += OnActivated;
                _screen.ConfigureLoadingInterfaces(_testAssets, _scope);
                DevMode.Enabled = false;
                await ResetAsync();

                await MappingAndOrdering();
                await TimingConfigureMakesNoAssetCalls();
                await HiddenLocalDirectPromptAndUi();
                await ThreePairSwapsAndStateTransfer();
                await ThresholdBoundariesDeferredAndHidden();
                await DownloadPathBackgroundAndRetry();
                await AsyncReadyBoundariesAndDedupe();
                await SizeCheckFailureHiddenRetryAndCancellation();
                await PromptTimeoutSupersedeAndSwitch();
                await LoadFailuresAndRetry();
                await ApplyStateFailureWhileActive();
                await GenerationRaces();
                await ExternalDestroyAndRemoval();
                await DevHooksCapture();
                await RealSceneLoaderPath();
            }
            catch (Exception e)
            {
                Check(false, "test itself threw: " + e);
            }
            finally
            {
                await CleanupAsync();
                string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
                _lines.Add(summary);
                if (_fail == 0) Debug.Log(summary);
                else Debug.LogError(summary);
                WriteOptionalLog();
                Debug.Log(Tag + " DONE");
                Destroy(gameObject);
            }
        }

        void WriteOptionalLog()
        {
            string dir;
            try
            {
                dir = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LOADING_TEST_LOG_DIR");
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "smoke.log"), string.Join("\n", _lines) + "\n", new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: optional log write failed: {e.Message}");
            }
        }

        void OnActivated(LoadingScreen.InterfaceActivation activation)
        {
            _activations.Add(activation);
        }

        async UniTask ResetAsync()
        {
            _probe.Recording = false;
            _screen.Hide();
            _screen.ResetLoadingInterfacesForTests();
            _screen.SwapMaxProgress = _originalSwapMax;
            _flaky.ResetSimulation();
            _testAssets.ResetCounters();
            _testAssets.UseDownloadSizeOverride = false;
            _testAssets.DownloadSizeOverride = 0;
            _testAssets.SizeCheckFailures = 0;
            _testAssets.DownloadTimeouts = 0;
            _testAssets.DownloadCancellations = 0;
            _testAssets.LoadCancellations = 0;
            TestLoadingInterfaceWindow.DebugThrowInAwakeOnce = false;
            TestLoadingInterfaceWindow.DebugThrowOnApplyOnce = false;
            TestLoadingInterfaceWindow.DebugThrowOnBindOnce = false;
            TestLoadingInterfaceWindow.DebugThrowOnShowOnce = false;
            LoadingInterfaceFixtureEntry.DelayFrames = 24;
            _screen.ConfigureLoadingInterfaces(_testAssets, _scope);
            _activations.Clear();
            _probe.ResetCounters();
            await UniTask.Yield();
        }

        async UniTask CleanupAsync()
        {
            try
            {
                if (_probe != null) _probe.Recording = false;
                if (_screen != null)
                {
                    try { _screen.Hide(); } catch (Exception) { }
                    try { _screen.ResetLoadingInterfacesForTests(); } catch (Exception) { }
                }
                if (_originalSnapshot != null)
                {
                    foreach (LoadingInterfaceDescriptor descriptor in _originalSnapshot.Interfaces)
                        LoadingInterfaceRegistry.Register(descriptor.Id, descriptor.PrefabKey);
                    foreach (LoadingInterfaceSceneMapping mapping in _originalSnapshot.Mappings)
                        LoadingInterfaceRegistry.MapScene(mapping.SceneKey, mapping.InterfaceId);
                }
                if (!string.IsNullOrEmpty(_originalStartup)) StartupSceneProvider.SetFirstScene(_originalStartup);
                if (_screen != null) _screen.SwapMaxProgress = _originalSwapMax;
                if (Services.IsReady && _screen != null)
                    _screen.ConfigureLoadingInterfaces(Services.Assets, Services.PersistentScope);
                if (_scope != null) _scope.Dispose();
                TestLoadingInterfaceWindow.DebugThrowInAwakeOnce = false;
                TestLoadingInterfaceWindow.DebugThrowOnApplyOnce = false;
                TestLoadingInterfaceWindow.DebugThrowOnBindOnce = false;
                TestLoadingInterfaceWindow.DebugThrowOnShowOnce = false;
                LoadingInterfaceFixtureEntry.DelayFrames = 24;
                if (_screen != null) _screen.InterfaceActivated -= OnActivated;
                RestoreDevHooks();
                DevMode.Enabled = _originalDevMode;
                if (Services.IsReady && Services.Scenes != null
                    && !string.IsNullOrEmpty(_originalSceneKey)
                    && Services.Scenes.CurrentSceneKey != _originalSceneKey)
                {
                    await Services.Scenes.LoadAsync(_originalSceneKey);
                }
            }
            catch (Exception e)
            {
                Check(false, "cleanup failed: " + e.Message);
            }
        }

        static void RestoreDevHooks()
        {
            DevHooks.Install(DevOverlay.ShowDialogAsync, () => DevMode.Enabled, () => DevOverlay.IsCoveringScreen,
                () => DevOverlay.EnsureCreated());
        }

        // ---- 1. 映射/登记/解析 ----

        async UniTask MappingAndOrdering()
        {
            Debug.Log(Tag + " -- MappingAndOrdering");
            await ResetAsync();
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && !_screen.IsVisible && Mathf.Approximately(_screen.SwapMaxProgress, 0.90f),
                "default: public active/target, hidden, SwapMaxProgress 0.90");
            Check(!LoadingInterfaceRegistry.TryResolve(AssetKeys.Test_LoadingInterfaceFixture, out _),
                "Test/LoadingInterfaceFixture is not mapped in the base registry");

            bool nanRejected = false;
            try { _screen.SwapMaxProgress = float.NaN; } catch (ArgumentOutOfRangeException) { nanRejected = true; }
            bool infRejected = false;
            try { _screen.SwapMaxProgress = float.PositiveInfinity; } catch (ArgumentOutOfRangeException) { infRejected = true; }
            Check(nanRejected && infRejected && Mathf.Approximately(_screen.SwapMaxProgress, 0.90f),
                "SwapMaxProgress rejects NaN and infinity and keeps the previous value");

            Check(LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface), "register test interface");
            Check(LoadingInterfaceRegistry.Register(AltInterfaceId, AssetKeys.Test_TestLoadingInterface), "register second test interface");
            Check(LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId), "map scene A to test interface");
            Check(LoadingInterfaceRegistry.MapScene(SceneB, AltInterfaceId), "map scene B to alt interface");
            Check(LoadingInterfaceRegistry.MapScene(SceneUnknown, "MissingInterface"), "map scene to unknown interface");
            Check(LoadingInterfaceRegistry.TryResolve(SceneA, out LoadingInterfaceDescriptor a) && a.Id == TestInterfaceId
                  && LoadingInterfaceRegistry.TryResolve(SceneB, out LoadingInterfaceDescriptor b) && b.Id == AltInterfaceId
                  && !LoadingInterfaceRegistry.TryResolve(SceneC, out _),
                "scene resolution selects the mapped interface and fails for unmapped scenes");
            LoadingInterfaceSnapshot snapshot = LoadingInterfaceRegistry.Snapshot();
            Check(snapshot.Interfaces.Count >= 2 && snapshot.Mappings.Count >= 3
                  && !snapshot.IsEmpty,
                "snapshot contains the registered interfaces and mappings");

            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneUnknown);
                Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Error, "mapped to unknown loading interface 'MissingInterface'") == 1,
                    "unknown mapped id logs one error and resolves to FrameworkPublic");
            }
            Check(LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface)
                  && LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId),
                "same-value register/map are no-ops");
            await ResetAsync();
            Check(!LoadingInterfaceRegistry.TryResolve(SceneA, out _)
                  && !LoadingInterfaceRegistry.TryResolve(SceneB, out _)
                  && LoadingInterfaceRegistry.Snapshot().IsEmpty,
                "ResetLoadingInterfacesForTests clears test registrations and mappings (no cross-test leak)");
        }

        // ---- 2. D-02：Configure 后到 PrepareScene 前不调用界面资产服务 ----

        async UniTask TimingConfigureMakesNoAssetCalls()
        {
            Debug.Log(Tag + " -- TimingConfigureMakesNoAssetCalls");
            await ResetAsync();
            _screen.ConfigureLoadingInterfaces(_testAssets, _scope);
            Check(_testAssets.GetDownloadSizeCalls == 0 && _testAssets.DownloadCalls == 0 && _testAssets.LoadCalls == 0,
                "ConfigureLoadingInterfaces only stores services and makes no asset calls");
            _screen.Begin();
            Check(_testAssets.GetDownloadSizeCalls == 0 && _testAssets.DownloadCalls == 0 && _testAssets.LoadCalls == 0,
                "Begin on the public path makes no loading-interface asset calls");
            await UniTask.Yield();
            await UniTask.Yield();
            _screen.Progress.Range(0f, 1f, "prep").Report(0.1f);
            await UniTask.Yield();
            Check(_testAssets.GetDownloadSizeCalls == 0 && _testAssets.DownloadCalls == 0 && _testAssets.LoadCalls == 0,
                "Ticking the public loading screen makes no loading-interface asset calls");

            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            Check(_testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 0
                  && _testAssets.SizeKeys.Count == 1 && _testAssets.SizeKeys[0] == AssetKeys.Test_TestLoadingInterface,
                "the first interface asset call happens in PrepareSceneAsync for the mapped prefab key only");
            await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 3f);
            Check(_screen.ActiveInterfaceId == TestInterfaceId, "local interface loads asynchronously while visible");
            _screen.Hide();
            await ResetAsync();
        }

        // ---- 3. 隐藏时本地直接加载 + 提示/状态/真实点击/只变化写入/Idle 无分配 ----

        async UniTask HiddenLocalDirectPromptAndUi()
        {
            Debug.Log(Tag + " -- HiddenLocalDirectPromptAndUi");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            LoadingInterfaceRegistry.MapScene(AssetKeys.Test_LoadingInterfaceFixture, TestInterfaceId);

            int blocksBefore = GameInput.BlockCount;
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.TargetInterfaceId == TestInterfaceId && _screen.ActiveInterfaceId == TestInterfaceId
                  && !_screen.IsVisible && _ui.HasLoadingWindow == false && _activations.Count == 0,
                "hidden local PrepareSceneAsync loads the target and prepares it without showing or switching public");
            Check(_testAssets.GetDownloadSizeCalls == 1 && _testAssets.LoadCalls == 1 && _testAssets.DownloadCalls == 0,
                "hidden local path checks size once and loads the prefab");

            _screen.Begin();
            Check(_screen.IsVisible && _screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow
                  && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && _ui.AttachedCamera == _screen.LoadingCamera
                  && _ui.Camera.cullingMask == UiManager.LoadingCameraMask && _ui.IsSceneCameraMuted
                  && GameInput.IsBlocked && GameInput.BlockCount == blocksBefore + 1,
                "Begin shows the prepared test interface directly with loading camera/mask/input state");
            Check(UiManager.LoadingInterfaceSorting == 30001 && UiManager.NoticeSorting == 31000
                  && (UiManager.LoadingCameraMask & (1 << UiManager.NoticeRenderLayer)) != 0
                  && UiManager.NoticeSorting > 30999,
                "loading interface slot sorting stays below the Notice layer rendered above loading");
            GameObject root = _ui.LoadingWindowRoot;
            TestLoadingInterfaceWindow win = root != null ? root.GetComponent<TestLoadingInterfaceWindow>() : null;
            if (win == null)
            {
                Check(false, "prepared test window is active at LoadingUI layer in the UiManager single slot and saw visible state when shown");
                return;
            }
            Check(win != null && root != null && root.activeSelf && root.activeInHierarchy
                  && root.layer == UiManager.LoadingUiLayer && win.ShownSawVisible,
                "prepared test window is active at LoadingUI layer in the UiManager single slot and saw visible state when shown");
            Canvas canvas = root != null ? root.GetComponent<Canvas>() : null;
            Check(canvas != null && canvas.sortingOrder == UiManager.LoadingInterfaceSorting
                  && canvas.gameObject.layer == UiManager.LoadingUiLayer
                  && canvas.worldCamera == _ui.Camera && canvas.renderMode == RenderMode.ScreenSpaceCamera,
                "test window canvas is bound to the UI camera on LoadingUI layer at 30001");
            Check(_activations.Count == 1 && _activations[0].InterfaceId == TestInterfaceId
                  && _activations[0].SceneKey == SceneA && _activations[0].Visible,
                "Begin raises one activation event for the test interface (no public flash)");

            _screen.Progress.Range(0f, 1f, "stage one").Report(0.5f);
            await WaitUntil(() => _screen.DisplayedValue > 0.35f, 2f);
            Check(win.StageText == "stage one" && win.LastState.ProgressValue == 0.5f
                  && Mathf.Approximately(win.LastState.DisplayedProgress, _screen.DisplayedValue)
                  && Mathf.Abs(win.BarFillAmount - _screen.DisplayedValue) < 0.001f
                  && win.PercentText == Mathf.FloorToInt(_screen.DisplayedValue * 100f) + "%",
                "test window receives progress/stage/displayed and writes the UI controls");

            _screen.ShowMessage("hello message");
            Check(_screen.Message == "hello message" && !_screen.IsBarVisible
                  && win.LastState.Message == "hello message" && !win.LastState.BarVisible
                  && win.MessageText == "hello message",
                "ShowMessage updates the test window message and bar visibility");

            UniTask<int> chooseTask = _screen.ChooseAsync("prompt message", "First", "Second", false);
            Check(_screen.IsPrompting && _screen.Message == "prompt message" && _screen.PromptButtonText == "First"
                  && _screen.SecondaryButtonText == "Second" && _screen.IsBarVisible
                  && win.LastState.PromptVisible && win.LastState.PromptAwaiting
                  && win.LastState.PromptMessage == "prompt message" && win.LastState.PromptFirstButton == "First"
                  && win.LastState.PromptSecondButton == "Second" && win.PromptMessageText == "prompt message"
                  && win.FirstButtonText == "First" && win.SecondButtonText == "Second"
                  && win.FirstButton != null && win.SecondButton != null,
                "prompt state reaches the test window and its buttons/labels");
            bool clicked = await SmokeTest.PressAsync(win.SecondButton);
            int choice = await chooseTask;
            Check(clicked && choice == 1 && !_screen.IsPrompting && !win.LastState.PromptVisible && win.LastState.BarVisible,
                "real EventSystem press on the test window second button resolves the host prompt");

            UniTask singleTask = _screen.PromptAsync("single prompt", "Only");
            Check(win.LastState.PromptFirstButton == "Only" && win.LastState.PromptSecondButton == null
                  && win.SecondButton != null && !win.SecondButton.gameObject.activeSelf,
                "single-button prompt hides the second button on the test window");
            bool clickedFirst = await SmokeTest.PressAsync(win.FirstButton);
            await singleTask;
            Check(clickedFirst && !_screen.IsPrompting, "real EventSystem press on the first button resolves the prompt");

            _screen.Progress.Range(0f, 1f).Report(0.5f);
            await WaitUntil(() => Mathf.Abs(_screen.DisplayedValue - 0.5f) < 0.0005f, 2f);
            await UniTask.Yield();
            int writesBefore = win.WriteCount;
            int uiWritesBefore = win.UiWriteCount;
            await UniTask.Yield();
            await UniTask.Yield();
            Check(win.WriteCount == writesBefore && win.UiWriteCount == uiWritesBefore,
                "ApplyState is change-only: idle frames write zero fields and zero UI controls");
#if (!UNITY_WEBGL && !UNITY_ANDROID) || UNITY_EDITOR
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) _screen.InterfaceHost.Tick(0.016f);
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Check(allocDelta == 0 && win.WriteCount == writesBefore,
                "idle host Tick performs zero managed allocations and zero writes");
#else
            // WebGL / Android 的 IL2CPP 没有实现 GC.GetAllocatedBytesForCurrentThread：
            // WebGL 调用会中止运行时；Android 在 HybridCLR 解释器里该 icall 没有实体代码（断言关闭时零尺寸，
            // 地址别名到相邻的 Thread::RequestInterrupt，传错参数直接 SIGSEGV）。只保留零写入检查。
            for (int i = 0; i < 100; i++) _screen.InterfaceHost.Tick(0.016f);
            Check(win.WriteCount == writesBefore, "idle host Tick performs zero writes (allocation counter unavailable on WebGL/Android)");
#endif

            _screen.InterfaceHost.SetFadeAlpha(0.35f);
            Check(win.LastState.FadeAlpha == 0.35f, "FadeAlpha is carried in window state");
            _screen.InterfaceHost.SetFadeAlpha(0f);
            await _screen.EndAsync();
            Check(!_screen.IsVisible && !_screen.LoadingCamera.enabled && !_ui.IsLoadingActive && !GameInput.IsBlocked
                  && GameInput.BlockCount == blocksBefore && !_ui.HasLoadingWindow
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                "EndAsync hides the test window and restores camera/UI/input state");
            await ResetAsync();
        }

        // ---- 4. 三对交接（public<->test/alt/test<->alt）、状态迁移、原子单活 ----

        async UniTask ThreePairSwapsAndStateTransfer()
        {
            Debug.Log(Tag + " -- ThreePairSwapsAndStateTransfer");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(AltInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            LoadingInterfaceRegistry.MapScene(SceneB, AltInterfaceId);

            // 预先把 Alt 缓存好但不显示。
            await _screen.PrepareSceneAsync(SceneB);
            _screen.Begin();
            _screen.Hide();
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && _testAssets.LoadCalls == 1,
                "pre-loaded alt interface returns to public when hidden and keeps its ready cache");
            await UniTask.Yield();

            _probe.Recording = true;
            _probe.ResetCounters();
            _activations.Clear();
            int swapsBefore = _screen.InterfaceSwapCount;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "state stage").Report(0.3f);
            await WaitUntil(() => _screen.DisplayedValue > 0.15f, 2f);
            UniTask<int> promptTask = _screen.ChooseAsync("state message", "Go", "Later", false);
            _screen.InterfaceHost.SetFadeAlpha(0.4f);
            float displayedBeforeSwap = _screen.DisplayedValue;
            LoadingInterfaceState stateBeforeSwap = _screen.InterfaceHost.State;

            await _screen.PrepareSceneAsync(SceneA);
            await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 4f);
            await UniTask.Yield();
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow
                  && _screen.InterfaceSwapCount == swapsBefore + 1
                  && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked,
                "public -> test swap keeps loading camera/UI/input and counts one swap");
            TestLoadingInterfaceWindow testWin = _ui.LoadingWindowRoot != null
                ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                : null;
            Check(testWin != null && testWin.LastState.IsVisible
                  && Mathf.Approximately(testWin.LastState.ProgressValue, stateBeforeSwap.ProgressValue)
                  && testWin.LastState.DisplayedProgress >= displayedBeforeSwap - 0.001f
                  && testWin.LastState.Stage == "state stage"
                  && testWin.LastState.Message == "state message"
                  && testWin.LastState.PromptVisible && testWin.LastState.PromptAwaiting
                  && testWin.LastState.PromptMessage == "state message"
                  && testWin.LastState.PromptFirstButton == "Go" && testWin.LastState.PromptSecondButton == "Later"
                  && testWin.LastState.BarVisible && Mathf.Approximately(testWin.LastState.FadeAlpha, 0.4f)
                  && !testWin.LastState.Ending,
                "state snapshot transfers progress/displayed/stage/message/prompt/bar/fade to the test window");

            bool clickedGo = await SmokeTest.PressAsync(testWin.FirstButton);
            int chosen = await promptTask;
            Check(clickedGo && chosen == 0 && !_screen.IsPrompting, "test window real click resolves the transferred prompt");

            UniTask<int> flowPrompt = _screen.ChooseAsync("prompt two", "Only", null, false);
            GameObject firstRoot = _ui.LoadingWindowRoot;
            bool oldButtonInactiveBefore = !testWin.FirstButton.gameObject.activeInHierarchy;
            _screen.InterfaceHost.SetFadeAlpha(0f);
            await _screen.PrepareSceneAsync(SceneB);
            await UniTask.Yield();
            TestLoadingInterfaceWindow altWin = _ui.LoadingWindowRoot != null
                ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                : null;
            Check(_screen.ActiveInterfaceId == AltInterfaceId && _ui.HasLoadingWindow
                  && _ui.LoadingWindowRoot != firstRoot && _screen.InterfaceSwapCount == swapsBefore + 2
                  && _testAssets.LoadCalls == 2,
                "test -> alt swap uses the cached alt interface without another load and counts one swap");
            Check(altWin != null && altWin != testWin && altWin.LastState.PromptVisible
                  && altWin.LastState.PromptMessage == "prompt two" && altWin.LastState.PromptFirstButton == "Only"
                  && altWin.LastState.PromptSecondButton == null && altWin.LastState.IsVisible,
                "test -> alt swap carries prompt state into the new window");
            bool oldButtonWasActive = oldButtonInactiveBefore == false;
            bool oldClickBlocked = oldButtonWasActive && !testWin.gameObject.activeInHierarchy
                  && !SmokeTest.RaycastClick((RectTransform)testWin.FirstButton.transform);
            Check(oldClickBlocked, "old window is inactive and its button cannot be clicked after the swap");
            bool clickedAlt = await SmokeTest.PressAsync(altWin.FirstButton);
            int flowChoice = await flowPrompt;
            Check(clickedAlt && flowChoice == 0, "real click on the new window button works after the swap");

            _screen.Progress.Range(0f, 1f).Report(0.96f);
            await WaitUntil(() => _screen.DisplayedValue > 0.95f, 3f);
            await _screen.PrepareSceneAsync(SceneC);
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.InterfaceSwapCount == swapsBefore + 3 && _ui.HasLoadingWindow == false
                  && altWin != null && !altWin.gameObject.activeInHierarchy
                  && _screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked,
                "alt -> public fallback is immediate even above 90% and keeps loading state");
            await UniTask.Yield();
            Check(_probe.DoubleFrames == 0 && _probe.BlankFrames == 0 && _probe.MaxActive <= 1,
                "single active window every frame and no blank/double frame during all swaps");
            _probe.Recording = false;
            _screen.InterfaceHost.SetFadeAlpha(0f);
            await _screen.EndAsync();
            await ResetAsync();
        }

        // ---- 5. 阈值 / Ending / 隐藏 / 自定义 SwapMaxProgress ----

        async UniTask ThresholdBoundariesDeferredAndHidden()
        {
            Debug.Log(Tag + " -- ThresholdBoundariesDeferredAndHidden");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            _screen.Hide();
            Check(_testAssets.LoadCalls == 1, "threshold test preloads the test interface once");

            // 90% 边界：>= 0.90 延后，旧界面继续。
            _screen.Begin();
            _screen.Progress.Range(0f, 1f).Report(0.95f);
            await WaitUntil(() => _screen.DisplayedValue >= 0.945f, 3f);
            int swapsBefore = _screen.InterfaceSwapCount;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == TestInterfaceId
                      && _screen.InterfaceSwapCount == swapsBefore
                      && logs.Count("[Loading] interface deferred: 'TestInterface'") == 1
                      && _testAssets.LoadCalls == 1,
                    ">= 0.90 deferred: active stays public, target recorded, one deferred log, cached reuse");
            }
            _screen.Hide();

            // 隐藏：缓存 ready 直接显示，不加载、不闪公共。
            _activations.Clear();
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.IsVisible == false
                  && _testAssets.LoadCalls == 1,
                "hidden PrepareScene with a cached target prepares it without loading again");
            _screen.Begin();
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _activations.Count == 1
                  && _activations[0].InterfaceId == TestInterfaceId,
                "hidden cached target shows directly on Begin with no public activation");
            _screen.Hide();

            // 非默认阈值 0.5 / 0.95 生效并还原。
            _screen.SwapMaxProgress = 0.5f;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f).Report(0.55f);
            await WaitUntil(() => _screen.DisplayedValue >= 0.545f, 3f);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count("[Loading] interface deferred: 'TestInterface'") == 1,
                    "custom SwapMaxProgress 0.5 defers a swap at 0.55");
            }
            _screen.SwapMaxProgress = 0.95f;
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == TestInterfaceId,
                "custom SwapMaxProgress 0.95 allows the same 0.55 swap");
            _screen.SwapMaxProgress = 0.9f;
            _screen.Hide();

            // Ending：EndAsync 开始到隐藏都不换。
            _screen.Begin();
            _screen.Progress.Range(0f, 1f).Report(0.2f);
            await UniTask.Yield();
            UniTask endTask = _screen.EndAsync();
            Check(_screen.InterfaceHost.State.Ending, "EndAsync marks Ending");
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count("[Loading] interface deferred: 'TestInterface'") == 1,
                    "Ending defers a non-public swap and keeps the current interface");
            }
            await endTask;
            Check(!_screen.IsVisible, "EndAsync still finishes after the deferred prepare");

            // public 目标在 Ending 中立即切换（不受阈值/Ending 限制），计一次可见交换。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.IsVisible,
                "public fallback ending setup: formal interface visible");
            _screen.Progress.Range(0f, 1f, "public ending stage").Report(0.2f);
            await UniTask.Yield();
            UniTask publicEndTask = _screen.EndAsync();
            Check(_screen.InterfaceHost.State.Ending, "public fallback ending setup: Ending is active");
            int swapsBeforePublic = _screen.InterfaceSwapCount;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneC);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.InterfaceSwapCount == swapsBeforePublic + 1
                      && _screen.InterfaceHost.State.Ending && !_ui.HasLoadingWindow
                      && logs.Count("[Loading] interface swapped") == 1,
                    "public target switches immediately during Ending (not deferred) and logs one visible swap");
            }
            await publicEndTask;
            Check(!_screen.IsVisible, "EndAsync finishes after public fallback during Ending");
            await ResetAsync();
        }

        // ---- 6. 远程素材：后台下载、不挡启动、size -1、下载失败/超时与重试 ----

        async UniTask DownloadPathBackgroundAndRetry()
        {
            Debug.Log(Tag + " -- DownloadPathBackgroundAndRetry");
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 8192;
            _flaky.DownloadFrames = 8;
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "download stage").Report(0.15f);
            _screen.ShowMessage("download message");
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == TestInterfaceId
                      && _screen.IsVisible && _testAssets.GetDownloadSizeCalls == 1
                      && _testAssets.DownloadCalls == 1
                      && _flaky.SimulatedDownloadedBytes < _flaky.SimulatedDownloadBytes
                      && _testAssets.DownloadKeys.Count == 1
                      && _testAssets.DownloadKeys[0] == AssetKeys.Test_TestLoadingInterface
                      && logs.Count(LogType.Warning, "[Loading]") == 0
                      && logs.Count(LogType.Error, "[Loading]") == 0,
                    "remote size > 0: PrepareScene returns without awaiting download, active stays public, only prefab key downloaded");
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 6f);
                await UniTask.Yield();
                TestLoadingInterfaceWindow win = _ui.LoadingWindowRoot != null
                    ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                    : null;
                Check(_screen.ActiveInterfaceId == TestInterfaceId && win != null
                      && win.LastState.Message == "download message" && !win.LastState.BarVisible
                      && Mathf.Approximately(win.LastState.ProgressValue, 0.15f)
                      && _testAssets.DownloadCalls == 1 && _testAssets.GetDownloadSizeCalls == 1
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "after background download + load the test interface swaps in with preserved state");
            }
            _screen.Hide();

            // size == -1 按需要下载处理。
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 2048;
            _flaky.DownloadFrames = 2;
            _testAssets.UseDownloadSizeOverride = true;
            _testAssets.DownloadSizeOverride = -1;
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _screen.Begin();
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 1,
                "size -1 is treated as a background download and keeps public active");
            await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 4f);
            Check(_screen.ActiveInterfaceId == TestInterfaceId, "size -1 download path completes and swaps");
            _screen.Hide();

            // 下载失败：Warn + 保留状态/提示 + 清 in-flight + 无失败缓存 + 重试成功。
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 4096;
            _flaky.DownloadFrames = 3;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network), 0f);
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "fail stage").Report(0.1f);
            UniTask<int> promptTask = _screen.ChooseAsync("keep after download failure", "Retry", "Skip", false);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.IsPrompting
                      && _screen.PromptButtonText == "Retry" && _screen.SecondaryButtonText == "Skip"
                      && _screen.Message == "keep after download failure"
                      && logs.Count(LogType.Warning, "[Loading] interface failed: downloading") == 1
                      && logs.Count(LogType.Error, "[Loading]") == 0,
                    "download failure warns once, falls back to public and keeps prompt/progress state");
                await _screen.PrepareSceneAsync(SceneA);
                Check(_testAssets.GetDownloadSizeCalls == 2 && _testAssets.DownloadCalls == 2,
                    "retry after download failure starts a fresh size check and download (in-flight cleared, no failure cache)");
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 5f);
                await UniTask.Yield();
                TestLoadingInterfaceWindow win = _ui.LoadingWindowRoot != null
                    ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                    : null;
                Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.LastInterfaceFallback == null
                      && win != null && win.LastState.PromptVisible && win.LastState.PromptFirstButton == "Retry",
                    "retry succeeds and swaps to the test interface with the preserved prompt");
                bool clicked = false;
                int choice = -1;
                if (win != null)
                {
                    clicked = await SmokeTest.PressAsync(win.FirstButton);
                    choice = await promptTask;
                }
                else
                {
                    _screen.ClickPromptButton(1);
                    choice = await promptTask;
                }
                Check(clicked && choice == 0, "preserved prompt remains clickable after the failure and retry swap");
            }
            _screen.Hide();

            // 下载超时按下载失败处理。
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 1024;
            _flaky.DownloadFrames = 2;
            _testAssets.DownloadTimeouts = 1;
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _screen.Begin();
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Warning, "[Loading] interface failed: downloading") == 1
                      && logs.FirstMatch(LogType.Warning, "simulated download timeout") != null,
                    "download timeout is handled as a download failure warning and falls back to public");
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 4f);
                Check(_screen.ActiveInterfaceId == TestInterfaceId && _testAssets.DownloadCalls == 2,
                    "retry after timeout succeeds");
            }
            await ResetAsync();
        }

        // ---- 6b. 异步就绪边界、隐藏远程、同 prefabKey 并发去重 ----

        async UniTask AsyncReadyBoundariesAndDedupe()
        {
            Debug.Log(Tag + " -- AsyncReadyBoundariesAndDedupe");
            // 就绪回调在 displayed >= 阈值时完成：deferred，缓存 ready，稍后直接显示。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _flaky.DelayFrames = 8;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "async boundary").Report(1f);
            await WaitUntil(() => _screen.DisplayedValue >= 0.90f, 3f);
            int swapsBefore = _screen.InterfaceSwapCount;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => logs.Count("[Loading] interface deferred: 'TestInterface'") == 1, 4f);
                Check(_screen.DisplayedValue >= 0.90f
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == TestInterfaceId
                      && _screen.InterfaceSwapCount == swapsBefore && !_ui.HasLoadingWindow
                      && _testAssets.LoadCalls == 1
                      && logs.Count("[Loading] interface deferred: 'TestInterface'") == 1
                      && logs.Count(LogType.Error, "[Loading]") == 0
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "async ready at displayed >= threshold logs deferred, keeps public and caches the ready window");
            }
            _screen.Hide();
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == TestInterfaceId && !_screen.IsVisible && _testAssets.LoadCalls == 1,
                "threshold-deferred async completion is cached and reused by hidden prepare without another load");
            _activations.Clear();
            _screen.Begin();
            Check(_screen.IsVisible && _screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow
                  && _activations.Count == 1 && _activations[0].InterfaceId == TestInterfaceId,
                "deferred async ready shows directly on Begin with one activation");
            _screen.Hide();

            // 就绪回调在 Ending 中完成：deferred，不换界面，缓存保留。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _flaky.DelayFrames = 4;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "async ending").Report(0.2f);
            await UniTask.Yield();
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                UniTask endTask = _screen.EndAsync();
                Check(_screen.InterfaceHost.State.Ending, "async ending setup: Ending is active");
                await WaitUntil(() => logs.Count("[Loading] interface deferred: 'TestInterface'") == 1
                                      || endTask.Status != UniTaskStatus.Pending, 2f);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count("[Loading] interface deferred: 'TestInterface'") == 1
                      && _testAssets.LoadCalls == 1,
                    "async ready during Ending logs deferred and keeps public instead of swapping");
                await endTask;
            }
            Check(!_screen.IsVisible, "EndAsync hides after deferred async ready during Ending");
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == TestInterfaceId && !_screen.IsVisible && _testAssets.LoadCalls == 1,
                "Ending-deferred async ready is cached and reused by hidden prepare without another load");
            await ResetAsync();

            // 隐藏远程：后台下载完成时只准备不显示，Begin 直接显示一次激活。
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 2048;
            _flaky.DownloadFrames = 6;
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _activations.Clear();
            swapsBefore = _screen.InterfaceSwapCount;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(!_screen.IsVisible && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == TestInterfaceId
                      && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 1
                      && _testAssets.LoadCalls == 0,
                    "hidden remote prepare starts the background download and keeps public while hidden");
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 5f);
                await UniTask.Yield();
                Check(!_screen.IsVisible && _screen.ActiveInterfaceId == TestInterfaceId && !_ui.HasLoadingWindow
                      && _activations.Count == 0 && _screen.InterfaceSwapCount == swapsBefore
                      && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 1
                      && _testAssets.LoadCalls == 1
                      && logs.Count("[Loading] interface deferred") == 0
                      && logs.Count(LogType.Error, "[Loading]") == 0
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "hidden remote download completion prepares the target without showing, counting a swap or logging deferred");
            }
            _screen.Begin();
            Check(_screen.IsVisible && _screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow
                  && _activations.Count == 1 && _activations[0].InterfaceId == TestInterfaceId,
                "Begin after hidden remote completion shows the prepared target directly with one activation");
            _screen.Hide();

            // 同 prefabKey 并发准备去重：检查/下载/加载各只一次。
            await ResetAsync();
            _flaky.SimulatedDownloadBytes = 4096;
            _flaky.DownloadFrames = 6;
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _screen.Begin();
            _activations.Clear();
            using (var logs = new SmokeTest.LogScope())
            {
                UniTask first = _screen.PrepareSceneAsync(SceneA);
                UniTask second = _screen.PrepareSceneAsync(SceneA);
                await first;
                await second;
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 5f);
                Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.TargetInterfaceId == TestInterfaceId
                      && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 1
                      && _testAssets.LoadCalls == 1
                      && _testAssets.DownloadKeys.Count == 1
                      && _testAssets.DownloadKeys[0] == AssetKeys.Test_TestLoadingInterface
                      && logs.Count("[Loading] interface loading: 'TestInterface'") == 1
                      && logs.Count(LogType.Error, "[Loading]") == 0,
                    "concurrent PrepareSceneAsync for the same prefabKey dedupes size check, download and load to one each");
            }

            // 隐藏时切回 public 不算可见交换、不记 swapped 日志。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.ActiveInterfaceId == TestInterfaceId && !_screen.IsVisible,
                "hidden public fallback setup: formal prepared hidden");
            int hiddenSwapsBefore = _screen.InterfaceSwapCount;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneC);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && !_screen.IsVisible && _screen.InterfaceSwapCount == hiddenSwapsBefore
                      && logs.Count("[Loading] interface swapped") == 0,
                    "hidden SwitchToPublic to public does not count as a visible swap or log swapped");
            }
            await ResetAsync();
        }

        // ---- 6c. 大小检查失败、隐藏失败重试、非 scope 取消异常归类 ----

        async UniTask SizeCheckFailureHiddenRetryAndCancellation()
        {
            Debug.Log(Tag + " -- SizeCheckFailureHiddenRetryAndCancellation");
            // GetDownloadSizeAsync 失败：Error + 确定性 public 回退 + 保留状态 + 不缓存失败，重试成功。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _testAssets.SizeCheckFailures = 1;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "size fail stage").Report(0.2f);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.Progress.Value == 0.2f
                      && _screen.Progress.Stage == "size fail stage"
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "simulated download size check failure") != null
                      && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 0
                      && _testAssets.LoadCalls == 0,
                    "GetDownloadSizeAsync failure logs one error, falls back to public, keeps state and stops before download/load");
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 4f);
                Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.TargetInterfaceId == TestInterfaceId
                      && _screen.LastInterfaceFallback == null
                      && _testAssets.GetDownloadSizeCalls == 2 && _testAssets.DownloadCalls == 0
                      && _testAssets.LoadCalls == 1,
                    "size check failure is not cached: retry checks again and loads the local interface");
            }
            _screen.Hide();

            // 隐藏远程：失败记录 LastInterfaceFallback；重试成功清空并准备好，Begin 直接显示。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _flaky.SimulatedDownloadBytes = 1024;
            _flaky.DownloadFrames = 2;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network), 0f);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && !_screen.IsVisible && !_ui.HasLoadingWindow
                      && _testAssets.GetDownloadSizeCalls == 1 && _testAssets.DownloadCalls == 1
                      && _testAssets.LoadCalls == 0
                      && logs.Count(LogType.Warning, "[Loading] interface failed: downloading") == 1
                      && logs.Count(LogType.Error, "[Loading]") == 0,
                    "hidden remote download failure records LastInterfaceFallback and keeps public hidden");
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 5f);
                Check(_screen.LastInterfaceFallback == null && _screen.ActiveInterfaceId == TestInterfaceId
                      && !_screen.IsVisible && !_ui.HasLoadingWindow && _activations.Count == 0
                      && _testAssets.DownloadCalls == 2 && _testAssets.LoadCalls == 1,
                    "hidden retry success clears LastInterfaceFallback and prepares the target hidden without activation");
            }
            _activations.Clear();
            _screen.Begin();
            Check(_screen.IsVisible && _screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow
                  && _activations.Count == 1 && _activations[0].InterfaceId == TestInterfaceId,
                "Begin after hidden retry success shows the target directly with one activation");
            _screen.Hide();

            // 非 scope.Token 的 OperationCanceledException（下载）：按下载失败 Warn 回退，不静默取消。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _flaky.SimulatedDownloadBytes = 1024;
            _flaky.DownloadFrames = 2;
            _testAssets.DownloadCancellations = 1;
            _screen.Begin();
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible
                      && logs.Count(LogType.Warning, "[Loading] interface failed: downloading") == 1
                      && logs.FirstMatch(LogType.Warning, "OperationCanceledException") != null
                      && logs.Count(LogType.Error, "[Loading]") == 0,
                    "non-scope OperationCanceledException during download is handled as a download failure warning, not silent cancellation");
            }
            _screen.Hide();

            // 非 scope.Token 的 OperationCanceledException（本地加载）：按加载失败 Error 回退。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _testAssets.LoadCancellations = 1;
            _screen.Begin();
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "OperationCanceledException") != null,
                    "non-scope OperationCanceledException during load is handled as a load failure error, not silent cancellation");
            }
            _screen.Hide();
            await ResetAsync();
        }

        // ---- 6d. 正式窗口上的提示超时/顶掉/切换后取消 ----

        async UniTask PromptTimeoutSupersedeAndSwitch()
        {
            Debug.Log(Tag + " -- PromptTimeoutSupersedeAndSwitch");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(AltInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            LoadingInterfaceRegistry.MapScene(SceneB, AltInterfaceId);
            await _screen.PrepareSceneAsync(SceneB);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            TestLoadingInterfaceWindow win = _ui.LoadingWindowRoot != null
                ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                : null;
            Check(win != null && _screen.ActiveInterfaceId == TestInterfaceId,
                "formal prompt setup: test window active");

            using (var timeoutCts = new CancellationTokenSource())
            {
                timeoutCts.CancelAfter(80);
                UniTask<int> timeoutTask = _screen.ChooseAsync("window timeout", "Retry", "Skip", true, timeoutCts.Token);
                Check(_screen.IsPrompting && !_screen.IsBarVisible && win != null
                      && win.LastState.PromptVisible && !win.LastState.BarVisible,
                    "formal window prompt hideBar shows prompt and hides bar");
                float deadline = Time.unscaledTime + 2f;
#if UNITY_WEBGL && !UNITY_EDITOR
                // WebGL 没有线程池定时器：CancelAfter 不会按时触发，改为等 0.08 s 后显式取消，走同一条取消清理路径。
                float cancelAt = Time.unscaledTime + 0.08f;
                bool cancelIssued = false;
#endif
                while (timeoutTask.Status == UniTaskStatus.Pending && Time.unscaledTime < deadline)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    if (!cancelIssued && Time.unscaledTime >= cancelAt)
                    {
                        cancelIssued = true;
                        timeoutCts.Cancel();
                    }
#endif
                    await UniTask.Yield();
                }
                bool timedOut = false;
                if (timeoutTask.Status != UniTaskStatus.Pending)
                {
                    try
                    {
                        await timeoutTask;
                    }
                    catch (OperationCanceledException)
                    {
                        timedOut = true;
                    }
                }
                Check(timedOut && !_screen.IsPrompting && _screen.IsBarVisible && _screen.Message == null
                      && win != null && !win.LastState.PromptVisible && win.LastState.BarVisible,
                    "prompt timeout on formal window throws OperationCanceledException, clears window prompt and restores bar");
            }

            UniTask<int> oldPrompt = _screen.ChooseAsync("old window prompt", "OldA", "OldB", false);
            UniTask<int> newPrompt = _screen.ChooseAsync("new window prompt", "NewA", "NewB", true);
            bool oldCancelled = false;
            try
            {
                await oldPrompt;
            }
            catch (OperationCanceledException)
            {
                oldCancelled = true;
            }
            Check(oldCancelled && _screen.IsPrompting && _screen.PromptButtonText == "NewA"
                  && _screen.SecondaryButtonText == "NewB" && !_screen.IsBarVisible
                  && win != null && win.LastState.PromptMessage == "new window prompt"
                  && win.LastState.PromptFirstButton == "NewA" && win.LastState.PromptSecondButton == "NewB"
                  && !win.LastState.BarVisible,
                "new prompt supersedes old on formal window; old cancellation does not restore the bar");
            bool clickedSecond = win != null && await SmokeTest.PressAsync(win.SecondButton);
            int newChoice = await newPrompt;
            Check(clickedSecond && newChoice == 1 && !_screen.IsPrompting && _screen.IsBarVisible
                  && win != null && !win.LastState.PromptVisible && win.LastState.BarVisible,
                "real click on the superseding formal prompt resolves its choice and restores the bar");

            using (var cancelCts = new CancellationTokenSource())
            {
                UniTask<int> switchPrompt = _screen.ChooseAsync("switch prompt", "Keep", "Drop", false, cancelCts.Token);
                Check(_screen.IsPrompting && win != null && win.LastState.PromptVisible,
                    "prompt setup before formal interface switch");
                await _screen.PrepareSceneAsync(SceneB);
                await UniTask.Yield();
                TestLoadingInterfaceWindow altWin = _ui.LoadingWindowRoot != null
                    ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                    : null;
                Check(_screen.ActiveInterfaceId == AltInterfaceId && altWin != null
                      && altWin.LastState.PromptVisible && altWin.LastState.PromptMessage == "switch prompt"
                      && altWin.LastState.PromptFirstButton == "Keep",
                    "prompt state transfers to the switched formal window");
                cancelCts.Cancel();
                bool cancelled = false;
                try
                {
                    await switchPrompt;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Check(cancelled && !_screen.IsPrompting && _screen.IsBarVisible && _screen.Message == null
                      && altWin != null && !altWin.LastState.PromptVisible && altWin.LastState.BarVisible,
                    "prompt cancel after formal switch clears the new window prompt and restores the bar");
            }
            await _screen.EndAsync();
            await ResetAsync();
        }

        // ---- 7. 加载/缺组件/Awake/Bind/ApplyState/OnWindowShown 失败回退与重试 ----

        async UniTask LoadFailuresAndRetry()
        {
            Debug.Log(Tag + " -- LoadFailuresAndRetry");
            // 本地加载失败 -> 警告? 不，加载失败是 Error；保留提示/进度；重试成功。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            _flaky.FailKey(AssetKeys.Test_TestLoadingInterface, 1, 1);
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "load fail stage").Report(0.25f);
            UniTask<int> promptTask = _screen.ChooseAsync("keep prompt", "Yes", "No", false);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.LastInterfaceFallback == TestInterfaceId, 4f);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.IsPrompting && _screen.PromptButtonText == "Yes"
                      && _screen.Progress.Value == 0.25f && _screen.Progress.Stage == "load fail stage"
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "local load failure logs one error, falls back to public and keeps state/prompt");
                await _screen.PrepareSceneAsync(SceneA);
                await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 4f);
                await UniTask.Yield();
                TestLoadingInterfaceWindow win = _ui.LoadingWindowRoot != null
                    ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                    : null;
                Check(_screen.ActiveInterfaceId == TestInterfaceId && _screen.LastInterfaceFallback == null
                      && win != null && win.LastState.PromptVisible && _testAssets.LoadCalls == 2,
                    "load failure is not cached: retry loads again and swaps in with the preserved prompt");
                bool clicked = false;
                int choice = -1;
                if (win != null)
                {
                    clicked = await SmokeTest.PressAsync(win.FirstButton);
                    choice = await promptTask;
                }
                else
                {
                    _screen.ClickPromptButton(1);
                    choice = await promptTask;
                }
                Check(clicked && choice == 0, "prompt after load-failure retry is clickable");
            }
            _screen.Hide();

            // 缺少 LoadingInterfaceWindow 组件。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(BadInterfaceId, AssetKeys.Test_TestLoadingView);
            LoadingInterfaceRegistry.MapScene(SceneBad, BadInterfaceId);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneBad);
                Check(_screen.LastInterfaceFallback == BadInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestBadInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "no LoadingInterfaceWindow component") != null
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "prefab without LoadingInterfaceWindow logs an error and falls back to public");
            }

            // Awake 抛异常。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            TestLoadingInterfaceWindow.DebugThrowInAwakeOnce = true;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "simulated TestLoadingInterfaceWindow.Awake failure") != null,
                    "Awake failure is caught during window preparation and falls back to public");
            }
            Check(!TestLoadingInterfaceWindow.DebugThrowInAwakeOnce, "Awake failure flag is consumed once");

            // Bind 抛异常。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            TestLoadingInterfaceWindow.DebugThrowOnBindOnce = true;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "simulated TestLoadingInterfaceWindow.Bind failure") != null,
                    "Bind failure during preparation falls back to public with one error");
            }

            // ApplyState 抛异常（准备阶段）。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            TestLoadingInterfaceWindow.DebugThrowOnApplyOnce = true;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "simulated TestLoadingInterfaceWindow.ApplyState failure") != null,
                    "ApplyState failure during preparation falls back to public with one error");
            }

            // OnWindowShown 抛异常（Begin 打开时）：回退一次、只通知一次激活，开发者详情带 prefab key。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            TestLoadingInterfaceWindow.DebugThrowOnShowOnce = true;
            await _screen.PrepareSceneAsync(SceneA);
            var showFailureCapture = new DevAskCapture();
            bool devBeforeShowFailure = DevMode.Enabled;
            DevMode.Enabled = false;
            DevHooks.Install(showFailureCapture.Handle, () => DevMode.Enabled, () => DevOverlay.IsCoveringScreen,
                () => DevOverlay.EnsureCreated());
            try
            {
                _activations.Clear();
                using (var logs = new SmokeTest.LogScope())
                {
                    _screen.Begin();
                    DevAskCapture.Call call = showFailureCapture.Calls.Count > 0 ? showFailureCapture.Calls[0] : default;
                    Check(_screen.IsVisible && _screen.LastInterfaceFallback == TestInterfaceId
                          && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                          && !_ui.HasLoadingWindow && _screen.LoadingCamera.enabled && _ui.IsLoadingActive
                          && _activations.Count == 1 && _activations[0].InterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                          && showFailureCapture.Calls.Count == 1
                          && call.Details != null && call.Details.Contains("Prefab key: " + AssetKeys.Test_TestLoadingInterface)
                          && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                          && logs.FirstMatch(LogType.Error, "simulated TestLoadingInterfaceWindow.OnWindowShown failure") != null,
                        "OnWindowShown failure while opening falls back to public once, keeps loading visible and reports the prefab key");
                }
            }
            finally
            {
                RestoreDevHooks();
                DevMode.Enabled = devBeforeShowFailure;
                if (_originalDevMode == false) DevMode.Enabled = false;
            }
            _screen.Hide();

            // 目标 B 失败时不保留旧正式界面 A，且保留状态。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(BadInterfaceId, AssetKeys.Test_TestLoadingView);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            LoadingInterfaceRegistry.MapScene(SceneBad, BadInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "old formal stage").Report(0.3f);
            UniTask<int> carryPrompt = _screen.ChooseAsync("carry prompt", "Keep", "Drop", false);
            _flaky.FailKey(AssetKeys.Test_TestLoadingView, 1, 4);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneBad);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == BadInterfaceId
                      && _screen.IsVisible && !_ui.HasLoadingWindow,
                    "unready target B switches the old formal A back to public immediately");
                await WaitUntil(() => _screen.LastInterfaceFallback == BadInterfaceId, 4f);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.LastInterfaceFallback == BadInterfaceId
                      && _screen.IsVisible && _screen.IsPrompting && _screen.PromptButtonText == "Keep"
                      && _screen.Progress.Stage == "old formal stage"
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestBadInterface'") == 1,
                    "failed target B deterministically falls back to public instead of keeping old formal A and preserves state");
            }
            _screen.ClickPromptButton(0);
            await carryPrompt;
            _screen.Hide();
            await ResetAsync();
        }

        // ---- 8. 激活中的窗口 ApplyState 失败 ----

        async UniTask ApplyStateFailureWhileActive()
        {
            Debug.Log(Tag + " -- ApplyStateFailureWhileActive");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            TestLoadingInterfaceWindow win = _ui.LoadingWindowRoot != null
                ? _ui.LoadingWindowRoot.GetComponent<TestLoadingInterfaceWindow>()
                : null;
            Check(win != null, "active test window present before ApplyState failure");
            if (win == null) return;
            win.ThrowOnApply = true;
            using (var logs = new SmokeTest.LogScope())
            {
                _screen.ShowMessage("active failure message");
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.Message == "active failure message"
                      && !_screen.IsBarVisible && !_ui.HasLoadingWindow
                      && logs.Count(LogType.Error, "Failed to use loading interface 'TestInterface'") == 1
                      && logs.FirstMatch(LogType.Error, "simulated TestLoadingInterfaceWindow.ApplyState failure") != null,
                    "ApplyState failure on the active window falls back to public with state preserved and one error");
            }
            _screen.Hide();
            await ResetAsync();
        }

        // ---- 9. 代际三条竞态 ----

        async UniTask GenerationRaces()
        {
            Debug.Log(Tag + " -- GenerationRaces");
            // 竞态 1：A 完成于正在显示 public 加载 B 时；过期成功只缓存不换；A 之后可直接用缓存。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(RaceAId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(RaceBId, AssetKeys.Test_TestLoadingView);
            LoadingInterfaceRegistry.MapScene(SceneA, RaceAId);
            LoadingInterfaceRegistry.MapScene(SceneB, RaceBId);
            _flaky.DelayFrames = 2;
            _flaky.FailKey(AssetKeys.Test_TestLoadingView, 1, 12);
            _screen.Begin();
            _activations.Clear();
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await _screen.PrepareSceneAsync(SceneB);
                await WaitUntil(() => logs.Count("interface ready: 'RaceA'") == 1, 4f);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == RaceBId && _screen.LastInterfaceFallback == null
                      && _activations.Count == 0,
                    "race 1: stale A completion while loading B caches A only and does not switch");
                await WaitUntil(() => _screen.LastInterfaceFallback == RaceBId, 5f);
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.LastInterfaceFallback == RaceBId
                      && logs.Count(LogType.Error, "Failed to use loading interface 'RaceB'") == 1,
                    "race 1: current B failure after A cached still falls back to public");
                int fixtureLoadsBefore = CountLoads(AssetKeys.Test_TestLoadingInterface);
                await _screen.PrepareSceneAsync(SceneA);
                Check(_screen.ActiveInterfaceId == RaceAId
                      && CountLoads(AssetKeys.Test_TestLoadingInterface) == fixtureLoadsBefore,
                    "race 1: A's stale success was cached and is reused without another load");
            }
            _screen.Hide();

            // 竞态 2：A 完成于显示 test 界面 C 时；不换掉 C。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(RaceCId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(RaceAId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneC, RaceCId);
            LoadingInterfaceRegistry.MapScene(SceneA, RaceAId);
            await _screen.PrepareSceneAsync(SceneC);
            _screen.Begin();
            Check(_screen.ActiveInterfaceId == RaceCId, "race 2 setup: C is visible");
            _probe.Recording = true;
            _probe.ResetCounters();
            _activations.Clear();
            _flaky.DelayFrames = 4;
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await _screen.PrepareSceneAsync(SceneC);
                Check(_screen.ActiveInterfaceId == RaceCId && _screen.TargetInterfaceId == RaceCId,
                    "race 2: switching back to cached C makes C active again");
                _activations.Clear();
                await WaitUntil(() => logs.Count("interface ready: 'RaceA'") == 1, 4f);
                await UniTask.Yield();
                Check(_screen.ActiveInterfaceId == RaceCId && _screen.TargetInterfaceId == RaceCId
                      && _screen.LastInterfaceFallback == null
                      && _activations.Count == 0
                      && logs.Count(LogType.Error, "[Loading]") == 0
                      && logs.Count(LogType.Warning, "[Loading]") == 0,
                    "race 2: stale A completion while test interface C is active does not switch or log errors");
                await UniTask.Yield();
                Check(_probe.DoubleFrames == 0 && _probe.BlankFrames == 0,
                    "race 2: no double or blank active window frames while stale A completes");
            }
            _probe.Recording = false;
            _screen.Hide();

            // 竞态 3：A -> C 目标变更、A 晚到失败被忽略。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(RaceCId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.Register(RaceAId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneC, RaceCId);
            LoadingInterfaceRegistry.MapScene(SceneA, RaceAId);
            await _screen.PrepareSceneAsync(SceneC);
            _screen.Begin();
            _activations.Clear();
            _flaky.FailKey(AssetKeys.Test_TestLoadingInterface, 1, 10);
            using (var logs = new SmokeTest.LogScope())
            {
                await _screen.PrepareSceneAsync(SceneA);
                await _screen.PrepareSceneAsync(SceneC);
                Check(_screen.ActiveInterfaceId == RaceCId && _screen.TargetInterfaceId == RaceCId,
                    "race 3: target changed to cached C before A fails");
                _activations.Clear();
                await WaitUntil(() => logs.Count("interface failed (stale, ignored): 'RaceA'") == 1, 5f);
                await UniTask.Yield();
                Check(_screen.ActiveInterfaceId == RaceCId && _screen.TargetInterfaceId == RaceCId
                      && _screen.LastInterfaceFallback == null
                      && logs.Count(LogType.Error, "[Loading]") == 0
                      && logs.Count(LogType.Warning, "[Loading]") == 0
                      && _activations.Count == 0,
                    "race 3: late A failure is ignored and does not change C or fallback state");
            }
            _screen.Hide();
            await ResetAsync();
        }

        int CountLoads(string key)
        {
            int count = 0;
            for (int i = 0; i < _testAssets.LoadKeys.Count; i++)
                if (_testAssets.LoadKeys[i] == key) count++;
            return count;
        }

        // ---- 10. 外部销毁 + Unregister/RemoveMapping 回退 ----

        async UniTask ExternalDestroyAndRemoval()
        {
            Debug.Log(Tag + " -- ExternalDestroyAndRemoval");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "lost stage").Report(0.3f);
            UniTask<int> promptTask = _screen.ChooseAsync("lost prompt", "Resolve", "Other", false);
            int swapsBefore = _screen.InterfaceSwapCount;
            GameObject activeRoot = _ui.LoadingWindowRoot;
            Check(activeRoot != null, "external destroy setup: active test window present");
            using (var logs = new SmokeTest.LogScope())
            {
                Destroy(activeRoot);
                await WaitUntil(() => !_ui.HasLoadingWindow, 2f);
                await UniTask.Yield();
                Check(_screen.LastInterfaceFallback == TestInterfaceId
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked
                      && _screen.IsPrompting && _screen.PromptButtonText == "Resolve"
                      && _screen.Progress.Stage == "lost stage"
                      && _screen.InterfaceSwapCount == swapsBefore + 1
                      && logs.Count(LogType.Error, "destroyed or deactivated outside") == 1,
                    "external destroy logs one error, clears the slot and falls back to public with state/prompt preserved");
            }
            _screen.ClickPromptButton(0);
            await promptTask;
            int loadsBeforeRetry = _testAssets.LoadCalls;
            await _screen.PrepareSceneAsync(SceneA);
            await WaitUntil(() => _screen.ActiveInterfaceId == TestInterfaceId, 3f);
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _testAssets.LoadCalls == loadsBeforeRetry + 1,
                "after external loss the next prepare reloads the interface instead of reusing a destroyed window");
            _screen.Hide();

            // Unregister 清缓存 + 连映射一起清 + 活动界面回退。
            await ResetAsync();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            _screen.Begin();
            Check(_testAssets.LoadCalls == 1 && _screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow,
                "unregister setup: test interface active and cached");
            LoadingInterfaceRegistry.Unregister(TestInterfaceId);
            Check(!LoadingInterfaceRegistry.TryResolve(SceneA, out _)
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.IsVisible && !_ui.HasLoadingWindow,
                "Unregister removes the mapping, deactivates the active interface and keeps loading on public");
            _screen.Hide();
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId);
            await _screen.PrepareSceneAsync(SceneA);
            Check(_testAssets.LoadCalls == 2 && _screen.ActiveInterfaceId == TestInterfaceId,
                "Unregister cleared the cached ready window: preparing again loads the prefab again");

            // RemoveMapping 让活动缓存界面立即回退公共界面，并让后续解析回退公共界面；ready 缓存保留供重新映射复用。
            _screen.Begin();
            Check(_screen.ActiveInterfaceId == TestInterfaceId && _ui.HasLoadingWindow,
                "RemoveMapping setup: test interface visible");
            int removeLoadsBefore = _testAssets.LoadCalls;
            int removeSizesBefore = _testAssets.GetDownloadSizeCalls;
            LoadingInterfaceRegistry.RemoveMapping(SceneA);
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.LastInterfaceFallback == TestInterfaceId
                  && _screen.IsVisible && !_ui.HasLoadingWindow && _screen.LoadingCamera.enabled
                  && _ui.IsLoadingActive && GameInput.IsBlocked,
                "RemoveMapping falls back the active cached interface to public while keeping loading state and recording fallback");
            _screen.Hide();
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && !_screen.IsVisible
                  && _testAssets.LoadCalls == removeLoadsBefore && _testAssets.GetDownloadSizeCalls == removeSizesBefore,
                "RemoveMapping makes the scene resolve to FrameworkPublic without loading");
            Check(LoadingInterfaceRegistry.MapScene(SceneA, TestInterfaceId), "remap scene after RemoveMapping");
            await _screen.PrepareSceneAsync(SceneA);
            Check(_screen.TargetInterfaceId == TestInterfaceId && _screen.ActiveInterfaceId == TestInterfaceId
                  && !_screen.IsVisible && _screen.LastInterfaceFallback == null
                  && _testAssets.LoadCalls == removeLoadsBefore && _testAssets.GetDownloadSizeCalls == removeSizesBefore,
                "RemoveMapping keeps the ready cache: re-mapping reuses the cached window without another asset call");
            await ResetAsync();
        }

        // ---- 11. DevHooks 捕获：普通 fallback / 开发者详情 ----

        async UniTask DevHooksCapture()
        {
            Debug.Log(Tag + " -- DevHooksCapture");
            await ResetAsync();
            LoadingInterfaceRegistry.Register(BadInterfaceId, AssetKeys.Test_TestLoadingView);
            LoadingInterfaceRegistry.MapScene(SceneBad, BadInterfaceId);
            var capture = new DevAskCapture();
            try
            {
                DevHooks.Install(capture.Handle, () => DevMode.Enabled, () => DevOverlay.IsCoveringScreen,
                    () => DevOverlay.EnsureCreated());

                DevMode.Enabled = false;
                using (var logs = new SmokeTest.LogScope())
                {
                    await _screen.PrepareSceneAsync(SceneBad);
                    Check(capture.Calls.Count == 1 && !capture.Calls[0].Enabled
                          && capture.Calls[0].FallbackIndex == 0
                          && capture.Calls[0].Title.Contains(BadInterfaceId)
                          && !DevOverlay.IsDialogShowing
                          && logs.Count(LogType.Error, "Failed to use loading interface 'TestBadInterface'") == 1,
                        "ordinary mode failure captures the DevHooks fallback path without showing a dialog");
                }

                capture.Calls.Clear();
                DevMode.Enabled = true;
                using (var logs = new SmokeTest.LogScope())
                {
                    await _screen.PrepareSceneAsync(SceneBad);
                    DevAskCapture.Call call = capture.Calls.Count == 1 ? capture.Calls[0] : default;
                    Check(capture.Calls.Count == 1 && call.Enabled
                          && call.Title.Contains(BadInterfaceId)
                          && call.Details.Contains(BadInterfaceId)
                          && call.Details.Contains(AssetKeys.Test_TestLoadingView)
                          && call.Details.Contains("no LoadingInterfaceWindow component")
                          && logs.Count(LogType.Error, "Failed to use loading interface 'TestBadInterface'") == 1,
                        "developer mode failure captures title/details with target id, prefab key and exception");
                }
            }
            finally
            {
                RestoreDevHooks();
                DevMode.Enabled = _originalDevMode;
                if (_originalDevMode == false) DevMode.Enabled = false;
            }
            await ResetAsync();
        }

        // ---- 12. 真实 SceneLoader 路径 + 夹具场景 + 临时映射清理 ----

        async UniTask RealSceneLoaderPath()
        {
            Debug.Log(Tag + " -- RealSceneLoaderPath");
            await ResetAsync();
            Check(!LoadingInterfaceRegistry.TryResolve(AssetKeys.Test_LoadingInterfaceFixture, out _),
                "Test/LoadingInterfaceFixture is unmapped before the test mapping is registered");
            LoadingInterfaceRegistry.Register(TestInterfaceId, AssetKeys.Test_TestLoadingInterface);
            LoadingInterfaceRegistry.MapScene(AssetKeys.Test_LoadingInterfaceFixture, TestInterfaceId);
            LoadingInterfaceFixtureEntry.DelayFrames = 12;
            int enterBefore = LoadingInterfaceFixtureEntry.EnterCount;
            int loadCallsBefore = CountLoads(AssetKeys.Test_TestLoadingInterface);
            _activations.Clear();
            await Services.Scenes.LoadAsync(AssetKeys.Test_LoadingInterfaceFixture);
            await UniTask.Yield();
            Check(Services.Scenes.CurrentSceneKey == AssetKeys.Test_LoadingInterfaceFixture
                  && LoadingInterfaceFixtureEntry.EnterCount == enterBefore + 1
                  && !_screen.IsVisible
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && CountLoads(AssetKeys.Test_TestLoadingInterface) == loadCallsBefore + 1,
                "real SceneLoader path enters Test/LoadingInterfaceFixture and loads the mapped interface");
            Check(_activations.Count >= 1 && _activations[_activations.Count - 1].InterfaceId == TestInterfaceId
                  && _activations[_activations.Count - 1].SceneKey == AssetKeys.Test_LoadingInterfaceFixture,
                "real SceneLoader path activates the mapped test interface with its scene key");
            LoadingInterfaceRegistry.RemoveMapping(AssetKeys.Test_LoadingInterfaceFixture);
            LoadingInterfaceRegistry.Unregister(TestInterfaceId);
            Check(!LoadingInterfaceRegistry.TryResolve(AssetKeys.Test_LoadingInterfaceFixture, out _),
                "temporary fixture mapping is removed and Test/* stays unmapped in production");
            await ResetAsync();
        }

        // ---- 辅助 ----

        static async UniTask WaitUntil(Func<bool> condition, float seconds)
        {
            float deadline = Time.unscaledTime + seconds;
            while (!condition() && Time.unscaledTime < deadline)
                await UniTask.Yield();
        }

        void Check(bool ok, string message)
        {
            if (ok) _pass++;
            else _fail++;
            _lines.Add($"{Tag} {(ok ? "PASS" : "FAIL")}: {message}");
            SmokeTest.Check(Tag, ok, message);
        }
    }
}
