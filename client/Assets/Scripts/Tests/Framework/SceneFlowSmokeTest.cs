using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Dev;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 SceneFlow 组：测换场景时 Loading 的显示、旧场景的资源还掉、同时换两次被拒、加载失败的处理。
    /// 测的是 SceneLoader + SceneEntry + Loading 界面 + 开发者模式下的失败对话框。
    /// 不挂在场景里：它会切换场景、切换开发者模式。用法：从 Boot 启动、切到 SampleScene 后执行（Run Smoke Tests 会自动切）
    /// new GameObject("SceneFlowSmokeTest").AddComponent&lt;SceneFlowSmokeTest&gt;()；测试会停在 PreloadFlowTest 场景。
    /// 3a-2 起还测 SceneFlow 的程序集归属、门面 key/SceneLoader 转发和 MainAvailable 分流。
    /// 结果看 Console 里的 [SceneFlowSmokeTest] 日志。预期的额外日志：3 条 [Scene] 错误、6 条 [Preload] 错误，其余不应出现。
    /// </summary>
    public class SceneFlowSmokeTest : MonoBehaviour
    {
        const string Tag = "[SceneFlowSmokeTest]";

        const string SampleSceneKey = SmokeTestRunner.SampleSceneKey;
        const string FlowSceneKey = SmokeTestRunner.FlowSceneKey;
        const string SampleScenePath = "Assets/Scenes/Test/SampleScene.unity";

        DevOverlay _overlay;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool initialDevMode = DevMode.Enabled;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _overlay = DevOverlay.Instance;
                if (!Services.IsReady || _overlay == null || LoadingScreen.Instance == null)
                {
                    Debug.LogError("[SceneFlowSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }

                BootReachedFirstScene();
                SceneFlowFacade();
                await SceneFlowRouting();
                await SwitchReleasesOldScope();
                await ConcurrentSwitchRejected();
                await InvalidSceneThrows();
                await DevModeLoadFailureRetry();
                await DevModeLoadFailureContinue();
                await NormalModeLoadFailureContinues();
                await DevModePreloadFailureDialogs();

                Debug.Log("[SceneFlowSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[SceneFlowSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                TestSceneEntry.FailLoadTimes = 0;
                DevMode.Enabled = initialDevMode;
                Destroy(gameObject);
            }
        }

        static void BootReachedFirstScene()
        {
            Debug.Log("[SceneFlowSmokeTest] -- BootReachedFirstScene");
            Check(Bootstrap.FirstSceneKey != null && Bootstrap.EnteredFirstSceneKey == Bootstrap.FirstSceneKey,
                $"Boot entered its configured first scene through SceneLoader ({Bootstrap.EnteredFirstSceneKey ?? "none"})");
            Check(BuildSettingsScenes() == "Assets/Scenes/Boot.unity",
                $"only Boot is in Build Settings; every other scene comes from Addressables ({BuildSettingsScenes()})");
            // 之后 Run Smoke Tests 从第一个场景切到了 SampleScene。
            var entry = Services.Scenes.CurrentEntry as TestSceneEntry;
            Check(entry != null && Services.Scenes.CurrentSceneKey == SampleSceneKey && entry.gameObject.scene.name == "SampleScene"
                  && entry.HasEntered && entry.EnterCount == 1,
                "now in SampleScene (loaded by key), entered through SceneLoader; OnEnter was called once");
            if (entry == null) return;
            Check(entry.PreloadLabels.Count == 1 && entry.PreloadLabels[0] == AssetLabels.Preload_TestScene,
                $"the entry's preload labels come from the scene file in Addressables ([{string.Join(", ", entry.PreloadLabels)}])");
            Check(entry.Scope != null && !entry.Scope.IsDisposed && entry.Pool != null && entry.Pool.CountInactive == 8,
                "the scene scope is alive; LoadAsync created the pool and prewarmed 8");
            Check(!LoadingScreen.Instance.IsVisible && !Services.Scenes.IsLoading, "the loading screen is hidden after entering");
            Check(SceneItemRefs() == 2, "the scene scope holds Test/TestSceneItem twice: once from the preload, once from the pool");
        }

        /// <summary>3a-2：SceneFlow 在随包程序集、QuitFlow/LoginFlow/GameFlow 在热更程序集；门面保留框架场景 key，MainAvailable 默认 true。
        /// 离线包（JUNOFRAMEWORK_OFFLINE）没有通用主场景，OfflineGameEntry 把它置 false（3a-3a），这里按离线口径断言。</summary>
        static void SceneFlowFacade()
        {
            Debug.Log("[SceneFlowSmokeTest] -- SceneFlowFacade");
            Check(typeof(SceneFlow).Assembly.GetName().Name == "JunoFramework.Game"
                  && typeof(GameFlow).Assembly.GetName().Name == "JunoFramework.Game.Hot"
                  && typeof(QuitFlow).Assembly.GetName().Name == "JunoFramework.Game.Hot"
                  && typeof(LoginFlow).Assembly.GetName().Name == "JunoFramework.Game.Hot",
                "SceneFlow is resident (JunoFramework.Game); QuitFlow / LoginFlow / the GameFlow facade are hot (JunoFramework.Game.Hot)");
            Check(SceneFlow.MainSceneKey == FrameworkKeys.Scene_Main && SceneFlow.LoginSceneKey == FrameworkKeys.Scene_Login
                  && GameFlow.MainSceneKey == SceneFlow.MainSceneKey && GameFlow.LoginSceneKey == SceneFlow.LoginSceneKey
                  && GameFlow.IsInMain == SceneFlow.IsInMain,
                "SceneFlow uses the framework's scene keys and the facade keeps them (and IsInMain) as they were");
#if JUNOFRAMEWORK_OFFLINE
            Check(!SceneFlow.MainAvailable,
                "SceneFlow.MainAvailable is false in the offline build (no general main scene; OfflineGameEntry sets it)");
#else
            Check(SceneFlow.MainAvailable, "SceneFlow.MainAvailable defaults to true (the online run always has a main scene)");
#endif
        }

        /// <summary>3a-2：门面的 SceneLoader 钩子双向转发；换场景经 SceneFlow；MainAvailable=false 时不去加载主场景。</summary>
        static async UniTask SceneFlowRouting()
        {
            Debug.Log("[SceneFlowSmokeTest] -- SceneFlowRouting");
            var calls = new List<string>();
            Func<string, UniTask<bool>> first = key =>
            {
                calls.Add(key);
                return UniTask.FromResult(true);
            };
            Func<string, UniTask<bool>> second = key =>
            {
                calls.Add("second:" + key);
                return UniTask.FromResult(true);
            };
            try
            {
                GameFlow.SceneLoader = first;
                bool facadeForwards = ReferenceEquals(SceneFlow.SceneLoader, first);
                SceneFlow.SceneLoader = second;
                bool sceneFlowForwards = ReferenceEquals(GameFlow.SceneLoader, second);
                Check(facadeForwards && sceneFlowForwards,
                    "GameFlow.SceneLoader forwards both ways to SceneFlow.SceneLoader (the SdkSmokeTest hook still works)");

                SceneFlow.SceneLoader = first;
                calls.Clear();
                bool entered = await SceneFlow.EnterGameplayAsync("Test/FakeScene");
                bool main = await GameFlow.EnterMainAsync();
                Check(entered && main && string.Join(",", calls) == "Test/FakeScene," + SceneFlow.MainSceneKey,
                    $"EnterGameplayAsync and the facade's EnterMainAsync route through SceneFlow.SceneLoader ({string.Join(", ", calls)})");

                calls.Clear();
                SceneFlow.MainAvailable = false;
                bool refused = await SceneFlow.ReturnToMainAsync();
                Check(!refused && calls.Count == 0,
                    "with MainAvailable=false ReturnToMainAsync returns false without loading Scene_Main (the offline entry overrides the return)");
            }
            finally
            {
                SceneFlow.MainAvailable = true;
                SceneFlow.SceneLoader = null;
            }
        }

        static async UniTask SwitchReleasesOldScope()
        {
            Debug.Log("[SceneFlowSmokeTest] -- SwitchReleasesOldScope");
            var oldScope = Services.Scenes.CurrentEntry.Scope;
            var screen = LoadingScreen.Instance;
            var samples = new List<float>();
            var stages = new HashSet<string>();
            bool sawVisible = false;
            // 打包资源下（Use Existing Build、设备）SampleScene 来自它自己的 bundle；Fast Mode 下没有 bundle。
            bool sceneBundleBefore = IsSceneBundleLoaded(SampleScenePath);
            int exitsBefore = TestSceneEntry.ExitCalls;
            TestSceneEntry.ScopeAliveAtLastExit = false;

            var task = Services.Scenes.LoadAsync(FlowSceneKey);
            while (task.Status == UniTaskStatus.Pending)
            {
                samples.Add(screen.Progress.Value);
                stages.Add(screen.Progress.Stage);
                sawVisible |= screen.IsVisible;
                await UniTask.Yield();
            }
            await task;

            var entry = Services.Scenes.CurrentEntry as TestSceneEntry;
            Check(entry != null && Services.Scenes.CurrentSceneKey == FlowSceneKey && entry.gameObject.scene.name == "PreloadFlowTest"
                  && entry.HasEntered && entry.Pool != null,
                "switched to PreloadFlowTest; its entry preloaded, loaded and entered");
            Check(oldScope.IsDisposed, "the old scene's scope was released when the old scene was destroyed");
            Check(TestSceneEntry.ExitCalls == exitsBefore + 1 && TestSceneEntry.ScopeAliveAtLastExit && entry != null && !entry.HasExited,
                "the old scene's OnExit ran once before it was destroyed (its scope and pool were still alive); the new entry has not exited");
            await UniTask.NextFrame(); // 旧场景的句柄在卸载回调里释放，bundle 可能晚一帧卸载
            Check(!IsSceneBundleLoaded(SampleScenePath),
                sceneBundleBefore ? "the old scene's bundle was unloaded (Addressables released its handle when the scene was unloaded)"
                    : "Fast Mode: scenes do not come from bundles, nothing to unload");
            Check(sawVisible && !screen.IsVisible, "the loading screen was shown during the switch and hidden after it");
            Check(IsMonotonic(samples) && screen.Progress.Value == 1f, "progress never went backwards and ended at 100%");
            // 每帧采样一次；Fast Mode 下预加载可能在一帧内完成，所以 "Loading assets" 不一定采得到，只要求另外两个阶段。
            Check(stages.Contains("Loading scene") && stages.Contains("Preparing"), $"stages seen per frame: {string.Join(" → ", stages)}");
            Check(SceneItemRefs() == 2, $"no leak: only the new scene holds Test/TestSceneItem (preload + pool = 2, actual {SceneItemRefs()})");
        }

        static async UniTask ConcurrentSwitchRejected()
        {
            Debug.Log("[SceneFlowSmokeTest] -- ConcurrentSwitchRejected");
            var first = Services.Scenes.LoadAsync(FlowSceneKey);
            bool rejected = false;
            try { await Services.Scenes.LoadAsync(FlowSceneKey); }
            catch (InvalidOperationException) { rejected = true; }
            await first;
            Check(rejected, "a second switch while one is in progress throws InvalidOperationException");
            Check(((TestSceneEntry)Services.Scenes.CurrentEntry).HasEntered, "the first switch still completes");
        }

        static async UniTask InvalidSceneThrows()
        {
            Debug.Log("[SceneFlowSmokeTest] -- InvalidSceneThrows (expect no error logs)");
            var before = Services.Scenes.CurrentEntry;
            // 不存在的 key、label（它下面有场景，但它本身不是场景的 key）、普通资源的 key，都不是场景。
            string[] notScenes = { "Test/MissingScene", AssetLabels.Preload_TestScene, AssetKeys.Test_TestSceneItem };
            int threw = 0;
            bool sawVisible = false;
            foreach (var key in notScenes)
            {
                var task = Services.Scenes.LoadAsync(key);
                while (task.Status == UniTaskStatus.Pending)
                {
                    sawVisible |= LoadingScreen.Instance.IsVisible;
                    await UniTask.Yield();
                }
                try { await task; }
                catch (InvalidOperationException) { threw++; }
            }
            Check(threw == notScenes.Length && !sawVisible && !Services.Scenes.IsLoading,
                $"a missing key, a label and a non-scene asset key all throw to the caller before the loading screen shows ({threw}/{notScenes.Length})");
            Check(Services.Scenes.CurrentEntry == before && Services.Scenes.CurrentSceneKey == FlowSceneKey, "the current scene is untouched");
        }

        async UniTask DevModeLoadFailureRetry()
        {
            Debug.Log("[SceneFlowSmokeTest] -- DevModeLoadFailureRetry (expect 1 [Scene] error)");
            DevMode.Enabled = true;
            TestSceneEntry.FailLoadTimes = 1;
            var task = Services.Scenes.LoadAsync(FlowSceneKey);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);

            Check(_overlay.CurrentDialogTitle != null && _overlay.CurrentDialogTitle.StartsWith("Scene loading failed")
                  && _overlay.CurrentDialogDetails.Contains("simulated SceneEntry.LoadAsync failure"),
                "dev mode: a LoadAsync exception shows a dialog with the exception");
            Check(LoadingScreen.Instance.IsVisible && Services.Scenes.IsLoading, "the loading screen waits while the dialog is open");

            _overlay.ClickDialogButton(0); // Retry
            await task;
            var entry = (TestSceneEntry)Services.Scenes.CurrentEntry;
            Check(entry.LoadAttempts == 2 && entry.Scopes.Count == 2 && entry.Scopes[0].IsDisposed && !entry.Scopes[1].IsDisposed && entry.Pool != null,
                "Retry reruns preload + LoadAsync with a fresh scope; the failed attempt's scope is released");
            Check(entry.EnterCount == 1 && !LoadingScreen.Instance.IsVisible, "OnEnter is called once and the loading screen hides");
            Check(SceneItemRefs() == 2, $"no leak after the retry (preload + pool = 2, actual {SceneItemRefs()})");
        }

        async UniTask DevModeLoadFailureContinue()
        {
            Debug.Log("[SceneFlowSmokeTest] -- DevModeLoadFailureContinue (expect 1 [Scene] error)");
            DevMode.Enabled = true;
            TestSceneEntry.FailLoadTimes = 1;
            var task = Services.Scenes.LoadAsync(FlowSceneKey);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            _overlay.ClickDialogButton(1); // Continue
            await task;

            var entry = (TestSceneEntry)Services.Scenes.CurrentEntry;
            Check(entry.HasEntered && entry.LoadAttempts == 1 && entry.Pool == null && entry.Scope != null && !entry.Scope.IsDisposed,
                "Continue enters the scene anyway: OnEnter runs, the pool is missing, preloaded assets stay loaded");
            Check(SceneItemRefs() == 1, $"the preloaded asset is still held once, no pool reference (actual {SceneItemRefs()})");
        }

        static async UniTask NormalModeLoadFailureContinues()
        {
            Debug.Log("[SceneFlowSmokeTest] -- NormalModeLoadFailureContinues (expect 1 [Scene] error)");
            DevMode.Enabled = false;
            TestSceneEntry.FailLoadTimes = 1;
            bool sawDialog = false;
            var task = Services.Scenes.LoadAsync(FlowSceneKey);
            while (task.Status == UniTaskStatus.Pending)
            {
                sawDialog |= DevOverlay.IsDialogShowing;
                await UniTask.Yield();
            }
            await task;

            var entry = (TestSceneEntry)Services.Scenes.CurrentEntry;
            Check(!sawDialog && entry.HasEntered && entry.Pool == null && !LoadingScreen.Instance.IsVisible,
                "normal mode: no dialog, the error is only logged and the scene is entered anyway");
        }

        async UniTask DevModePreloadFailureDialogs()
        {
            Debug.Log("[SceneFlowSmokeTest] -- DevModePreloadFailureDialogs (expect 6 [Preload] errors)");
            DevMode.Enabled = true;
            var flaky = new FlakyAssetManager(Services.Assets);

            // 1) TestCube 失败一次后点 Retry 成功；TestPoolUi 一直失败，点 Skip。两个失败同一帧发生：一个显示，一个排队。
            flaky.FailKey(AssetKeys.Test_TestCube, 1);
            flaky.FailKey(AssetKeys.Test_TestPoolUi, int.MaxValue);
            var scope = flaky.CreateScope("DevPreload");
            var task = scope.PreloadAsync(AssetLabels.Preload_Test, null, SceneLoader.AskPreloadFailureAsync);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            Check(_overlay.CurrentDialogTitle.StartsWith("Preload failed") && _overlay.PendingDialogCount == 1
                  && _overlay.CurrentDialogDetails.Contains("Label: " + AssetLabels.Preload_Test),
                "dev mode: each failed preload item gets a dialog (one showing, one queued) with label / key / type");

            int answered = 0;
            while (task.Status == UniTaskStatus.Pending && answered < 10)
            {
                if (DevOverlay.IsDialogShowing)
                {
                    bool isCube = _overlay.CurrentDialogTitle.Contains(AssetKeys.Test_TestCube);
                    _overlay.ClickDialogButton(isCube ? 0 : 1); // TestCube → Retry，其余 → Skip
                    answered++;
                }
                await UniTask.Yield();
            }
            var result = await task;
            Check(result.Loaded == 4 && result.Failures.Count == 1 && result.Failures[0].Location.Key == AssetKeys.Test_TestPoolUi && answered == 2,
                $"Retry reloads TestCube, Skip drops TestPoolUi ({result})");
            scope.Dispose();

            // 2) 两个一直失败：第一个对话框点 Skip All，排队的那个自动关闭。
            flaky.ClearFailures();
            flaky.FailKey(AssetKeys.Test_TestCube, int.MaxValue);
            flaky.FailKey(AssetKeys.Test_TestPoolUi, int.MaxValue);
            scope = flaky.CreateScope("DevPreloadSkipAll");
            task = scope.PreloadAsync(AssetLabels.Preload_Test, null, SceneLoader.AskPreloadFailureAsync);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing && _overlay.PendingDialogCount == 1, 10f);
            _overlay.ClickDialogButton(2); // Skip All
            result = await task;
            Check(result.Loaded == 3 && result.Failures.Count == 2 && !DevOverlay.IsDialogShowing && _overlay.PendingDialogCount == 0,
                "Skip All skips both and closes the queued dialog");
            scope.Dispose();

            // 3) 普通模式：不弹框，直接跳过。
            DevMode.Enabled = false;
            scope = flaky.CreateScope("NormalPreload");
            bool sawDialog = false;
            task = scope.PreloadAsync(AssetLabels.Preload_Test, null, SceneLoader.AskPreloadFailureAsync);
            while (task.Status == UniTaskStatus.Pending)
            {
                sawDialog |= DevOverlay.IsDialogShowing;
                await UniTask.Yield();
            }
            result = await task;
            Check(!sawDialog && result.Failures.Count == 2 && result.Loaded == 3, "normal mode: failures are skipped without any dialog");
            scope.Dispose();

            Check(GlobalRef(AssetKeys.Test_TestCube, typeof(GameObject)) == 0 && GlobalRef(AssetKeys.Test_TestPoolUi, typeof(GameObject)) == 0,
                "no leak: after disposing the test scopes nobody holds Preload_Test assets");
        }

        static int SceneItemRefs() => GlobalRef(AssetKeys.Test_TestSceneItem, typeof(GameObject));

        /// <summary>
        /// Build Settings 里的场景（逗号分隔）。Editor 里进 Play 时，编辑器当时打开的场景会被临时算进运行时的列表
        /// （sceneCountInBuildSettings 多出一个），所以 Editor 里读 EditorBuildSettings。
        /// </summary>
        static string BuildSettingsScenes()
        {
            var paths = new List<string>();
#if UNITY_EDITOR
            foreach (var scene in UnityEditor.EditorBuildSettings.scenes)
                if (scene.enabled) paths.Add(scene.path);
#else
            for (int i = 0; i < SceneManager.sceneCountInBuildSettings; i++)
                paths.Add(SceneUtility.GetScenePathByBuildIndex(i));
#endif
            return string.Join(", ", paths);
        }

        /// <summary>有没有已加载的场景 bundle 包含这个场景。bundle 的内部名是 hash（Internal Bundle Id Mode），所以按场景路径认。</summary>
        static bool IsSceneBundleLoaded(string scenePath)
        {
            foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle.isStreamedSceneAssetBundle && Array.IndexOf(bundle.GetAllScenePaths(), scenePath) >= 0) return true;
            }
            return false;
        }

        static int GlobalRef(string key, Type type)
        {
            foreach (var info in Services.Assets.Snapshot())
            {
                if (info.Key == key && info.Type == type) return info.RefCount;
            }
            return 0;
        }

        static bool IsMonotonic(List<float> values)
        {
            for (int i = 1; i < values.Count; i++)
            {
                if (values[i] < values[i - 1]) return false;
            }
            return true;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
