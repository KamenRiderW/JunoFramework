using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using JunoFramework.Game.Quality;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Quality 组：测画质档的切换和保存、3D 画面按档位的比例画、界面相机的结构和截屏。
    /// 说明在 docs/modules/input-camera-rendering-quality.md。测的是：
    /// - GameQuality：档位和 Quality 等级对得上；渲染比例的规则（纯函数，含接近 1 取 1）；算渲染比例不分配内存（3D 主相机每帧开画都算）；
    ///   切档后 Quality 等级、渲染管线换了，帧率和垂直同步还是 GameTime 定的（切到自带的垂直同步和 GameTime 定的不一样的那档，才看得出来），
    ///   发一次 QualityChangedEvent（切到同一档不发）；玩家选的档存档、重新套用时恢复；回到默认档；存档里的档不存在时用默认档、删掉这个存档
    ///   （预期 1 条 [Quality] 警告）；绕过入口切 Quality 等级会被改回（预期 1 条 [Quality] 错误，GameTime 不报垂直同步被改）。
    /// - 进试验场景（有 3D 内容），项目的屏幕模式和另一种模式各看一遍（测试里临时改 SystemSettings 的屏幕模式，原生手机上会转屏）：
    ///   界面相机的结构（横屏：单独的基础相机、不在主相机的栈里；竖屏，或者平台不能直接画到屏幕：叠加在主相机的栈里），用的是界面渲染器；
    ///   3D 主相机按档位的比例画（叠加时不低于下限），别的相机画的时候资源里的比例是 1，一帧画完资源里的值也改回了 1；开发者临时指定的比例生效；
    ///   截屏：画面中间是 3D（没被界面相机盖成黑的），两块颜色标记（界面，左上红、右下绿）在原来的位置；截图模糊后标记还在原来的位置（方向对）。
    /// 最后还原屏幕模式、档位、玩家存档、开发者指定的比例。结果看 Console 里的 [QualitySmokeTest] 日志。所有平台都是 17 项 PASS。
    /// </summary>
    public class QualitySmokeTest : MonoBehaviour
    {
        const string Tag = "[QualitySmokeTest]";
        const int Checks = 17; // 进不了场景时其余各项都记 FAIL，PASS + FAIL 数不变
        const float ScaleTolerance = 0.002f;

        /// <summary>测试口子：为 true 时 Setup 后先改一档、换一个渲染比例再抛异常，用来验证 finally 还还原画质设置；触发一次后自己清掉。</summary>
        internal static bool ThrowAfterSetup;

        CancellationToken _ct;
        int _checked;
        bool _stateRestored;

        int _tierBefore;
        QualitySource _sourceBefore;
        string _prefsBefore;
        float? _devScaleBefore;
        ScreenMode _modeBefore;

        readonly List<int> _events = new List<int>();
        SmokeTest.LogScope _logs;

        Camera _sceneCamera;
        GameObject _markers;
        RectTransform _red, _green;
        readonly List<string> _blurResults = new List<string>();
        bool _blurOk = true;

        // 渲染时看到的资源里的比例（自己的回调排在 GameQuality 之后）
        float _seenScene = -1f, _seenUi = -1f;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            _ct = destroyCancellationToken;
            Setup();
            try
            {
                if (ThrowAfterSetup)
                {
                    ThrowAfterSetup = false;
                    // 异常注入：先真的改一档、换一个开发者渲染比例，再抛；finally 必须把档位、渲染比例、玩家存档都还原。
                    GameQuality.SetTier(1);
                    GameQuality.DevSetRenderScale(0.5f);
                    throw new InvalidOperationException("expected test exception: QualitySmokeTest.ThrowAfterSetup");
                }
                TiersMatchLevels();
                PlanRules();
                NoAllocations();
                await SwitchTier();
                PlayerChoice();
                DefaultTier();
                await BypassRestored();
                if (await EnterSandbox())
                {
                    CreateMarkers();
                    var mode = GameScreen.Mode;
                    await StructureAndScale(mode);
                    await DevRenderScale();
                    await Capture(mode);
                    var other = mode == ScreenMode.Portrait ? ScreenMode.Landscape : ScreenMode.Portrait;
                    if (await SwitchMode(other))
                    {
                        await StructureAndScale(other);
                        await Capture(other);
                    }
                    Check(_blurOk && _blurResults.Count == 2, $"the blurred snapshot keeps the markers in place in both UI camera structures: {string.Join("; ", _blurResults)}");
                }
                for (int i = _checked; i < Checks - 1; i++) Check(false, "(skipped: the sandbox scene could not be entered)");
                await Restore();
                await ReturnToMain();
                Debug.Log($"{Tag} DONE");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                // Restore 在正常路径的 try 里（第 17 项检查跟着它）；异常/取消时到这里补一次同步还原，画质设置不会漏。
                try
                {
                    if (!_stateRestored) RestoreValues();
                }
                catch (Exception e)
                {
                    Debug.LogError($"{Tag} FAIL: restoring the quality settings failed: {e}");
                }
                Teardown();
                Destroy(gameObject);
            }
        }

        // ---- 准备和收尾 ----

        void Setup()
        {
            _tierBefore = GameQuality.Tier;
            _sourceBefore = GameQuality.Source;
            _prefsBefore = PlayerPrefs.HasKey(GameQuality.PrefsKey) ? PlayerPrefs.GetString(GameQuality.PrefsKey) : null;
            _devScaleBefore = GameQuality.DevRenderScale;
            _modeBefore = SystemSettings.Current.ScreenMode;
            EventBus.Global.Subscribe<QualityChangedEvent>(e => _events.Add(e.Tier), _ct);
            _logs = new SmokeTest.LogScope();
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        }

        void Teardown()
        {
            _logs?.Dispose();
            _logs = null;
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            if (_markers != null) Destroy(_markers);
            if (SystemSettings.Current.ScreenMode != _modeBefore) SetMode(_modeBefore);
        }

        void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (asset == null || _sceneCamera == null) return;
            var ui = UiManager.Instance;
            if (camera == _sceneCamera) _seenScene = asset.renderScale;
            else if (ui != null && camera == ui.Camera) _seenUi = asset.renderScale;
        }

        async UniTask Restore()
        {
            Debug.Log($"{Tag} -- Restore");
            if (SystemSettings.Current.ScreenMode != _modeBefore) await SwitchMode(_modeBefore);
            RestoreValues();
            await NextFrames(3);
            string prefs = PlayerPrefs.HasKey(GameQuality.PrefsKey) ? PlayerPrefs.GetString(GameQuality.PrefsKey) : null;
            var ui = UiManager.Instance;
            bool structure = ui != null && ui.UsesSeparateCamera == (UiManager.SeparateCameraBlocker == null);
            Check(GameQuality.Tier == _tierBefore && GameQuality.Source == _sourceBefore && prefs == _prefsBefore && GameQuality.DevRenderScale == _devScaleBefore
                  && SystemSettings.Current.ScreenMode == _modeBefore && GameScreen.Mode == _modeBefore && structure,
                $"restored: tier {GameQuality.TierName} ({GameQuality.Source}), saved '{prefs ?? "none"}', dev scale {GameQuality.DevRenderScale?.ToString() ?? "none"}, " +
                $"mode {GameScreen.Mode}, UI camera {(ui != null && ui.UsesSeparateCamera ? "separate" : "overlay")}");
        }

        /// <summary>同步还原档位、渲染比例和玩家存档（不等待、不打 Check）：正常路径的 Restore 和 finally 的异常路径共用，可以重复调。</summary>
        void RestoreValues()
        {
            if (_stateRestored) return;
            GameQuality.DevSetRenderScale(_devScaleBefore);
            if (_sourceBefore == QualitySource.Player) GameQuality.SetTier(_tierBefore);
            else if (_sourceBefore == QualitySource.Default) GameQuality.UseDefaultTier();
            else GameQuality.DevSetTier(_tierBefore);
            if (_prefsBefore != null) PlayerPrefs.SetString(GameQuality.PrefsKey, _prefsBefore);
            else PlayerPrefs.DeleteKey(GameQuality.PrefsKey);
            PlayerPrefs.Save();
            _stateRestored = true;
        }

        // ---- GameQuality 本身 ----

        void TiersMatchLevels()
        {
            Debug.Log($"{Tag} -- TiersMatchLevels");
            var names = QualitySettings.names;
            var tiers = GameQuality.Settings.Tiers;
            bool match = tiers != null && tiers.Length == names.Length && names.Length > 0;
            for (int i = 0; match && i < names.Length; i++) match = tiers[i] != null && tiers[i].Name == names[i] && GameQuality.TierSettings(i) == tiers[i];
            bool current = GameQuality.Tier == QualitySettings.GetQualityLevel()
                           && GraphicsSettings.currentRenderPipeline == QualitySettings.GetRenderPipelineAssetAt(GameQuality.Tier);
            bool source = GameQuality.Source == QualitySource.Dev || GameQuality.HasPlayerChoice == (GameQuality.Source == QualitySource.Player);
            Check(match && current && source && GameQuality.IndexOf(GameQuality.Settings.DefaultTier) >= 0,
                $"tiers [{string.Join(", ", names)}] match the settings; current {GameQuality.TierName} is the quality level {QualitySettings.GetQualityLevel()} " +
                $"with its pipeline {(GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "none")}; source {GameQuality.Source}; " +
                $"default {GameQuality.Settings.DefaultTier}");
        }

        void PlanRules()
        {
            Debug.Log($"{Tag} -- PlanRules");
            long phone = 1080L * 2400, uhd = 3840L * 2160;
            float capped = GameQuality.PlanRenderScale(0.7f, 1.2f, phone, 0.5f, false, 0.85f); // sqrt(1.2 / 2.592) = 0.680
            float shared = GameQuality.PlanRenderScale(0.7f, 1.2f, phone, 0.5f, true, 0.85f); // 叠加时不低于 0.85
            float floor = GameQuality.PlanRenderScale(0.85f, 2f, uhd, 0.5f, false, 0.85f); // sqrt(2 / 8.29) = 0.49 → 保底 0.5
            float low = GameQuality.PlanRenderScale(0.4f, 2f, uhd, 0.5f, false, 0.85f); // 档位本来就更低：不往上提
            float none = GameQuality.PlanRenderScale(0.85f, 0f, uhd, 0.5f, false, 0.85f); // 没有上限
            float small = GameQuality.PlanRenderScale(1f, 3.7f, phone, 0.5f, false, 0.85f); // 碰不到上限
            float nearOne = GameQuality.PlanRenderScale(1f, 3.7f, 2400L * 1600, 0.5f, false, 0.85f); // sqrt(3.7 / 3.84) = 0.98：URP 按 1 画，直接取 1
            float notNear = GameQuality.PlanRenderScale(0.94f, 0f, uhd, 0.5f, false, 0.85f); // 差 0.06：照常
            bool ok = Mathf.Abs(capped - 0.680f) < 0.002f && Mathf.Abs(shared - 0.85f) < 0.0001f && Mathf.Abs(floor - 0.5f) < 0.0001f
                      && Mathf.Abs(low - 0.4f) < 0.0001f && Mathf.Abs(none - 0.85f) < 0.0001f && Mathf.Abs(small - 1f) < 0.0001f
                      && nearOne == 1f && Mathf.Abs(notNear - 0.94f) < 0.0001f;
            Check(ok, $"render scale rules: capped {capped:F3} (0.680), shared floor {shared:F2} (0.85), minimum {floor:F2} (0.50), lower tier kept {low:F2} (0.40), " +
                      $"no cap {none:F2} (0.85), under the cap {small:F2} (1.00), within 0.05 of 1 {nearOne:F3} (1), 0.94 kept {notNear:F2}");
        }

        /// <summary>算渲染比例不分配托管内存（3D 主相机每帧开画都算一次；原来每次都新建档名的数组）。量法同 Audio3DSmokeTest。</summary>
        void NoAllocations()
        {
            Debug.Log($"{Tag} -- NoAllocations");
            var camera = GameQuality.SceneCamera;
            for (int i = 0; i < 10; i++) GameQuality.RenderScaleFor(camera); // 先把缓存建好
            const int Calls = 2000;
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int attempts = 0;
            float sum = 0f;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                long before = recorder.CurrentValue;
                for (int i = 0; i < Calls; i++) sum += GameQuality.RenderScaleFor(camera) + GameQuality.NameOf(GameQuality.Tier).Length + GameQuality.TierCount;
                allocated = recorder.CurrentValue - before;
            }
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            Check(measurable && allocated == 0 && sum > 0f,
                $"{Calls} render scale calculations (with the tier name and count) allocate no managed memory ({allocated} bytes on attempt {attempts}; " +
                $"camera '{(camera != null ? camera.name : "none")}'; the counter moves for 1000 arrays of 100 bytes {measurable})");
        }

        async UniTask SwitchTier()
        {
            Debug.Log($"{Tag} -- SwitchTier");
            // 切到一档"Quality 等级自带的垂直同步和 GameTime 定的不一样"的：切过去以后还是 GameTime 的值，才说明是 GameTime 重设的
            // （比如安卓上 GameTime 定 0，低档自带的也是 0，切到低档看不出来）。每一级自带的值：绕过入口切过去看一眼、同一帧里马上改回（Watch 看不到）。
            int current = GameQuality.Tier, gameTimeVSync = GameTime.AppliedVSyncCount;
            var setLevel = typeof(QualitySettings).GetMethod("SetQualityLevel", new[] { typeof(int), typeof(bool) });
            int target = -1, ownVSync = -1;
            for (int t = 0; t < GameQuality.TierCount && target < 0; t++)
            {
                if (t == current) continue;
                setLevel.Invoke(null, new object[] { t, true });
                int own = QualitySettings.vSyncCount;
                GameQuality.DevSetTier(current);
                if (own != gameTimeVSync)
                {
                    target = t;
                    ownVSync = own;
                }
            }
            bool distinguishable = target >= 0;
            if (!distinguishable) target = current == 0 ? 1 : 0;
            _events.Clear();
            int timeErrors = _logs.Count(l => l.FirstLine.StartsWith("[Time] ", StringComparison.Ordinal));
            GameQuality.DevSetTier(target);
            GameQuality.DevSetTier(target); // 同一档：不再发事件
            bool switched = QualitySettings.GetQualityLevel() == target && GraphicsSettings.currentRenderPipeline == QualitySettings.GetRenderPipelineAssetAt(target)
                            && GameQuality.Tier == target && GameQuality.Source == QualitySource.Dev;
            bool frameRate = QualitySettings.vSyncCount == GameTime.AppliedVSyncCount && Application.targetFrameRate == GameTime.AppliedTargetFrameRate;
            await NextFrames(3);
            bool noTimeError = _logs.Count(l => l.FirstLine.StartsWith("[Time] ", StringComparison.Ordinal)) == timeErrors;
            Check(switched && frameRate && distinguishable && noTimeError && _events.Count == 1 && _events[0] == target,
                $"switching to {GameQuality.NameOf(target)} changes the quality level and pipeline ({switched}); vSync {QualitySettings.vSyncCount} / targetFrameRate " +
                $"{Application.targetFrameRate} are still GameTime's ({frameRate}; the level's own vSync is {ownVSync}, GameTime's {gameTimeVSync}: tells them apart {distinguishable}; " +
                $"no [Time] error {noTimeError}); events [{string.Join(", ", _events)}] (one, none for the same tier)");
        }

        void PlayerChoice()
        {
            Debug.Log($"{Tag} -- PlayerChoice");
            GameQuality.SetTier(1);
            bool saved = PlayerPrefs.GetString(GameQuality.PrefsKey, "") == GameQuality.NameOf(1) && GameQuality.Source == QualitySource.Player && GameQuality.HasPlayerChoice;
            GameQuality.DevSetTier(0);
            bool devKept = PlayerPrefs.GetString(GameQuality.PrefsKey, "") == GameQuality.NameOf(1); // 开发者切档不改存档
            GameQuality.Initialize(); // 像下次启动那样套用
            bool restored = GameQuality.Tier == 1 && GameQuality.Source == QualitySource.Player;
            Check(saved && devKept && restored, $"the player's choice {GameQuality.NameOf(1)} is saved ({saved}), a dev switch does not touch it ({devKept}), " +
                                                $"applying the saves again restores it ({restored}: {GameQuality.TierName}, {GameQuality.Source})");
        }

        void DefaultTier()
        {
            Debug.Log($"{Tag} -- DefaultTier");
            GameQuality.UseDefaultTier();
            bool cleared = !GameQuality.HasPlayerChoice && GameQuality.Tier == GameQuality.DefaultTier && GameQuality.Source == QualitySource.Default;
            int warnings = _logs.Count("does not exist any more");
            PlayerPrefs.SetString(GameQuality.PrefsKey, "NoSuchTier");
            GameQuality.DevSetTier(0);
            GameQuality.Initialize();
            bool fallback = GameQuality.Tier == GameQuality.DefaultTier && GameQuality.Source == QualitySource.Default
                            && _logs.Count("does not exist any more") == warnings + 1;
            bool forgotten = !GameQuality.HasPlayerChoice; // 删掉了：下次启动不再报
            PlayerPrefs.DeleteKey(GameQuality.PrefsKey);
            Check(cleared && fallback && forgotten, $"UseDefaultTier clears the choice and goes back to {GameQuality.NameOf(GameQuality.DefaultTier)} ({cleared}); " +
                                                    $"a saved tier that does not exist falls back to the default with a [Quality] warning ({fallback}) and is forgotten ({forgotten})");
        }

        async UniTask BypassRestored()
        {
            Debug.Log($"{Tag} -- BypassRestored");
            int expected = GameQuality.Tier;
            int other = expected == 0 ? 1 : 0;
            int errors = _logs.Count("changed outside GameQuality");
            int timeErrors = _logs.Count(l => l.FirstLine.StartsWith("[Time] ", StringComparison.Ordinal));
            // 模拟"绕过入口切档"：用反射调，代码规矩第 12 条扫不到
            typeof(QualitySettings).GetMethod("SetQualityLevel", new[] { typeof(int), typeof(bool) }).Invoke(null, new object[] { other, true });
            await NextFrames(3);
            bool restored = QualitySettings.GetQualityLevel() == expected && GameQuality.Tier == expected;
            bool reported = _logs.Count("changed outside GameQuality") == errors + 1;
            bool noTimeError = _logs.Count(l => l.FirstLine.StartsWith("[Time] ", StringComparison.Ordinal)) == timeErrors
                               && QualitySettings.vSyncCount == GameTime.AppliedVSyncCount;
            Check(restored && reported && noTimeError, $"switching the quality level outside GameQuality is reported and restored to {GameQuality.NameOf(expected)} " +
                                                       $"(restored {restored}, one [Quality] error {reported}, vSync still GameTime's without a [Time] error {noTimeError})");
        }

        // ---- 试验场景：结构、渲染比例、截屏 ----

        async UniTask<bool> EnterSandbox()
        {
            Debug.Log($"{Tag} -- EnterSandbox");
            var ui = UiManager.Instance;
            GameFlow.EnterGameplayAsync(AssetKeys.Test_Sandbox).Forget();
            bool entered = await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            _sceneCamera = entered ? UiManager.FindMainCamera(FindObjectOfType<SandboxEntry>().gameObject.scene) : null;
            await NextFrames(5);
            bool ok = entered && _sceneCamera != null && ui.SceneCamera == _sceneCamera && GameQuality.SceneCamera == _sceneCamera;
            Check(ok, $"the sandbox is entered and its main camera '{(_sceneCamera != null ? _sceneCamera.name : "none")}' is the camera GameQuality scales");
            return ok;
        }

        async UniTask ReturnToMain()
        {
            var ui = UiManager.Instance;
            if (FindObjectOfType<SandboxEntry>() == null) return;
            GameFlow.ReturnToMainAsync().Forget();
            await SmokeTest.WaitUntil(Tag, () => FindObjectOfType<SandboxEntry>() == null && FindObjectOfType<SceneEntry>() != null && !ui.IsLoadingActive && !GameInput.IsBlocked, 30f, _ct);
            await NextFrames(5);
        }

        /// <summary>
        /// 两块颜色标记（界面）：上方中间偏右红、右下绿，走 UI 相机，排在场景界面里（触屏控件之上）。
        /// 红标记不能放左上：安卓/WebGL 开发包按约定带 perfHud=1 跑整套，PerfHud 默认就在左上，
        /// 会盖住采样点（WebGL 受控复现：同一包 perfHud=1 采到 HUD 文字 (0.88,0.82,0.82)，
        /// perfHud=0 采到纯红 (1.00,0.00,0.00)）；保持 y 在高处是为了同时能看出截图的上下翻转/比例问题。
        /// </summary>
        void CreateMarkers()
        {
            _markers = new GameObject("QualitySmokeMarkers", typeof(RectTransform));
            DontDestroyOnLoad(_markers);
            var canvas = _markers.AddComponent<Canvas>();
            UiManager.Instance.BindCanvas(canvas, UiManager.UiRenderLayer, 500);
            _red = Marker("Red", Color.red, new Vector2(0.46f, 0.72f), new Vector2(0.66f, 0.92f));
            _green = Marker("Green", Color.green, new Vector2(0.68f, 0.08f), new Vector2(0.94f, 0.28f));
        }

        RectTransform Marker(string name, Color color, Vector2 min, Vector2 max)
        {
            var image = new GameObject(name, typeof(RectTransform)).AddComponent<Image>();
            image.transform.SetParent(_markers.transform, false);
            image.color = color;
            image.raycastTarget = false;
            var rect = (RectTransform)image.transform;
            rect.anchorMin = min;
            rect.anchorMax = max;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return rect;
        }

        async UniTask StructureAndScale(ScreenMode mode)
        {
            Debug.Log($"{Tag} -- StructureAndScale ({mode})");
            var ui = UiManager.Instance;
            string blocker = UiManager.SeparateCameraBlocker;
            bool separate = blocker == null;
            var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            var uiData = ui.Camera.GetComponent<UniversalAdditionalCameraData>();
            bool uiRenderer = asset != null && uiData.scriptableRenderer == asset.GetRenderer(GameQuality.Settings.UiRendererIndex);
            bool expectedBlocker = mode == ScreenMode.Portrait ? blocker == "portrait mode" : separate || blocker.Contains("sRGB");
            bool structure = ui.UsesSeparateCamera == separate && ui.IsAttachedTo(_sceneCamera) && expectedBlocker
                             && (!separate || (ui.Camera.depth > _sceneCamera.depth && ui.Camera.clearFlags == CameraClearFlags.Nothing));

            GameQuality.DevSetTier(0);
            _seenScene = _seenUi = -1f;
            await NextFrames(3);
            var tier = GameQuality.TierSettings(0);
            long pixels = (long)_sceneCamera.pixelWidth * _sceneCamera.pixelHeight;
            var settings = GameQuality.Settings;
            float expected = GameQuality.PlanRenderScale(tier.RenderScale, tier.MaxMegapixels, pixels, settings.MinRenderScale, !separate, settings.MinSharedRenderScale);
            bool scaled = Mathf.Abs(GameQuality.LastRenderScale - expected) < ScaleTolerance && GameQuality.LastScaledCamera == _sceneCamera
                          && Time.frameCount - GameQuality.LastScaledFrame <= 2 && Mathf.Abs(_seenScene - expected) < ScaleTolerance;
            bool others = Mathf.Abs(_seenUi - 1f) < 0.0001f && asset != null && Mathf.Abs(asset.renderScale - 1f) < 0.0001f;
            Check(structure && uiRenderer, $"{mode}: the UI camera is {(ui.UsesSeparateCamera ? "a separate base camera drawing straight to the screen" : "an overlay on the main camera")} " +
                                           $"({(blocker ?? "nothing blocks the separate camera")}), follows '{_sceneCamera.name}' ({ui.IsAttachedTo(_sceneCamera)}), uses the UI renderer ({uiRenderer})");
            Check(scaled && others, $"{mode}: the 3D camera renders {GameQuality.TierName} at {GameQuality.LastRenderScale:F3} (expected {expected:F3} with the UI {(separate ? "separate" : "sharing it")}, " +
                                    $"seen in the pipeline {_seenScene:F3}); the UI camera sees {_seenUi:F2}; " +
                                            $"after the frame the asset is back at {(asset != null ? asset.renderScale : -1f):F2}");
        }

        async UniTask DevRenderScale()
        {
            Debug.Log($"{Tag} -- DevRenderScale");
            GameQuality.DevSetRenderScale(0.5f);
            await NextFrames(3);
            bool forced = Mathf.Abs(GameQuality.LastRenderScale - 0.5f) < ScaleTolerance && Mathf.Abs(_seenScene - 0.5f) < ScaleTolerance;
            GameQuality.DevSetRenderScale(null);
            await NextFrames(3);
            float expected = GameQuality.RenderScaleFor(_sceneCamera);
            bool back = Mathf.Abs(GameQuality.LastRenderScale - expected) < ScaleTolerance;
            Check(forced && back, $"a dev render scale 0.5 is used as is ({forced}, even below the floors); clearing it goes back to the tier's {expected:F3} ({back})");
        }

        async UniTask Capture(ScreenMode mode)
        {
            Debug.Log($"{Tag} -- Capture ({mode})");
            await NextFrames(3);
            var ui = UiManager.Instance;
            Vector2 red = ScreenCenter(_red), green = ScreenCenter(_green), center = GameScreen.ContentRect.center;
            await UniTask.WaitForEndOfFrame(this, _ct);
            var shot = ScreenCapture.CaptureScreenshotAsTexture();
            string screen;
            bool ok;
            try
            {
                var r = Sample(shot, red, Screen.width);
                var g = Sample(shot, green, Screen.width);
                var c = Sample(shot, center, Screen.width);
                ok = IsRed(r) && IsGreen(g) && Is3D(c);
                screen = $"red marker {Format(r)}, green marker {Format(g)}, center {Format(c)} " +
                         $"(shot {shot.width}x{shot.height}, screen {Screen.width}x{Screen.height}, " +
                         $"red at {red.x:F0},{red.y:F0}, green at {green.x:F0},{green.y:F0})";
            }
            finally
            {
                Destroy(shot);
            }
            Check(ok, $"{mode}: the screen shows the 3D scene in the middle and the UI markers in place ({(ui.UsesSeparateCamera ? "separate" : "overlay")} UI camera, " +
                      $"{SystemInfo.graphicsDeviceType}): {screen}");

            using (var snapshot = await SnapshotBlur.CaptureAsync(this, 3, _ct))
            {
                var small = SnapshotBlur.ReadBack(snapshot.Blurred);
                try
                {
                    var r = Sample(small, red, Screen.width);
                    var g = Sample(small, green, Screen.width);
                    var c = Sample(small, center, Screen.width);
                    bool blurOk = IsRed(r, 0.5f) && IsGreen(g, 0.45f) && Is3D(c);
                    _blurOk &= blurOk;
                    _blurResults.Add($"{mode} {(blurOk ? "ok" : "BAD")} ({small.width}x{small.height}, flipped {snapshot.Flipped}: red {Format(r)}, green {Format(g)}, center {Format(c)})");
                }
                finally
                {
                    Destroy(small);
                }
            }
        }

        async UniTask<bool> SwitchMode(ScreenMode mode)
        {
            Debug.Log($"{Tag} -- SwitchMode ({mode})");
            SetMode(mode);
            // 原生手机上 GameScreen 按模式锁方向，屏幕会转过去：等它转完
            bool ok = await SmokeTest.WaitUntil(Tag, () => GameScreen.Mode == mode && (!GameTime.IsNativeMobile || (mode == ScreenMode.Landscape) == (Screen.width > Screen.height)), 8f, _ct);
            await NextFrames(10);
            return ok;
        }

        static void SetMode(ScreenMode mode)
        {
            var field = typeof(SystemSettings).GetField("_screenMode", BindingFlags.Instance | BindingFlags.NonPublic);
            field?.SetValue(SystemSettings.Current, mode);
        }

        // ---- 工具 ----

        static Vector2 ScreenCenter(RectTransform rect)
        {
            var camera = UiManager.Instance.Camera;
            return RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(rect.rect.center));
        }

        /// <summary>按屏幕坐标（左下角为原点）取贴图上的颜色（贴图可以比屏幕小）。</summary>
        static Color Sample(Texture2D texture, Vector2 screenPoint, int screenWidth)
        {
            float scale = (float)texture.width / screenWidth;
            int x = Mathf.Clamp(Mathf.RoundToInt(screenPoint.x * scale), 0, texture.width - 1);
            int y = Mathf.Clamp(Mathf.RoundToInt(screenPoint.y * scale), 0, texture.height - 1);
            return texture.GetPixel(x, y);
        }

        static bool IsRed(Color c, float min = 0.6f) => c.r > min && c.g < 0.35f && c.b < 0.35f;
        static bool IsGreen(Color c, float min = 0.5f) => c.g > min && c.r < 0.35f && c.b < 0.35f;
        static bool Is3D(Color c) => Mathf.Max(c.r, Mathf.Max(c.g, c.b)) > 0.08f && !IsRed(c, 0.4f) && !IsGreen(c, 0.4f);
        static string Format(Color c) => $"({c.r:F2}, {c.g:F2}, {c.b:F2})";

        async UniTask NextFrames(int count)
        {
            for (int i = 0; i < count; i++) await UniTask.Yield(PlayerLoopTiming.PostLateUpdate, _ct);
        }

        void Check(bool ok, string message)
        {
            _checked++;
            SmokeTest.Check(Tag, ok, message);
        }
    }
}
