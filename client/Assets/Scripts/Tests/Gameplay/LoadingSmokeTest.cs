using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Loading 组：测 Loading 画面显示时相机的切换、飘字画在它上面、远程版 Loading 的替换。
    /// 的 Loading 改造。测的是：Loading 相机和 UI 相机的切换（显示时 Loading 相机开、场景主相机开着但什么都不画、
    /// UI 相机挂在 Loading 相机上只看 LoadingUI 层和提示层；隐藏后恢复）；Loading 期间 Camera.main 能用（第 5 项补充，场景里的 CameraMainProbe）；
    /// Loading 期间的提示画在 Loading 之上（第 6 项补充 2）；
    /// 远程版表现在用；表现层的渲染层整理；显示中不换版本、下一次显示才换；启动那一次的渐变换；远程版用不了时继续用保底版。
    /// 不挂在场景里：它会切场景。用法：从 Boot 启动、进了通用主场景后执行 new GameObject("LoadingSmokeTest").AddComponent&lt;LoadingSmokeTest&gt;()
    /// （Run Smoke Tests 会自动跑）；测试结束时停在通用主场景，远程版表现换回原来的。
    /// 结果看 Console 里的 [LoadingSmokeTest] 日志。预期的额外日志：2 条 [Loading] 错误（远程版加载失败、预制体上没有 LoadingView）。
    /// </summary>
    public class LoadingSmokeTest : MonoBehaviour
    {
        const string Tag = "[LoadingSmokeTest]";

        UiManager _ui;
        LoadingScreen _screen;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool devMode = DevMode.Enabled;
            GameObject originalRemote = null;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _ui = UiManager.Instance;
                _screen = LoadingScreen.Instance;
                if (!Services.IsReady || _ui == null || _screen == null)
                {
                    Debug.LogError("[LoadingSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                if (Services.Scenes.CurrentSceneKey != AssetKeys.Scene_Main) await GameFlow.ReturnToMainAsync();
                originalRemote = _screen.RemoteViewPrefab;

                AtRest();
                RemoteViewInUse();
                await CamerasDuringSwitch();
                await NoticeAboveLoading();
                await MutedSceneCamera();
                await NoSwapWhileVisible();
                await Crossfade(originalRemote);
                await RemoteViewFailures();

                Debug.Log("[LoadingSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[LoadingSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                DevMode.Enabled = devMode;
                if (_screen != null && originalRemote != null && _screen.RemoteViewPrefab != originalRemote && !_screen.IsVisible)
                    _screen.SetRemoteView(originalRemote, false);
                Destroy(gameObject);
            }
        }

        void AtRest()
        {
            Debug.Log("[LoadingSmokeTest] -- AtRest");
            var sceneCamera = UiManager.FindMainCamera(SceneManager.GetActiveScene());
            Check(!_screen.IsVisible && !_screen.LoadingCamera.enabled && _ui.AttachedCamera == sceneCamera && sceneCamera != null && sceneCamera.enabled
                  && !_ui.IsLoadingActive,
                "while hidden: the loading camera is off, the scene's main camera renders and carries the UI camera");
            bool loadingCameraOk = _screen.LoadingCamera.TryGetComponent<UniversalAdditionalCameraData>(out var data) && data.renderType == CameraRenderType.Base
                                   && _screen.LoadingCamera.cullingMask == UiManager.LayerBit(UiManager.LoadingStageLayer);
            var lights = new List<Light>();
            foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects()) lights.AddRange(root.GetComponentsInChildren<Light>(true));
            bool lightsOk = lights.Count > 0 && lights.TrueForAll(l => (l.cullingMask & UiManager.LayerBit(UiManager.LoadingStageLayer)) == 0);
            Check(loadingCameraOk && lightsOk, "the loading camera is a URP base camera that only renders LoadingStage; scene lights do not light LoadingStage");
        }

        void RemoteViewInUse()
        {
            Debug.Log("[LoadingSmokeTest] -- RemoteViewInUse");
            // 已缓存时启动就换上了；没缓存（第一次安装、WebGL）时后台下载，之前的切场景里已经换上。
            var view = _screen.CurrentView;
            Check(_screen.IsRemoteViewInUse && _screen.RemoteViewPrefab != null && _screen.RemoteViewPrefab.name == "LoadingView" && !_screen.HasPendingView,
                $"the remote loading view is in use (boot: {Bootstrap.LastTiming})");
            if (view == null) return;

            int ui = UiManager.LoadingUiLayer;
            var canvas = view.GetComponentInChildren<Canvas>(true);
            // 远程版只剩全屏 Oriax 背景一张图（顶部牌匾/徽章/进度条装饰已移除），底部进度由随包功能界面画。
            var images = view.GetComponentsInChildren<UnityEngine.UI.Image>(true);
            bool imagesOk = images.Length == 1;
            bool hasBackground = false;
            foreach (var image in images)
            {
                if (image.sprite == null) imagesOk = false;
                else if (image.sprite.name == "LoadingBackground") hasBackground = true;
            }
            bool noTopOrnaments = true;
            foreach (var node in view.GetComponentsInChildren<Transform>(true))
            {
                var n = node.name;
                if (n == "Plaque" || n == "Emblem" || n == "InlayBack" || n == "InlayFill") noTopOrnaments = false;
            }
            bool noPlaceholders = view.GetComponentsInChildren<MeshRenderer>(true).Length == 0
                                  && view.GetComponentsInChildren<ParticleSystemRenderer>(true).Length == 0
                                  && view.GetComponentsInChildren<Light>(true).Length == 0
                                  && view.GetComponentsInChildren<LoadingSpinner>(true).Length == 0;
            Check(canvas != null && canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera == _ui.Camera && canvas.gameObject.layer == ui
                  && canvas.sortingOrder >= UiManager.LoadingViewSorting && canvas.sortingOrder < UiManager.LoadingSorting
                  && imagesOk && hasBackground && noTopOrnaments && noPlaceholders,
                "the view is sorted out: its canvas goes to LoadingUI under the loading UI, it draws only the full-screen Oriax background image (1 CC0 image, no plaque/emblem/bar nodes) and has no 3D placeholder nodes");
        }

        async UniTask CamerasDuringSwitch()
        {
            Debug.Log("[LoadingSmokeTest] -- CamerasDuringSwitch");
            int visibleFrames = 0, badFrames = 0;
            CameraMainProbe.ResetCounts();
            TestSceneEntry.CameraMainAtLastLoad = false;
            var task = Services.Scenes.LoadAsync(SmokeTestRunner.FlowSceneKey);
            while (task.Status == UniTaskStatus.Pending)
            {
                if (_screen.IsVisible)
                {
                    visibleFrames++;
                    var sceneCamera = _ui.SceneCamera;
                    // 场景主相机：开着（Camera.main 能用）但什么都不画；场景刚加载完、AdoptScene 之前的那一下旧相机已销毁（== null）。
                    bool ok = _screen.LoadingCamera.enabled && _ui.AttachedCamera == _screen.LoadingCamera
                              && _ui.Camera.cullingMask == UiManager.LoadingCameraMask
                              && (sceneCamera == null || (sceneCamera.enabled && sceneCamera.cullingMask == 0 && _ui.IsSceneCameraMuted));
                    if (!ok) badFrames++;
                }
                await UniTask.Yield();
            }
            await task;
            Check(visibleFrames > 0 && badFrames == 0,
                $"during the switch ({visibleFrames} frames): the loading camera renders, scene cameras stay on but draw nothing, the UI camera sits on the loading camera and only shows LoadingUI + notices");
            Check(CameraMainProbe.Starts > 0 && CameraMainProbe.StartsWithSceneCamera == CameraMainProbe.Starts
                  && CameraMainProbe.LoadingUpdates > 0 && CameraMainProbe.LoadingUpdatesWithSceneCamera == CameraMainProbe.LoadingUpdates
                  && TestSceneEntry.CameraMainAtLastLoad,
                $"while loading, Camera.main is the new scene's camera in Start, Update and SceneEntry.LoadAsync ({CameraMainProbe.Describe()}, LoadAsync {TestSceneEntry.CameraMainAtLastLoad})");

            var newCamera = UiManager.FindMainCamera(SceneManager.GetActiveScene());
            Check(!_screen.LoadingCamera.enabled && newCamera != null && newCamera.enabled && _ui.AttachedCamera == newCamera
                  && _ui.Camera.cullingMask == UiManager.NormalCameraMask && newCamera.cullingMask != 0 && !_ui.IsSceneCameraMuted,
                "after the switch: the loading camera is off, the new scene camera draws again and carries the UI camera again");
            await GameFlow.ReturnToMainAsync();
        }

        /// <summary>第 6 项补充 2：Loading 显示期间的提示由 UI 相机画出来，而且排在 Loading 界面之上；Loading 隐藏后还在。</summary>
        async UniTask NoticeAboveLoading()
        {
            Debug.Log("[LoadingSmokeTest] -- NoticeAboveLoading");
            const string text = "notice during loading";
            _screen.Begin();
            await UniTask.NextFrame();
            NoticeCenter.Show(text, 5f);
            Toast toast = null;
            await SmokeTest.WaitUntil(Tag, () => (toast = _ui.Find(UiManager.ToastKey) as Toast) != null && toast.VisibleTexts.Contains(text), 5f);
            var noticeCanvas = _ui.GetLayerRoot(UiLayer.Notice).GetComponent<Canvas>();
            bool drawn = _ui.IsLoadingActive && toast != null && toast.gameObject.layer == UiManager.NoticeRenderLayer
                         && (_ui.Camera.cullingMask & UiManager.LayerBit(UiManager.NoticeRenderLayer)) != 0
                         && noticeCanvas.worldCamera == _ui.Camera && noticeCanvas.sortingOrder > UiManager.LoadingSorting;
            await _screen.EndAsync();
            bool stays = toast != null && _ui.IsOpen(UiManager.ToastKey) && toast.VisibleTexts.Contains(text);
            if (toast != null) toast.Close();
            Check(drawn && stays,
                $"a notice shown while Loading is visible is drawn by the UI camera above the loading UI (sorting {noticeCanvas.sortingOrder} > {UiManager.LoadingSorting}) and stays after Loading hides");
        }

        /// <summary>Loading 显示期间场景主相机"什么都不画"，隐藏后原样还原；场景代码在这期间自己改过的值保留它的。</summary>
        async UniTask MutedSceneCamera()
        {
            Debug.Log("[LoadingSmokeTest] -- MutedSceneCamera");
            var camera = _ui.SceneCamera;
            if (camera == null || !camera.TryGetComponent<UniversalAdditionalCameraData>(out var data))
            {
                Check(false, "the main scene camera has UniversalAdditionalCameraData");
                return;
            }
            int mask = camera.cullingMask;
            var clear = camera.clearFlags;
            bool post = data.renderPostProcessing;
            // 先让三个值都不是"静音"时的值，才看得出还原了没有。
            camera.clearFlags = CameraClearFlags.Skybox;
            data.renderPostProcessing = true;
            try
            {
                _screen.Begin();
                bool muted = camera.enabled && Camera.main == camera && camera.cullingMask == 0 && camera.clearFlags == CameraClearFlags.SolidColor
                             && !data.renderPostProcessing && _ui.IsSceneCameraMuted;
                await _screen.EndAsync();
                bool restored = camera.cullingMask == mask && camera.clearFlags == CameraClearFlags.Skybox && data.renderPostProcessing && !_ui.IsSceneCameraMuted;
                Check(muted && restored, "while loading the scene camera stays on (Camera.main) but renders no layers, clears to a solid color, no post-processing; restored when hidden");

                _screen.Begin();
                camera.cullingMask = 1; // 场景代码在 Loading 期间自己改了
                await _screen.EndAsync();
                Check(camera.cullingMask == 1 && camera.clearFlags == CameraClearFlags.Skybox && data.renderPostProcessing,
                    "a value the scene changed while loading is kept, the others are restored");
            }
            finally
            {
                camera.cullingMask = mask;
                camera.clearFlags = clear;
                data.renderPostProcessing = post;
            }
        }

        async UniTask NoSwapWhileVisible()
        {
            Debug.Log("[LoadingSmokeTest] -- NoSwapWhileVisible");
            var scope = Services.Assets.CreateScope("LoadingSmokeTest");
            try
            {
                var testPrefab = await scope.LoadAsync<GameObject>(AssetKeys.Test_TestLoadingView);
                var before = _screen.CurrentView;
                _screen.Begin();
                _screen.SetRemoteView(testPrefab, false);
                bool unchanged = _screen.CurrentView == before && _screen.HasPendingView;
                await _screen.EndAsync();
                bool stillPendingWhileHidden = _screen.HasPendingView;
                _screen.Begin();
                bool applied = _screen.CurrentView != before && _screen.CurrentView.name.StartsWith("TestLoadingView") && !_screen.HasPendingView;
                await _screen.EndAsync();
                Check(unchanged && stillPendingWhileHidden && applied,
                    "a new version set while the loading screen is visible waits, and is used from the next time it shows");
            }
            finally
            {
                // 实例已经建好（在 Loading 下面），可以释放测试作用域；原来的远程版在 Crossfade 里换回来。
                scope.Dispose();
            }
        }

        async UniTask Crossfade(GameObject original)
        {
            Debug.Log("[LoadingSmokeTest] -- Crossfade");
            _screen.Begin();
            _screen.SetRemoteView(original, true);
            bool swapping = _screen.IsSwappingView;
            await SmokeTest.WaitUntil(Tag, () => !_screen.IsSwappingView, 3f);
            bool swapped = _screen.RemoteViewPrefab == original && _screen.IsRemoteViewInUse && _screen.IsVisible;
            await _screen.EndAsync();
            Check(swapping && swapped, "the boot-time swap: while visible it fades over to the new version");
        }

        async UniTask RemoteViewFailures()
        {
            Debug.Log("[LoadingSmokeTest] -- RemoteViewFailures (expect 2 [Loading] errors)");
            DevMode.Enabled = false;
            var before = _screen.CurrentView;

            var flaky = new FlakyAssetManager(Services.Assets);
            flaky.FailKey(RemoteLoadingView.Key, int.MaxValue);
            var scope = flaky.CreateScope("LoadingViewFailure");
            var status = await StartAndWaitAsync(flaky, scope, RemoteLoadingView.Key);
            scope.Dispose();
            Check(status == false && _screen.CurrentView == before,
                "a remote view that fails to load leaves the current view in place (logged as an error)");

            // 不是 Loading 表现的预制体（根节点没有 LoadingView）。
            var scope2 = Services.Assets.CreateScope("LoadingViewWrongPrefab");
            var status2 = await StartAndWaitAsync(Services.Assets, scope2, AssetKeys.Test_TestUiWindow);
            scope2.Dispose();
            Check(status2 == false && _screen.CurrentView == before && _screen.IsRemoteViewInUse,
                "a prefab without LoadingView is rejected and the current view stays (logged as an error)");
        }

        /// <summary>跑 RemoteLoadingView.StartAsync；走后台下载时等它结束。返回是否换上了（false = 用不了）。</summary>
        async UniTask<bool> StartAndWaitAsync(Core.Assets.IAssetManager assets, Core.Assets.AssetScope scope, string key)
        {
            var status = await RemoteLoadingView.StartAsync(assets, scope, _screen, default, key);
            if (status == RemoteLoadingViewStatus.Downloading)
            {
                await SmokeTest.WaitUntil(Tag, () => RemoteLoadingView.LastBackgroundDownloadSucceeded != null, 30f);
                return RemoteLoadingView.LastBackgroundDownloadSucceeded == true;
            }
            return status == RemoteLoadingViewStatus.InUse;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
