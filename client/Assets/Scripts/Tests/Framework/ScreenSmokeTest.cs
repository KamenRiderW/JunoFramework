using System;
using System.Reflection;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Screen 组：测画面区域、界面缩放、安全区和模拟刘海，能点的控件都在安全区里。
    /// 测的是：
    /// - 规则（纯函数）：画面区域（竖屏模式在宽屏上是居中的 9:16 竖条）、界面缩放、手机和非手机、方向、安全区锚点、相机的设计视野。
    /// - 现在的屏幕：UI 相机和场景主相机的视口是画面区域；UI 系统各层的画布按设计区和安全区缩放；两边的填充只在有竖条时画；
    ///   原生手机上屏幕真的转到了锁定的方向；
    ///   主界面（Run Smoke Tests 里排在最后，这时在主场景）能点的控件都在安全区里。
    /// - 模拟刘海：安全区、版本号、ScreenChangedEvent、SafeAreaFitter 和界面缩放跟着变，能点的控件仍在安全区里；取消后还原。
    /// - 绕过入口改自动旋转：原生手机上被发现并改回（预期 1 条 [Screen] 错误）；其他平台不锁方向、不核对。
    /// - Windows 包：换一种显示设置（窗口大小）后 GameScreen 跟着变，再换回来；其他平台只确认不支持。
    /// 所有平台都是 15 项 PASS。不切场景；结束时模拟恢复成测试前的样子（启动参数 -simulateNotch、-simulateNonPhone 的模拟保留）、还原显示设置。
    /// 结果看 Console 里的 [ScreenSmokeTest] 日志。
    /// </summary>
    public class ScreenSmokeTest : MonoBehaviour
    {
        const string Tag = "[ScreenSmokeTest]";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            var display = GameScreen.CurrentDisplay;
            // 启动参数（-simulateNotch、-simulateNonPhone）可能已经在模拟：测完恢复成原来的样子。
            var simulatedInsets = GameScreen.DevSimulatedSafeAreaInsets;
            var simulatedPhone = GameScreen.DevSimulatedDeviceClass;
            try
            {
                ContentRectRule();
                UiScaleRule();
                DeviceAndOrientationRules();
                SafeAnchorsRule();
                CameraFitRule();
                await UniTask.NextFrame(destroyCancellationToken);
                CamerasUseContentRect();
                LayerCanvasesScaled();
                FrameMatchesBars();
                await ScreenFollowsOrientation();
                HudInsideSafeArea("current screen");
                await SimulatedNotch(simulatedInsets);
                await AutoRotationWatched();
                await DisplayOptions(display);
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                if (GameScreen.DevSimulatedSafeAreaInsets != simulatedInsets) GameScreen.DevSimulateSafeAreaInsets(simulatedInsets);
                if (GameScreen.DevSimulatedDeviceClass != simulatedPhone) GameScreen.DevSimulateDeviceClass(simulatedPhone);
                Destroy(gameObject);
            }
        }

        // ---- 规则 ----

        static void ContentRectRule()
        {
            Debug.Log($"{Tag} -- ContentRectRule");
            const float column = 9f / 16f;
            var landscapeWide = GameScreen.PlanContentRect(ScreenMode.Landscape, new Vector2Int(2520, 1080), column);
            var landscapeTall = GameScreen.PlanContentRect(ScreenMode.Landscape, new Vector2Int(1080, 2373), column);
            var desktop = GameScreen.PlanContentRect(ScreenMode.Portrait, new Vector2Int(1920, 1080), column);
            var ipad = GameScreen.PlanContentRect(ScreenMode.Portrait, new Vector2Int(2048, 1536), column);
            var phone = GameScreen.PlanContentRect(ScreenMode.Portrait, new Vector2Int(1080, 2373), column);
            var exact = GameScreen.PlanContentRect(ScreenMode.Portrait, new Vector2Int(540, 960), column);
            Check(landscapeWide == new Rect(0, 0, 2520, 1080) && landscapeTall == new Rect(0, 0, 1080, 2373) &&
                  desktop == new Rect(656, 0, 608, 1080) && ipad == new Rect(592, 0, 864, 1536) &&
                  phone == new Rect(0, 0, 1080, 2373) && exact == new Rect(0, 0, 540, 960),
                $"content rect: landscape mode is always full screen; portrait mode is a centred 9:16 column when the screen is wider (1920x1080 -> {desktop}, " +
                $"2048x1536 -> {ipad}) and full screen otherwise (1080x2373, exactly 9:16)");
        }

        static void UiScaleRule()
        {
            Debug.Log($"{Tag} -- UiScaleRule");
            float phone = GameScreen.PlanUiScale(GameScreen.PortraitDesignSize, new Rect(0, 0, 1080, 1920));
            float ipadSafe = GameScreen.PlanUiScale(GameScreen.PortraitDesignSize, new Rect(592, 40, 864, 1496));
            float landscapeNotch = GameScreen.PlanUiScale(GameScreen.LandscapeDesignSize, new Rect(177, 63, 2202, 1116));
            Check(Mathf.Approximately(phone, 1.5f) && Mathf.Approximately(ipadSafe, 1496f / 1280f) && Mathf.Approximately(landscapeNotch, 1116f / 720f),
                $"UI scale fits the whole design area into the safe area (phone {phone:F3}, iPad column {ipadSafe:F3}, landscape iPhone {landscapeNotch:F3})");
        }

        static void DeviceAndOrientationRules()
        {
            Debug.Log($"{Tag} -- DeviceAndOrientationRules");
            const float below = 1.7f;
            bool shapes = GameScreen.IsPhoneShaped(new Vector2Int(1080, 2373), below) && GameScreen.IsPhoneShaped(new Vector2Int(1920, 1080), below) &&
                          !GameScreen.IsPhoneShaped(new Vector2Int(2048, 1536), below) && !GameScreen.IsPhoneShaped(new Vector2Int(1600, 2560), below) &&
                          !GameScreen.IsPhoneShaped(new Vector2Int(2208, 1768), below);
            var portraitPhone = GameScreen.PlanOrientation(ScreenMode.Portrait, true);
            var portraitTablet = GameScreen.PlanOrientation(ScreenMode.Portrait, false);
            var landscapePhone = GameScreen.PlanOrientation(ScreenMode.Landscape, true);
            bool plans = portraitPhone.Portrait && !portraitPhone.Landscape && !portraitTablet.Portrait && portraitTablet.Landscape &&
                         !landscapePhone.Portrait && landscapePhone.Landscape;
            Check(shapes && plans,
                $"phones are long screens (>= {below}), tablets and unfolded foldables are not; portrait mode locks phones to {portraitPhone} and the rest to {portraitTablet}; " +
                $"landscape mode locks everything to {landscapePhone}");
        }

        static void SafeAnchorsRule()
        {
            Debug.Log($"{Tag} -- SafeAnchorsRule");
            var phone = GameScreen.SafeAnchors(new Rect(0, 60, 1080, 2183), new Rect(0, 0, 1080, 2373));
            var column = GameScreen.SafeAnchors(new Rect(0, 40, 2048, 1496), new Rect(592, 0, 864, 1536));
            Check(Near(phone, Rect.MinMaxRect(0f, 60f / 2373f, 1f, 2243f / 2373f)) && Near(column, Rect.MinMaxRect(0f, 40f / 1536f, 1f, 1f)),
                $"safe area anchors are relative to the canvas: phone {phone}, column {column} (only the part inside the column counts)");
        }

        static void CameraFitRule()
        {
            Debug.Log($"{Tag} -- CameraFitRule");
            const float design = 9f / 16f;
            float wider = CameraFit.FitFieldOfView(60f, design, 0.75f);
            float taller = CameraFit.FitFieldOfView(60f, design, 0.45f);
            float hDesign = 2f * Mathf.Atan(Mathf.Tan(30f * Mathf.Deg2Rad) * design) * Mathf.Rad2Deg;
            float hTaller = 2f * Mathf.Atan(Mathf.Tan(taller * 0.5f * Mathf.Deg2Rad) * 0.45f) * Mathf.Rad2Deg;
            float orthoWider = CameraFit.FitOrthographicSize(6f, design, 1f);
            float orthoTaller = CameraFit.FitOrthographicSize(6f, design, 0.45f);
            Check(Mathf.Approximately(wider, 60f) && taller > 60f && Mathf.Abs(hTaller - hDesign) < 0.01f && Mathf.Approximately(orthoWider, 6f) &&
                  Mathf.Approximately(orthoTaller, 6f * design / 0.45f),
                $"camera fit keeps the design view: wider screens keep the design values (fov {wider:F1}, ortho {orthoWider:F2}); taller ones widen the vertical view " +
                $"(fov {taller:F1}, horizontal {hTaller:F2} = design {hDesign:F2}; ortho {orthoTaller:F2})");
        }

        // ---- 现在的屏幕 ----

        static void CamerasUseContentRect()
        {
            Debug.Log($"{Tag} -- CamerasUseContentRect");
            var ui = UiManager.Instance;
            var scene = ui != null ? ui.SceneCamera : null;
            bool fit = scene != null && scene.TryGetComponent<CameraFit>(out _);
            Check(ui != null && Near(ui.Camera.rect, GameScreen.ViewportRect) && fit && Near(scene.rect, GameScreen.ViewportRect),
                $"the UI camera and the scene's main camera (with CameraFit: {fit}) draw into the content rect {GameScreen.ContentRect} (viewport {GameScreen.ViewportRect})");
        }

        static void LayerCanvasesScaled()
        {
            Debug.Log($"{Tag} -- LayerCanvasesScaled");
            var ui = UiManager.Instance;
            bool ok = ui != null;
            string detail = "";
            foreach (var (layer, root) in new[] { ("Window", ui != null ? ui.GetLayerRoot(UiLayer.Window) : null), ("System", ui != null ? ui.SystemRoot : null),
                         ("Notice", ui != null ? ui.GetLayerRoot(UiLayer.Notice) : null) })
            {
                if (!ok) break;
                var canvas = root.GetComponent<Canvas>();
                float expected = GameScreen.UiScaleFor(canvas.pixelRect);
                ok &= canvas.TryGetComponent<UiScreenFit>(out _) && Mathf.Abs(canvas.scaleFactor - expected) < 0.001f && Near(canvas.pixelRect, GameScreen.ContentRect);
                detail += $"{layer} {canvas.scaleFactor:F3}; ";
            }
            Check(ok, $"the UI layers fit the design area {GameScreen.DesignSize} into the safe area of the content rect ({detail.TrimEnd(' ', ';')})");
        }

        static void FrameMatchesBars()
        {
            Debug.Log($"{Tag} -- FrameMatchesBars");
            var frame = ScreenFrame.Instance;
            Check(frame != null && frame.IsShowingBars == GameScreen.HasBars && frame.IsShowingRotateHint == GameScreen.NeedsRotation,
                $"the screen frame draws the side bars only when there is a column (bars {GameScreen.HasBars}, rotate hint {GameScreen.NeedsRotation})");
        }

        /// <summary>
        /// 原生手机上屏幕的实际方向在锁定的范围里（最多等 8 秒：转屏、兜底的补锁）。在测试机上见过"锁了横屏、屏幕一直竖着"，
        /// 别的检查照样全过，所以单独查这一项。其他平台不锁方向，画面按窗口的形状来。
        /// </summary>
        async UniTask ScreenFollowsOrientation()
        {
            Debug.Log($"{Tag} -- ScreenFollowsOrientation");
            if (!GameScreen.CanLockOrientation)
            {
                Check(true, $"orientation is not locked on {Application.platform}; the content follows the window shape ({Screen.width}x{Screen.height})");
                return;
            }
            var plan = GameScreen.Orientation;
            bool Matches() => Screen.height > Screen.width ? plan.Portrait : plan.Landscape;
            float deadline = Time.realtimeSinceStartup + 8f;
            while (!Matches() && Time.realtimeSinceStartup < deadline) await UniTask.NextFrame(destroyCancellationToken);
            Check(Matches(), $"the screen really is in the locked orientation {plan} ({Screen.width}x{Screen.height}, {Screen.orientation})");
        }

        /// <summary>开着的场景界面（主界面）里，能点的控件都在 GameScreen 的安全区里（按 UI 相机换算到屏幕像素）。</summary>
        static void HudInsideSafeArea(string when)
        {
            Debug.Log($"{Tag} -- HudInsideSafeArea ({when})");
            var ui = UiManager.Instance;
            int count = 0;
            string outside = null;
            foreach (var fitter in FindObjectsOfType<SafeAreaFitter>())
            {
                if (fitter.GetComponentInParent<UiCanvasBinder>() == null) continue; // 场景自己的界面
                foreach (var selectable in fitter.GetComponentsInChildren<Selectable>())
                {
                    if (!selectable.isActiveAndEnabled) continue;
                    count++;
                    var rect = ScreenRect((RectTransform)selectable.transform, ui.Camera);
                    if (!Inside(rect, GameScreen.SafeArea)) outside ??= $"{selectable.name} {rect}";
                }
            }
            Check(count > 0 && outside == null,
                $"{when}: the {count} clickable controls of the scene UI are inside the safe area {GameScreen.SafeArea}{(outside != null ? $"; outside: {outside}" : "")}" +
                (count == 0 ? " (no scene UI with SafeAreaFitter found: run this after entering the main scene)" : ""));
        }

        // ---- 模拟刘海 ----

        async UniTask SimulatedNotch(Vector4? previous)
        {
            Debug.Log($"{Tag} -- SimulatedNotch");
            var before = GameScreen.SafeArea;
            int version = GameScreen.Version;
            int events = 0;
            using (EventBus.Global.Subscribe<ScreenChangedEvent>(_ => events++))
            {
                float top = Mathf.Round(Screen.height * 0.06f), left = Mathf.Round(Screen.width * 0.04f);
                GameScreen.DevSimulateSafeAreaInsets(new Vector4(left, 0f, 0f, top));
                await UniTask.NextFrame(destroyCancellationToken);
                await UniTask.NextFrame(destroyCancellationToken);
                var safe = GameScreen.SafeArea;
                var expected = GameScreen.Intersect(Rect.MinMaxRect(left, 0f, Screen.width, Screen.height - top), GameScreen.ContentRect);
                var window = UiManager.Instance.GetLayerRoot(UiLayer.Window).GetComponent<Canvas>();
                bool scaled = Mathf.Abs(window.scaleFactor - GameScreen.UiScaleFor(window.pixelRect)) < 0.001f;
                bool fitterMoved = true;
                foreach (var fitter in FindObjectsOfType<SafeAreaFitter>())
                {
                    var rt = (RectTransform)fitter.transform;
                    var anchors = GameScreen.SafeAnchorsIn(fitter.GetComponentInParent<Canvas>().rootCanvas.pixelRect);
                    fitterMoved &= Vector2.Distance(rt.anchorMin, anchors.min) < 0.001f && Vector2.Distance(rt.anchorMax, anchors.max) < 0.001f;
                }
                Check(Near(safe, expected) && GameScreen.Version > version && events == 1 && scaled && fitterMoved,
                    $"a simulated notch shrinks the safe area {before} -> {safe}, raises one ScreenChangedEvent ({events}), and the UI scale and SafeAreaFitter anchors follow");
                HudInsideSafeArea("with a simulated notch");

                GameScreen.DevSimulateSafeAreaInsets(previous);
                await UniTask.NextFrame(destroyCancellationToken);
                Check(Near(GameScreen.SafeArea, before) && events == 2, $"going back to the previous simulation ({(previous.HasValue ? previous.Value.ToString() : "none")}) restores the safe area {GameScreen.SafeArea} ({events} events)");
            }
        }

        // ---- 方向的兜底 ----

        async UniTask AutoRotationWatched()
        {
            Debug.Log($"{Tag} -- AutoRotationWatched");
            if (!GameScreen.CanLockOrientation)
            {
                Check(true, $"orientation is not locked on {Application.platform} (the screen shape decides; nothing to watch)");
                return;
            }
            var plan = GameScreen.Orientation;
            // 模拟"绕过入口直接写"：用反射，代码规矩扫不到（和 GameTimeSmokeTest 一样）。
            typeof(Screen).GetProperty(nameof(Screen.autorotateToPortraitUpsideDown), BindingFlags.Static | BindingFlags.Public).SetValue(null, true);
            await UniTask.NextFrame(destroyCancellationToken);
            await UniTask.NextFrame(destroyCancellationToken);
            Check(!Screen.autorotateToPortraitUpsideDown && Screen.autorotateToPortrait == plan.Portrait && Screen.autorotateToLandscapeLeft == plan.Landscape,
                $"an auto-rotation setting changed outside GameScreen is put back ({plan})");
        }

        // ---- Windows 的显示设置 ----

        async UniTask DisplayOptions(GameScreen.DisplayOption original)
        {
            Debug.Log($"{Tag} -- DisplayOptions");
            if (!GameScreen.SupportsDisplayOptions)
            {
                var options = GameScreen.DisplayOptions();
                Check(options.Count > 0 && options[0].FullScreen, $"display options are only offered in the Windows player ({Application.platform}); the list starts with {options[0]}");
                return;
            }
            var all = GameScreen.DisplayOptions();
            var window = all.Find(o => !o.FullScreen && (o.Width != Screen.width || o.Height != Screen.height));
            int version = GameScreen.Version;
            GameScreen.SetDisplay(window);
            float deadline = Time.realtimeSinceStartup + 3f;
            while ((Screen.width != window.Width || Screen.height != window.Height) && Time.realtimeSinceStartup < deadline)
                await UniTask.NextFrame(destroyCancellationToken);
            await UniTask.NextFrame(destroyCancellationToken);
            bool changed = Screen.width == window.Width && Screen.height == window.Height && GameScreen.Version > version &&
                           GameScreen.ScreenSize == new Vector2Int(window.Width, window.Height) &&
                           GameScreen.ContentRect == GameScreen.PlanContentRect(GameScreen.Mode, GameScreen.ScreenSize, SystemSettings.Current.PortraitMaxAspect);
            string seen = $"{Screen.width}x{Screen.height}, content {GameScreen.ContentRect}";
            GameScreen.SetDisplay(original);
            deadline = Time.realtimeSinceStartup + 3f;
            while ((Screen.width != original.Width || Screen.height != original.Height) && Time.realtimeSinceStartup < deadline)
                await UniTask.NextFrame(destroyCancellationToken);
            Check(changed && Screen.width == original.Width && Screen.height == original.Height,
                $"switching to {window} resizes the window and GameScreen follows ({seen}); switching back restores {original}");
        }

        // ---- 工具 ----

        static Rect ScreenRect(RectTransform rt, Camera camera)
        {
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            Vector2 a = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            Vector2 b = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
            return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
        }

        static bool Inside(Rect inner, Rect outer) =>
            inner.xMin >= outer.xMin - 1f && inner.xMax <= outer.xMax + 1f && inner.yMin >= outer.yMin - 1f && inner.yMax <= outer.yMax + 1f;

        static bool Near(Rect a, Rect b) =>
            Mathf.Abs(a.xMin - b.xMin) < 0.01f && Mathf.Abs(a.yMin - b.yMin) < 0.01f && Mathf.Abs(a.xMax - b.xMax) < 0.01f && Mathf.Abs(a.yMax - b.yMax) < 0.01f;

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
