using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 加载界面宿主与公共门面的运行时特征测试：默认行为、相机/输入状态、窗口槽、外部销毁与回退。
    /// 不注册到 TestSuiteRegistry，冒烟计数不变；默认只打 Unity 日志，外部设置环境变量 JUNOFRAMEWORK_LOADING_TEST_LOG_DIR 时另把日志写入该目录。
    /// </summary>
    public sealed class LoadingInterfaceRuntimeContractTest : MonoBehaviour
    {
        const string Tag = "[LoadingInterfaceRuntimeContractTest]";

        static readonly List<string> Lines = new List<string>();
        static readonly List<string> LoadingErrors = new List<string>();
        static int _pass;
        static int _fail;

        readonly List<GameObject> _createdObjects = new List<GameObject>();
        LoadingScreen _screen;
        UiManager _ui;
        Bootstrap _bootstrap;
        float _originalSwapMax;
        bool _originalDevMode;
        LoadingInterfaceSnapshot _originalSnapshot;
        string _originalStartup;

        sealed class SlotCallbacks : ILoadingInterfaceCallbacks
        {
            public int PromptClicks;
            public int LostCount;
            public LoadingInterfaceWindow LostWindow;

            public void PromptClicked(int index) => PromptClicks++;

            public void WindowLost(LoadingInterfaceWindow window)
            {
                LostCount++;
                LostWindow = window;
            }
        }

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            Lines.Clear();
            LoadingErrors.Clear();
            _pass = 0;
            _fail = 0;
            _originalDevMode = DevMode.Enabled;
            _screen = LoadingScreen.Instance;
            _ui = UiManager.Instance;
            _originalSwapMax = _screen != null ? _screen.SwapMaxProgress : 0.90f;
            try
            {
                float readyDeadline = Time.unscaledTime + 60f;
                while ((!Services.IsReady || LoadingScreen.Instance == null || UiManager.Instance == null
                        || Bootstrap.FirstSceneKey == null) && Time.unscaledTime < readyDeadline)
                {
                    if (_bootstrap == null) _bootstrap = FindObjectOfType<Bootstrap>();
                    if (_bootstrap != null && _bootstrap.State == BootState.Failed) break;
                    _screen = LoadingScreen.Instance;
                    _ui = UiManager.Instance;
                    _originalSwapMax = _screen != null ? _screen.SwapMaxProgress : 0.90f;
                    await UniTask.Yield();
                }
                _screen = LoadingScreen.Instance;
                _ui = UiManager.Instance;
                _originalSwapMax = _screen != null ? _screen.SwapMaxProgress : 0.90f;
                bool bootFailed = _bootstrap != null && _bootstrap.State == BootState.Failed;
                if (!Services.IsReady || _screen == null || _ui == null || Bootstrap.FirstSceneKey == null || bootFailed)
                {
                    Check(false, "Services, LoadingScreen and UiManager must be ready (start Play from Boot)");
                    return;
                }
                // Editor 启动时游戏层已登记正式加载界面的场景映射（启动进 Login 时目标已解析到正式界面并切换过一次）。
                // 这组测的是没有登记/映射时的默认公共路径：先记下登记表，测试期间回到空登记，结束时恢复。
                _originalSnapshot = LoadingInterfaceRegistry.Snapshot();
                _originalStartup = StartupSceneProvider.Current;
                _screen.Hide();
                _screen.ResetLoadingInterfacesForTests();
                Application.logMessageReceived += OnLog;
                await DefaultsAndBegin();
                await HideAndShowMessage();
                await PromptContract();
                await SetShownSplit();
                await FormalActiveFacade();
                await HideWhileFormal();
                await ExternalWindowLoss();
                await ApplyStateFailureFallback();
                await RemoteViewCoexist();
                await UiManagerSlot();
                await PrepareSceneResolution();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            finally
            {
                Application.logMessageReceived -= OnLog;
                if (_screen != null)
                {
                    try
                    {
                        _screen.Hide();
                    }
                    catch (Exception)
                    {
                    }
                    try
                    {
                        _screen.ResetLoadingInterfacesForTests();
                    }
                    catch (Exception)
                    {
                    }
                    _screen.SwapMaxProgress = _originalSwapMax;
                }
                if (_originalSnapshot != null)
                {
                    foreach (LoadingInterfaceDescriptor descriptor in _originalSnapshot.Interfaces)
                        LoadingInterfaceRegistry.Register(descriptor.Id, descriptor.PrefabKey);
                    foreach (LoadingInterfaceSceneMapping mapping in _originalSnapshot.Mappings)
                        LoadingInterfaceRegistry.MapScene(mapping.SceneKey, mapping.InterfaceId);
                }
                if (!string.IsNullOrEmpty(_originalStartup)) StartupSceneProvider.SetFirstScene(_originalStartup);
                DevMode.Enabled = _originalDevMode;
                for (int i = 0; i < _createdObjects.Count; i++)
                    if (_createdObjects[i] != null) Destroy(_createdObjects[i]);
                _createdObjects.Clear();
                string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
                Lines.Add(summary);
                if (_fail == 0) Debug.Log(summary);
                else Debug.LogError(summary);
                WriteOptionalLog();
                Destroy(gameObject);
            }
        }

        async UniTask DefaultsAndBegin()
        {
            Debug.Log(Tag + " -- DefaultsAndBegin");
            Check(!_screen.IsVisible, "default: loading is hidden");
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                "default: active and target interfaces are FrameworkPublic");
            bool configureOk = true;
            try
            {
                _screen.ConfigureLoadingInterfaces(Services.Assets, Services.PersistentScope);
            }
            catch (Exception)
            {
                configureOk = false;
            }
            Check(configureOk, "ConfigureLoadingInterfaces accepts injected assets and persistent scope");
            Check(_screen.LastInterfaceFallback == null && _screen.InterfaceSwapCount == 0,
                "default: no fallback and no interface swaps");
            Check(Mathf.Approximately(_screen.SwapMaxProgress, 0.90f), "default: SwapMaxProgress is 0.90");
            Check(!_screen.LoadingCamera.enabled && !_ui.IsLoadingActive,
                "default: loading camera is off and UI loading is inactive");
            bool thresholdRejected = false;
            try
            {
                _screen.SwapMaxProgress = 0.9001f;
            }
            catch (ArgumentOutOfRangeException)
            {
                thresholdRejected = true;
            }
            Check(!thresholdRejected && Mathf.Approximately(_screen.SwapMaxProgress, 0.9001f), "SwapMaxProgress accepts values in 0..1");
            _screen.SwapMaxProgress = 0.90f;
            bool negativeRejected = false;
            try
            {
                _screen.SwapMaxProgress = -0.01f;
            }
            catch (ArgumentOutOfRangeException)
            {
                negativeRejected = true;
            }
            Check(negativeRejected && Mathf.Approximately(_screen.SwapMaxProgress, 0.90f), "SwapMaxProgress rejects values below 0");
            bool aboveRejected = false;
            try
            {
                _screen.SwapMaxProgress = 1.01f;
            }
            catch (ArgumentOutOfRangeException)
            {
                aboveRejected = true;
            }
            Check(aboveRejected && Mathf.Approximately(_screen.SwapMaxProgress, 0.90f), "SwapMaxProgress rejects values above 1");

            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            Check(_screen.IsVisible, "Begin (default public path): visible");
            Check(_screen.LoadingCamera.enabled && _ui.IsLoadingActive && _ui.AttachedCamera == _screen.LoadingCamera,
                "Begin: loading camera on, UI loading active, UI camera attached to loading camera");
            Check(_ui.Camera.cullingMask == UiManager.LoadingCameraMask && _ui.IsSceneCameraMuted,
                "Begin: UI camera renders LoadingUI + Notice, scene camera muted but still enabled");
            Check(GameInput.IsBlocked && GameInput.BlockCount == blocksBefore + 1,
                "Begin: one gameplay input block request added");
            Check(_screen.Progress.Value == 0f && _screen.DisplayedValue == 0f && _screen.Message == null
                  && _screen.IsBarVisible && !_screen.IsPrompting && !_screen.InterfaceHost.State.Ending,
                "Begin: reset progress/displayed/message/prompt/bar and not ending");

            _screen.Progress.Range(0f, 1f, "stage A").Report(0.5f);
            await WaitUntil(() => _screen.DisplayedValue > 0.05f, 2f);
            Check(_screen.DisplayedValue > 0.05f && _screen.DisplayedValue <= 0.5f + 0.001f,
                "Update smooths DisplayedValue toward Progress.Value without overshooting");
            LoadingInterfaceState state = _screen.InterfaceHost.State;
            Check(state.IsVisible && state.ProgressValue == 0.5f && state.Stage == "stage A" && !state.Ending
                  && state.DisplayedProgress == _screen.DisplayedValue && state.BarVisible,
                "host state snapshot carries visible/progress/stage/displayed/bar/ending");
            _screen.Begin();
            Check(_screen.IsVisible && _screen.Progress.Value == 0.5f,
                "second Begin while visible without message keeps the current progress");

            UniTask endTask = _screen.EndAsync();
            Check(_screen.InterfaceHost.State.Ending && _screen.IsVisible,
                "EndAsync sets Ending while waiting for the progress bar");
            await endTask;
            Check(!_screen.IsVisible && !_screen.InterfaceHost.State.Ending,
                "EndAsync hides and clears Ending");
            Check(!_screen.LoadingCamera.enabled && !_ui.IsLoadingActive && !_ui.IsSceneCameraMuted,
                "EndAsync: loading camera off, UI loading inactive, scene camera unmuted");
            Check(!GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "EndAsync: gameplay input block released");
            Check(_ui.AttachedCamera == _ui.SceneCamera && _ui.Camera.cullingMask == UiManager.NormalCameraMask,
                "EndAsync: UI camera reattached to scene camera with normal mask");
        }

        async UniTask HideAndShowMessage()
        {
            Debug.Log(Tag + " -- HideAndShowMessage");
            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f).Report(0.3f);
            await UniTask.Yield();
            _screen.Hide();
            Check(!_screen.IsVisible && !_screen.LoadingCamera.enabled && !_ui.IsLoadingActive && !GameInput.IsBlocked
                  && GameInput.BlockCount == blocksBefore,
                "Hide from visible hides and restores camera/UI/input");
            _screen.ShowMessage("message A");
            Check(_screen.IsVisible && _screen.Message == "message A" && !_screen.IsBarVisible && !_screen.IsPrompting,
                "ShowMessage from hidden shows the message and hides the progress bar");
            Check(_screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked,
                "ShowMessage restores loading camera, UI loading and input block");
            _screen.Begin();
            Check(_screen.IsVisible && _screen.Message == null && _screen.IsBarVisible
                  && _screen.Progress.Value == 0f && _screen.DisplayedValue == 0f,
                "Begin while visible with message and no prompt resets progress/message/bar");
            _screen.Hide();
            Check(!_screen.IsVisible && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "Hide after reset restores input");
            await UniTask.CompletedTask;
        }

        async UniTask PromptContract()
        {
            Debug.Log(Tag + " -- PromptContract");
            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            UniTask<int> twoTask = _screen.ChooseAsync("prompt msg", "First", "Second", false);
            Check(_screen.IsPrompting && _screen.Message == "prompt msg" && _screen.PromptButtonText == "First"
                  && _screen.SecondaryButtonText == "Second" && _screen.IsBarVisible,
                "two-button prompt public properties");
            LoadingInterfaceState state = _screen.InterfaceHost.State;
            Check(state.PromptVisible && state.PromptAwaiting && state.PromptMessage == "prompt msg"
                  && state.PromptFirstButton == "First" && state.PromptSecondButton == "Second" && state.BarVisible,
                "host state snapshot carries prompt fields");
            _screen.ClickPromptButton(1);
            int choice = await twoTask;
            Check(choice == 1 && !_screen.IsPrompting && _screen.Message == null && _screen.PromptButtonText == null
                  && _screen.SecondaryButtonText == null && _screen.IsBarVisible,
                "second button resolves choice and clears prompt, bar restored");

            UniTask singleTask = _screen.PromptAsync("single", "OK");
            Check(_screen.IsPrompting && _screen.PromptButtonText == "OK" && _screen.SecondaryButtonText == null,
                "single-button prompt properties");
            string button1Error = null;
            try
            {
                _screen.ClickPromptButton(1);
            }
            catch (InvalidOperationException e)
            {
                button1Error = e.Message;
            }
            Check(button1Error == "Prompt button 1 is not showing.", "missing second button throws original error text");
            string button2Error = null;
            try
            {
                _screen.ClickPromptButton(2);
            }
            catch (InvalidOperationException e)
            {
                button2Error = e.Message;
            }
            Check(button2Error == "Prompt button 2 is not showing.", "out-of-range index on single-button prompt throws original error text");
            _screen.ClickPromptButton(0);
            await singleTask;
            Check(!_screen.IsPrompting, "first button resolves single-button prompt");
            string noPromptError = null;
            try
            {
                _screen.ClickPromptButton(0);
            }
            catch (InvalidOperationException e)
            {
                noPromptError = e.Message;
            }
            Check(noPromptError == "No prompt is showing.", "click without prompt throws original error text");

            UniTask<int> hideBarTask = _screen.ChooseAsync("hide", "Go", null, true);
            Check(_screen.IsPrompting && !_screen.IsBarVisible && _screen.SecondaryButtonText == null,
                "hideBar prompt hides the progress bar");
            _screen.ClickPromptButton(0);
            int hideChoice = await hideBarTask;
            Check(hideChoice == 0 && !_screen.IsPrompting && _screen.IsBarVisible && _screen.SecondaryButtonText == null,
                "hideBar prompt restores the progress bar on close");

            UniTask<int> rangeTask = _screen.ChooseAsync("range", "Alpha", "Beta", false);
            _screen.ClickPromptButton(2);
            int rangeChoice = await rangeTask;
            Check(rangeChoice == 1 && !_screen.IsPrompting,
                "non-zero out-of-range index resolves through the second button like the base implementation");

            UniTask<int> twoHideTask = _screen.ChooseAsync("two hide", "Alpha", "Beta", true);
            Check(_screen.IsPrompting && !_screen.IsBarVisible && _screen.PromptButtonText == "Alpha"
                  && _screen.SecondaryButtonText == "Beta",
                "two-button hideBar prompt matrix shows both buttons and hides the progress bar");
            _screen.ClickPromptButton(1);
            int twoHideChoice = await twoHideTask;
            Check(twoHideChoice == 1 && !_screen.IsPrompting && _screen.IsBarVisible,
                "two-button hideBar prompt resolves the second button and restores the bar");

            UniTask<int> oldPromptTask = _screen.ChooseAsync("old prompt", "OldFirst", "OldSecond", false);
            Check(_screen.IsPrompting && _screen.IsBarVisible, "superseded prompt setup keeps the bar visible");
            UniTask<int> newPromptTask = _screen.ChooseAsync("new prompt", "NewFirst", "NewSecond", true);
            bool oldPromptCancelled = false;
            try
            {
                await oldPromptTask;
            }
            catch (OperationCanceledException)
            {
                oldPromptCancelled = true;
            }
            Check(oldPromptCancelled && _screen.IsPrompting && _screen.Message == "new prompt"
                  && _screen.PromptButtonText == "NewFirst" && _screen.SecondaryButtonText == "NewSecond"
                  && !_screen.IsBarVisible && _screen.InterfaceHost.State.PromptMessage == "new prompt"
                  && !_screen.InterfaceHost.State.BarVisible,
                "a new prompt cancels the old one and keeps the new prompt/bar state");
            _screen.ClickPromptButton(1);
            int newPromptChoice = await newPromptTask;
            Check(newPromptChoice == 1 && !_screen.IsPrompting && _screen.IsBarVisible,
                "the superseding prompt resolves through its own button and restores the bar");

            using (var timeoutCts = new System.Threading.CancellationTokenSource())
            {
                timeoutCts.CancelAfter(80);
                UniTask<int> timeoutTask = _screen.ChooseAsync("timeout prompt", "TimeoutA", "TimeoutB", true, timeoutCts.Token);
                bool timeoutSetup = _screen.IsPrompting && !_screen.IsBarVisible && _screen.Message == "timeout prompt";
                float deadline = Time.unscaledTime + 2f;
                while (timeoutTask.Status == UniTaskStatus.Pending && Time.unscaledTime < deadline)
                    await UniTask.Yield();
                bool timeoutCancelled = false;
                if (timeoutTask.Status != UniTaskStatus.Pending)
                {
                    try
                    {
                        await timeoutTask;
                    }
                    catch (OperationCanceledException)
                    {
                        timeoutCancelled = true;
                    }
                }
                Check(timeoutSetup && timeoutCancelled && !_screen.IsPrompting && _screen.IsBarVisible
                      && _screen.Message == null && _screen.PromptButtonText == null && _screen.SecondaryButtonText == null,
                    "prompt timeout (CancelAfter) throws OperationCanceledException, clears prompt and restores the bar");
            }

            using (var cts = new System.Threading.CancellationTokenSource())
            {
                UniTask cancelledTask = _screen.PromptAsync("cancel", "OK", cts.Token);
                Check(_screen.IsPrompting, "cancel test: prompt showing");
                cts.Cancel();
                bool cancelled = false;
                try
                {
                    await cancelledTask;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Check(cancelled && !_screen.IsPrompting && _screen.IsBarVisible && _screen.Message == null,
                    "cancelled prompt throws and clears prompt while restoring the bar");
            }
            await _screen.EndAsync();
            Check(!_screen.IsVisible && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "prompt tests end hidden with input restored");
        }

        async UniTask SetShownSplit()
        {
            Debug.Log(Tag + " -- SetShownSplit");
            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f).Report(0.2f);
            _screen.SetShown(false);
            Check(_screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive
                  && _ui.AttachedCamera == _screen.LoadingCamera && _ui.Camera.cullingMask == UiManager.LoadingCameraMask
                  && _ui.IsSceneCameraMuted && GameInput.IsBlocked && GameInput.BlockCount == blocksBefore + 1,
                "SetShown(false) keeps IsVisible, loading camera, camera mask, input block and UI loading active");
            float before = _screen.DisplayedValue;
            await WaitUntil(() => _screen.DisplayedValue > before + 0.001f, 2f);
            Check(_screen.DisplayedValue > before, "DisplayedValue keeps advancing after SetShown(false)");
            _screen.SetShown(true);
            Check(_screen.IsVisible && _screen.InterfaceHost.State.IsVisible, "SetShown(true) keeps loading visible");
            await _screen.EndAsync();
            Check(!_screen.IsVisible && !_screen.LoadingCamera.enabled && !_ui.IsLoadingActive && !GameInput.IsBlocked
                  && GameInput.BlockCount == blocksBefore,
                "EndAsync after SetShown(false) still hides and restores camera/UI/input");
        }

        async UniTask FormalActiveFacade()
        {
            Debug.Log(Tag + " -- FormalActiveFacade");
            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            _screen.Progress.Range(0f, 1f, "formal stage").Report(0.2f);
            await WaitUntil(() => _screen.DisplayedValue > 0.02f, 2f);
            GameObject go = CreateWindow("FormalWindowA", 0);
            TestLoadingInterfaceWindow win = go.GetComponent<TestLoadingInterfaceWindow>();
            _screen.InterfaceHost.PresentWindow(win, "TestFormal");
            Check(_screen.ActiveInterfaceId == "TestFormal" && _screen.InterfaceSwapCount == 1 && _screen.IsVisible,
                "PresentWindow switches active interface while visible");
            Check(_screen.LoadingCamera.enabled && _ui.IsLoadingActive && _ui.AttachedCamera == _screen.LoadingCamera
                  && _ui.Camera.cullingMask == UiManager.LoadingCameraMask && _ui.IsSceneCameraMuted,
                "formal active: loading camera, UI camera mask and scene mute stay active");
            Check(GameInput.IsBlocked && GameInput.BlockCount == blocksBefore + 1,
                "formal active: gameplay input stays blocked");
            Check(go.activeSelf && _ui.HasLoadingWindow && _ui.LoadingWindowRoot == go,
                "formal active: window is active in the UiManager loading slot");
            Canvas canvas = go.GetComponent<Canvas>();
            Check(canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera == _ui.Camera
                  && canvas.sortingOrder == UiManager.LoadingInterfaceSorting && canvas.gameObject.layer == UiManager.LoadingUiLayer,
                "formal active: canvas bound to LoadingUI layer at 30001+");
            Check(win.ApplyCount > 0 && win.LastState.IsVisible && Mathf.Approximately(win.LastState.ProgressValue, 0.2f)
                  && Mathf.Approximately(win.LastState.DisplayedProgress, _screen.DisplayedValue),
                "formal active: window received full state snapshot");

            float before = _screen.DisplayedValue;
            await WaitUntil(() => _screen.DisplayedValue > before + 0.001f, 2f);
            await UniTask.Yield();
            Check(win.LastState.DisplayedProgress > before,
                "formal active: window state follows smoothed displayed progress");

            _screen.ShowMessage("formal message");
            Check(_screen.IsVisible && _screen.Message == "formal message" && !_screen.IsBarVisible,
                "formal active: public properties reflect message/bar state");
            Check(win.LastState.Message == "formal message" && !win.LastState.BarVisible,
                "formal active: window received message and bar state");

            UniTask<int> choose = _screen.ChooseAsync("formal prompt", "Yes", "No", false);
            Check(_screen.IsPrompting && _screen.Message == "formal prompt" && _screen.PromptButtonText == "Yes"
                  && _screen.SecondaryButtonText == "No" && _screen.IsBarVisible,
                "formal active: public prompt properties");
            Check(win.LastState.PromptVisible && win.LastState.PromptAwaiting && win.LastState.PromptMessage == "formal prompt"
                  && win.LastState.PromptFirstButton == "Yes" && win.LastState.PromptSecondButton == "No" && win.LastState.BarVisible,
                "formal active: window received prompt fields");
            _screen.ClickPromptButton(1);
            int choice = await choose;
            Check(choice == 1 && !_screen.IsPrompting && !win.LastState.PromptVisible && win.LastState.Message == null
                  && win.LastState.BarVisible,
                "formal active: ClickPromptButton works and clears prompt on the window");

            UniTask<int> choose2 = _screen.ChooseAsync("from window", "Only", null, false);
            Check(win.LastState.PromptVisible && win.LastState.PromptSecondButton == null,
                "formal active: window received single-button prompt");
            win.ClickPrompt(0);
            int choice2 = await choose2;
            Check(choice2 == 0 && !_screen.IsPrompting && win.LastPromptClicked == 0,
                "formal active: window button callback resolves the host prompt");

            _screen.Progress.Range(0f, 1f).Report(0.4f);
            UniTask endTask = _screen.EndAsync();
            Check(_screen.InterfaceHost.State.Ending, "formal active: EndAsync marks Ending");
            await endTask;
            Check(!_screen.IsVisible && !_screen.InterfaceHost.State.Ending && !_screen.LoadingCamera.enabled
                  && !_ui.IsLoadingActive && !_ui.IsSceneCameraMuted && !GameInput.IsBlocked
                  && GameInput.BlockCount == blocksBefore,
                "EndAsync while formal active hides and restores camera/UI/input");
            Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && !_ui.HasLoadingWindow
                  && !go.activeSelf && win.HiddenCount >= 1,
                "EndAsync while formal active closes the window slot and restores public interface");
            Check(_screen.Message == null && !_screen.IsBarVisible && !_screen.IsPrompting,
                "hidden public message/bar/prompt properties are gated");
        }

        async UniTask HideWhileFormal()
        {
            Debug.Log(Tag + " -- HideWhileFormal");
            int blocksBefore = GameInput.BlockCount;
            _screen.Begin();
            GameObject go = CreateWindow("FormalWindowB", 0);
            TestLoadingInterfaceWindow win = go.GetComponent<TestLoadingInterfaceWindow>();
            _screen.InterfaceHost.PresentWindow(win, "TestFormal");
            Check(_screen.ActiveInterfaceId == "TestFormal" && _ui.HasLoadingWindow, "formal window active before Hide");
            _screen.Hide();
            Check(!_screen.IsVisible && !_screen.LoadingCamera.enabled && !_ui.IsLoadingActive && !_ui.IsSceneCameraMuted
                  && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "Hide while formal active restores camera/UI/input");
            Check(!_ui.HasLoadingWindow && !go.activeSelf && win.HiddenCount >= 1
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                "Hide while formal active closes slot, deactivates window and restores public interface");
            await UniTask.CompletedTask;
        }

        async UniTask ExternalWindowLoss()
        {
            Debug.Log(Tag + " -- ExternalWindowLoss");
            int blocksBefore = GameInput.BlockCount;
            int errorsBefore = LoadingErrorCount;
            int swapsBefore = _screen.InterfaceSwapCount;
            _screen.Begin();
            GameObject go = CreateWindow("FormalWindowLost", 0);
            TestLoadingInterfaceWindow win = go.GetComponent<TestLoadingInterfaceWindow>();
            _screen.InterfaceHost.PresentWindow(win, "TestFormal");
            Check(_ui.HasLoadingWindow && go.activeSelf, "external loss: window in slot before deactivate");
            int beforeDeactivateErrors = LoadingErrorCount;
            go.SetActive(false);
            Check(!_ui.HasLoadingWindow && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                "external deactivate clears slot and falls back to public");
            Check(_screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked
                  && GameInput.BlockCount == blocksBefore + 1,
                "external deactivate keeps loading visible with camera/input/UI loading on public");
            Check(LoadingErrorCount == beforeDeactivateErrors + 1 && LastLoadingError().Contains("destroyed or deactivated outside"),
                "external deactivate logs one [Loading] error");
            Check(_screen.LastInterfaceFallback == "TestFormal" && _screen.InterfaceSwapCount == swapsBefore + 2,
                "external deactivate records LastInterfaceFallback and swap count");
            _screen.Hide();
            Check(!_screen.IsVisible && !_ui.IsLoadingActive && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "external deactivate: hide afterwards restores state");

            _screen.Begin();
            GameObject go2 = CreateWindow("FormalWindowDestroyed", 0);
            TestLoadingInterfaceWindow win2 = go2.GetComponent<TestLoadingInterfaceWindow>();
            _screen.InterfaceHost.PresentWindow(win2, "TestFormal");
            Check(_ui.HasLoadingWindow && go2.activeSelf, "external destroy: second window in slot before destroy");
            int beforeDestroyErrors = LoadingErrorCount;
            Destroy(go2);
            await WaitUntil(() => !_ui.HasLoadingWindow, 2f);
            await UniTask.Yield();
            Check(!_ui.HasLoadingWindow && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked,
                "external destroy clears slot and falls back to public while visible");
            Check(LoadingErrorCount == beforeDestroyErrors + 1 && LastLoadingError().Contains("destroyed or deactivated outside"),
                "external destroy logs one [Loading] error");
            Check(_screen.LastInterfaceFallback == "TestFormal", "external destroy records LastInterfaceFallback");
            _screen.Hide();
            Check(!_screen.IsVisible && !_ui.IsLoadingActive && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                "external destroy: hide afterwards restores state");
            Check(LoadingErrorCount == errorsBefore + 2, "external loss tests produced exactly two expected errors");
        }

        async UniTask ApplyStateFailureFallback()
        {
            Debug.Log(Tag + " -- ApplyStateFailureFallback");
            bool devBefore = DevMode.Enabled;
            DevMode.Enabled = false;
            try
            {
                int blocksBefore = GameInput.BlockCount;
                _screen.Begin();
                GameObject go = CreateWindow("FormalBadWindow", 0, true);
                TestLoadingInterfaceWindow win = go.GetComponent<TestLoadingInterfaceWindow>();
                int errorsBefore = LoadingErrorCount;
                _screen.InterfaceHost.PresentWindow(win, "TestBadInterface");
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.LastInterfaceFallback == "TestBadInterface",
                    "ApplyState failure falls back to FrameworkPublic and records LastInterfaceFallback");
                Check(LoadingErrorCount == errorsBefore + 1
                      && LastLoadingError().Contains("Failed to use loading interface 'TestBadInterface'"),
                    "ApplyState failure logs one [Loading] error");
                Check(_screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive
                      && _ui.AttachedCamera == _screen.LoadingCamera && _ui.IsSceneCameraMuted && GameInput.IsBlocked,
                    "ApplyState failure keeps loading visible on the public interface");
                Check(!_ui.HasLoadingWindow && !go.activeSelf, "ApplyState failure closes slot and deactivates window");
                _screen.Hide();
                Check(!_screen.IsVisible && !GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                    "ApplyState failure: hide restores state");
            }
            finally
            {
                DevMode.Enabled = devBefore;
            }
            await UniTask.CompletedTask;
        }

        async UniTask RemoteViewCoexist()
        {
            Debug.Log(Tag + " -- RemoteViewCoexist");
            JunoFramework.Core.Assets.AssetScope scope = Services.Assets.CreateScope("LoadingInterfaceRuntimeTest");
            GameObject testPrefab = null;
            try
            {
                testPrefab = await scope.LoadAsync<GameObject>(AssetKeys.Test_TestLoadingView);
                GameObject original = _screen.RemoteViewPrefab;

                _screen.Begin();
                GameObject go1 = CreateWindow("FormalWindowRemote1", 0);
                _screen.InterfaceHost.PresentWindow(go1.GetComponent<TestLoadingInterfaceWindow>(), "TestFormal");
                LoadingView current1 = _screen.CurrentView;
                _screen.SetRemoteView(testPrefab, true);
                Check(_screen.HasPendingView && !_screen.IsSwappingView && _screen.RemoteViewPrefab == testPrefab
                      && _screen.CurrentView == current1,
                    "SetRemoteView(crossfade) while formal visible stores pending without crossfade");
                await UniTask.DelayFrame(2);
                Check(!_screen.IsSwappingView && _screen.HasPendingView && _screen.CurrentView == current1,
                    "pending remote view stays pending while formal interface is active");
                await _screen.PrepareSceneAsync("Test/UnmappedSceneForRemote");
                Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                    "PrepareScene unmapped returns to FrameworkPublic");
                Check(!_screen.HasPendingView && _screen.CurrentView != current1 && _screen.CurrentView != null
                      && _screen.CurrentView.name.StartsWith("TestLoadingView") && _screen.IsRemoteViewInUse,
                    "pending remote view is applied when returning to public");
                Check(_screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive && GameInput.IsBlocked,
                    "returning to public keeps loading visible/camera/input");
                _screen.Hide();
                await RestoreRemoteView(original);
                await UniTask.Yield();

                _screen.Begin();
                LoadingView current2 = _screen.CurrentView;
                GameObject go2 = CreateWindow("FormalWindowRemote2", 0);
                _screen.InterfaceHost.PresentWindow(go2.GetComponent<TestLoadingInterfaceWindow>(), "TestFormal");
                _screen.SetRemoteView(testPrefab, false);
                Check(_screen.HasPendingView && !_screen.IsSwappingView && _screen.CurrentView == current2,
                    "SetRemoteView(false) while formal visible stores pending");
                await _screen.PrepareSceneAsync("Test/UnmappedSceneForRemote");
                Check(!_screen.HasPendingView && _screen.CurrentView != current2 && _screen.IsRemoteViewInUse
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic,
                    "order two: pending remote view applied on return to public");
                _screen.Hide();
                await RestoreRemoteView(original);
                await UniTask.Yield();

                GameObject go3 = CreateWindow("FormalWindowRemote3", 0);
                TestLoadingInterfaceWindow win3 = go3.GetComponent<TestLoadingInterfaceWindow>();
                _screen.InterfaceHost.PresentWindow(win3, "TestFormal");
                Check(!_screen.IsVisible && _screen.ActiveInterfaceId == "TestFormal" && !go3.activeSelf,
                    "hidden PresentWindow prepares the formal target without showing it");
                LoadingView current3 = _screen.CurrentView;
                _screen.SetRemoteView(testPrefab, true);
                Check(!_screen.HasPendingView && _screen.CurrentView != current3 && _screen.IsRemoteViewInUse
                      && !_screen.IsSwappingView,
                    "SetRemoteView while hidden applies immediately even with a prepared formal target");
                _screen.Begin();
                Check(_screen.IsVisible && go3.activeSelf && _ui.HasLoadingWindow
                      && _screen.ActiveInterfaceId == "TestFormal" && _screen.LoadingCamera.enabled
                      && _ui.IsLoadingActive && GameInput.IsBlocked && win3.LastState.IsVisible,
                    "Begin activates the prepared formal window with loading camera/input/UI state");
                await _screen.PrepareSceneAsync("Test/UnmappedSceneForRemote");
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && _screen.IsVisible
                      && !_ui.HasLoadingWindow,
                    "PrepareScene unmapped switches a prepared formal target back to public");
                _screen.Hide();
                await RestoreRemoteView(original);
                await UniTask.Yield();

                _screen.Begin();
                GameObject go4 = CreateWindow("FormalWindowRemote4", 0);
                TestLoadingInterfaceWindow win4 = go4.GetComponent<TestLoadingInterfaceWindow>();
                _screen.InterfaceHost.PresentWindow(win4, "TestFormal");
                _screen.UseDefaultView();
                Check(!_screen.IsRemoteViewInUse && !_screen.HasPendingView && _screen.RemoteViewPrefab == null
                      && _screen.CurrentView != null,
                    "UseDefaultView while formal updates public adapter selection without throwing");
                Check(_screen.IsVisible && go4.activeSelf && _ui.HasLoadingWindow
                      && _screen.ActiveInterfaceId == "TestFormal" && _screen.LoadingCamera.enabled
                      && _ui.IsLoadingActive && GameInput.IsBlocked,
                    "UseDefaultView keeps the formal window and loading state intact");
                _screen.Hide();
                await RestoreRemoteView(original);
                await UniTask.Yield();

                _screen.Begin();
                LoadingView crossfadeOldView = _screen.CurrentView;
                Vector3 cameraPosition = _screen.LoadingCamera.transform.position;
                Quaternion cameraRotation = _screen.LoadingCamera.transform.rotation;
                float cameraFieldOfView = _screen.LoadingCamera.fieldOfView;
                Color cameraBackground = _screen.LoadingCamera.backgroundColor;
                _screen.SetRemoteView(testPrefab, true);
                Check(_screen.IsSwappingView && _screen.CurrentView == crossfadeOldView && !_screen.HasPendingView,
                    "public crossfade starts while the public interface is active");
                GameObject go5 = CreateWindow("FormalWindowCrossfade", 0);
                TestLoadingInterfaceWindow win5 = go5.GetComponent<TestLoadingInterfaceWindow>();
                _screen.InterfaceHost.PresentWindow(win5, "TestFormal");
                Check(!_screen.IsSwappingView && _screen.HasPendingView && _screen.RemoteViewPrefab == testPrefab
                      && _screen.CurrentView == crossfadeOldView,
                    "formal activation cancels in-flight public crossfade and defers the view as pending");
                Check(_screen.IsVisible && go5.activeSelf && _ui.HasLoadingWindow && _screen.LoadingCamera.enabled
                      && _ui.IsLoadingActive && GameInput.IsBlocked && !win5.SawNonZeroFadeAlpha
                      && win5.LastState.FadeAlpha == 0f,
                    "formal activation after in-flight crossfade keeps loading state and receives zero fade alpha");
                Check(CameraMatches(_screen.LoadingCamera, cameraPosition, cameraRotation, cameraFieldOfView, cameraBackground),
                    "formal activation after in-flight crossfade leaves the loading camera unchanged");
                float crossfadeUntil = Time.unscaledTime + 0.3f;
                while (Time.unscaledTime < crossfadeUntil) await UniTask.Yield();
                Check(!_screen.IsSwappingView && _screen.HasPendingView && _screen.CurrentView == crossfadeOldView,
                    "cancelled crossfade does not apply the view later while formal is active");
                Check(!win5.SawNonZeroFadeAlpha && win5.LastState.FadeAlpha == 0f,
                    "cancelled crossfade never broadcasts a non-zero fade alpha to the formal window");
                Check(CameraMatches(_screen.LoadingCamera, cameraPosition, cameraRotation, cameraFieldOfView, cameraBackground),
                    "cancelled crossfade never modifies the loading camera while formal is active");
                await _screen.PrepareSceneAsync("Test/UnmappedSceneForRemote");
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && _screen.IsVisible
                      && !_screen.HasPendingView && _screen.CurrentView != crossfadeOldView && _screen.CurrentView != null
                      && _screen.CurrentView.name.StartsWith("TestLoadingView") && _screen.IsRemoteViewInUse,
                    "returning to public applies the deferred view after a cancelled crossfade");
                _screen.Hide();
                await RestoreRemoteView(original);
                await UniTask.Yield();
                if (original != null)
                    Check(_screen.RemoteViewPrefab == original, "original remote view restored after coexistence tests");
            }
            finally
            {
                if (testPrefab != null && _screen != null && !_screen.IsVisible && _screen.RemoteViewPrefab == testPrefab)
                    _screen.UseDefaultView();
                scope.Dispose();
            }
        }

        async UniTask RestoreRemoteView(GameObject original)
        {
            if (_screen.IsVisible) _screen.Hide();
            if (original != null) _screen.SetRemoteView(original, false);
            else _screen.UseDefaultView();
            await UniTask.Yield();
        }

        async UniTask UiManagerSlot()
        {
            Debug.Log(Tag + " -- UiManagerSlot");
            GameObject root1 = CreateWindow("SlotRoot1", 0);
            var cb1 = new SlotCallbacks();
            _ui.OpenLoadingWindow(root1, cb1);
            Check(_ui.HasLoadingWindow && _ui.LoadingWindowRoot == root1, "OpenLoadingWindow takes the slot");
            Canvas canvas1 = root1.GetComponent<Canvas>();
            Check(canvas1.renderMode == RenderMode.ScreenSpaceCamera && canvas1.worldCamera == _ui.Camera
                  && canvas1.sortingOrder == UiManager.LoadingInterfaceSorting
                  && canvas1.gameObject.layer == UiManager.LoadingUiLayer,
                "slot binds canvas to UI camera on LoadingUI layer at 30001");
            _ui.ReplaceLoadingWindow(root1, cb1);
            Check(canvas1.sortingOrder == UiManager.LoadingInterfaceSorting,
                "rebinding the same window keeps its sorting order inside the reserved range");

            _ui.CloseSceneUi();
            Check(_ui.HasLoadingWindow && _ui.LoadingWindowRoot == root1,
                "CloseSceneUi does not close the loading interface window slot");

            GameObject root2 = CreateWindow("SlotRoot2", 7);
            var cb2 = new SlotCallbacks();
            _ui.ReplaceLoadingWindow(root2, cb2);
            Canvas canvas2 = root2.GetComponent<Canvas>();
            Check(_ui.HasLoadingWindow && _ui.LoadingWindowRoot == root2
                  && canvas2.sortingOrder == UiManager.LoadingInterfaceSorting + 7
                  && canvas2.gameObject.layer == UiManager.LoadingUiLayer,
                "ReplaceLoadingWindow switches the single slot and offsets sorting inside the reserved range");
            Check(!root1.activeSelf && root2.activeSelf && cb1.LostCount == 0,
                "ReplaceLoadingWindow deactivates the previous root itself without an external-loss callback");
            _ui.CloseLoadingWindow(root1);
            Check(_ui.HasLoadingWindow && _ui.LoadingWindowRoot == root2 && root2.activeSelf,
                "CloseLoadingWindow ignores a different root");
            _ui.CloseLoadingWindow(root2);
            Check(!_ui.HasLoadingWindow && _ui.LoadingWindowRoot == null && !root2.activeSelf && cb2.LostCount == 0,
                "CloseLoadingWindow clears the slot and deactivates the root");
            int lostBefore = cb2.LostCount;
            Destroy(root2);
            await UniTask.DelayFrame(2);
            Check(cb2.LostCount == lostBefore, "closed slot does not notify callbacks when the old root is destroyed");

            GameObject root3 = CreateWindow("SlotRoot3", 0);
            GameObject root4 = CreateWindow("SlotRoot4", 0);
            var cb3 = new SlotCallbacks();
            _ui.OpenLoadingWindow(root3, cb3);
            int errorsBefore = LoadingErrorCount;
            var cb4 = new SlotCallbacks();
            _ui.OpenLoadingWindow(root4, cb4);
            Check(_ui.HasLoadingWindow && _ui.LoadingWindowRoot == root3 && LoadingErrorCount == errorsBefore + 1
                  && LastLoadingError().Contains("already open"),
                "second OpenLoadingWindow is refused with one error");
            _ui.CloseLoadingWindow(root3);
            Check(!_ui.HasLoadingWindow && !root3.activeSelf, "slot cleared and root deactivated after refused open test");

            GameObject root5 = CreateWindow("SlotRoot5", 0);
            TestLoadingInterfaceWindow win5 = root5.GetComponent<TestLoadingInterfaceWindow>();
            var cb5 = new SlotCallbacks();
            _ui.OpenLoadingWindow(root5, cb5);
            errorsBefore = LoadingErrorCount;
            root5.SetActive(false);
            Check(!_ui.HasLoadingWindow && cb5.LostCount == 1 && ReferenceEquals(cb5.LostWindow, win5),
                "external deactivate notifies slot callbacks once and clears slot");
            Check(LoadingErrorCount == errorsBefore + 1 && LastLoadingError().Contains("destroyed or deactivated outside"),
                "external deactivate logs one [Loading] error");
            Destroy(root5);
            await UniTask.Yield();
            Check(cb5.LostCount == 1, "no duplicate lost notification after destroy");

            GameObject root6 = CreateWindow("SlotRoot6", 0);
            var cb6 = new SlotCallbacks();
            _ui.OpenLoadingWindow(root6, cb6);
            errorsBefore = LoadingErrorCount;
            Destroy(root6);
            await WaitUntil(() => !_ui.HasLoadingWindow, 2f);
            await UniTask.Yield();
            Check(!_ui.HasLoadingWindow && cb6.LostCount == 1,
                "external destroy notifies slot callbacks once and clears slot");
            Check(LoadingErrorCount == errorsBefore + 1 && LastLoadingError().Contains("destroyed or deactivated outside"),
                "external destroy logs one [Loading] error");
        }

        async UniTask PrepareSceneResolution()
        {
            Debug.Log(Tag + " -- PrepareSceneResolution");
            DevMode.Enabled = false;
            _screen.ResetLoadingInterfacesForTests();
            Check(LoadingInterfaceRegistry.Snapshot().IsEmpty
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.LastInterfaceFallback == null && _screen.InterfaceSwapCount == 0,
                "ResetLoadingInterfacesForTests clears registry and diagnostics");
            int errorsBefore = LoadingErrorCount;
            await _screen.PrepareSceneAsync("Test/UnmappedSceneForPrepare");
            Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                  && LoadingErrorCount == errorsBefore,
                "PrepareScene unmapped targets FrameworkPublic without errors");

            var flaky = new FlakyAssetManager(Services.Assets);
            flaky.SimulatedDownloadBytes = 4096;
            flaky.DownloadFrames = 100000; // keep the background download in flight during the resolution cases
            var testAssets = new LoadingInterfaceTestAssetManager(flaky);
            testAssets.UseDownloadSizeOverride = true;
            testAssets.DownloadSizeOverride = -1;
            JunoFramework.Core.Assets.AssetScope testScope = testAssets.CreateScope("LoadingInterfaceRuntimeContractPrepare");
            _screen.ConfigureLoadingInterfaces(testAssets, testScope);
            try
            {
                Check(LoadingInterfaceRegistry.Register("TestInterface", AssetKeys.Test_TestLoadingInterface),
                    "register test interface with a valid fixture prefab key");
                Check(LoadingInterfaceRegistry.MapScene("Test/MappedScene", "TestInterface"), "map test scene");
                errorsBefore = LoadingErrorCount;
                await _screen.PrepareSceneAsync("Test/MappedScene");
                Check(_screen.TargetInterfaceId == "TestInterface"
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && LoadingErrorCount == errorsBefore
                      && testAssets.GetDownloadSizeCalls == 1 && testAssets.DownloadCalls == 1
                      && testAssets.LoadCalls == 0,
                    "PrepareScene mapped target records the id, checks/downloads only its fixture key and keeps public until loaded");

                Check(LoadingInterfaceRegistry.MapScene("Test/UnknownScene", "MissingInterface"), "map unknown interface");
                errorsBefore = LoadingErrorCount;
                await _screen.PrepareSceneAsync("Test/UnknownScene");
                Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && LoadingErrorCount == errorsBefore + 1
                      && LastLoadingError().Contains("unknown loading interface 'MissingInterface'"),
                    "PrepareScene unknown mapped id logs one error and targets public");
                await _screen.PrepareSceneAsync("Test/UnmappedSceneForPrepare");
                Check(_screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && LoadingErrorCount == errorsBefore + 1
                      && testAssets.GetDownloadSizeCalls == 1,
                    "PrepareScene after unknown id targets public without extra errors or asset calls");

                int blocksBefore = GameInput.BlockCount;
                _screen.Begin();
                GameObject go = CreateWindow("FormalWindowPrepare", 0);
                _screen.InterfaceHost.PresentWindow(go.GetComponent<TestLoadingInterfaceWindow>(), "OtherInterface");
                await _screen.PrepareSceneAsync("Test/MappedScene");
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && _screen.IsVisible
                      && !go.activeSelf && !_ui.HasLoadingWindow && _screen.LoadingCamera.enabled && _ui.IsLoadingActive
                      && LoadingErrorCount == errorsBefore + 1 && testAssets.GetDownloadSizeCalls == 1,
                    "PrepareScene non-public target not ready switches another formal back to public without another asset call");
                _screen.Hide();
                Check(!GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                    "hide after deterministic public fallback restores input");

                _screen.Begin();
                GameObject go2 = CreateWindow("FormalWindowPrepareMatch", 0);
                _screen.InterfaceHost.PresentWindow(go2.GetComponent<TestLoadingInterfaceWindow>(), "TestInterface");
                await _screen.PrepareSceneAsync("Test/MappedScene");
                Check(_screen.ActiveInterfaceId == "TestInterface" && go2.activeSelf && _ui.HasLoadingWindow
                      && _screen.TargetInterfaceId == "TestInterface"
                      && LoadingErrorCount == errorsBefore + 1,
                    "PrepareScene keeps a matching active interface");
                _screen.Hide();
                Check(!GameInput.IsBlocked && GameInput.BlockCount == blocksBefore,
                    "hide after matching interface restores input");

                _screen.Begin();
                GameObject go3 = CreateWindow("FormalWindowReset", 0);
                _screen.InterfaceHost.PresentWindow(go3.GetComponent<TestLoadingInterfaceWindow>(), "TestInterface");
                _screen.ResetLoadingInterfacesForTests();
                Check(_screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.TargetInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && _screen.IsVisible && _screen.LoadingCamera.enabled && _ui.IsLoadingActive
                      && GameInput.IsBlocked && !_ui.HasLoadingWindow && !go3.activeSelf,
                    "ResetLoadingInterfacesForTests restores public while keeping loading state");
                _screen.Hide();
                Check(LoadingInterfaceRegistry.Snapshot().IsEmpty
                      && _screen.ActiveInterfaceId == LoadingInterfaceRegistry.FrameworkPublic
                      && LoadingErrorCount == errorsBefore + 1
                      && LastLoadingError().Contains("unknown loading interface 'MissingInterface'"),
                    "ResetLoadingInterfacesForTests clears mapping/registry; PrepareSceneResolution produced no unexpected loading failures");
            }
            finally
            {
                _screen.ResetLoadingInterfacesForTests();
                _screen.ConfigureLoadingInterfaces(Services.Assets, Services.PersistentScope);
                testScope.Dispose();
                DevMode.Enabled = _originalDevMode;
            }
        }

        GameObject CreateWindow(string name, int sortingOrder, bool throwOnApply = false)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Canvas));
            Canvas canvas = go.GetComponent<Canvas>();
            canvas.sortingOrder = sortingOrder;
            TestLoadingInterfaceWindow window = go.AddComponent<TestLoadingInterfaceWindow>();
            window.ThrowOnApply = throwOnApply;
            _createdObjects.Add(go);
            return go;
        }

        static async UniTask WaitUntil(Func<bool> condition, float timeoutSeconds)
        {
            float deadline = Time.unscaledTime + timeoutSeconds;
            while (!condition() && Time.unscaledTime < deadline)
                await UniTask.Yield();
        }

        static bool CameraMatches(Camera camera, Vector3 position, Quaternion rotation, float fieldOfView, Color background)
        {
            return camera != null
                && (camera.transform.position - position).sqrMagnitude < 1e-6f
                && Quaternion.Angle(camera.transform.rotation, rotation) < 0.01f
                && Mathf.Abs(camera.fieldOfView - fieldOfView) < 0.01f
                && Mathf.Abs(camera.backgroundColor.r - background.r) < 0.001f
                && Mathf.Abs(camera.backgroundColor.g - background.g) < 0.001f
                && Mathf.Abs(camera.backgroundColor.b - background.b) < 0.001f
                && Mathf.Abs(camera.backgroundColor.a - background.a) < 0.001f;
        }

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Assert && type != LogType.Exception) return;
            if (condition == null || condition.IndexOf("[Loading]", StringComparison.Ordinal) < 0) return;
            LoadingErrors.Add(condition);
        }

        static int LoadingErrorCount => LoadingErrors.Count;

        static string LastLoadingError() => LoadingErrors.Count > 0 ? LoadingErrors[LoadingErrors.Count - 1] : "";

        static void WriteOptionalLog()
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
                File.WriteAllText(Path.Combine(dir, "runtime.log"), string.Join("\n", Lines) + "\n", new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: 可选日志写入失败：{e.Message}");
            }
        }

        static void Check(bool ok, string message)
        {
            if (ok) _pass++;
            else _fail++;
            string line = $"{Tag} {(ok ? "PASS" : "FAIL")}: {message}";
            Lines.Add(line);
            if (ok) Debug.Log(line);
            else Debug.LogError(line);
        }
    }
}
