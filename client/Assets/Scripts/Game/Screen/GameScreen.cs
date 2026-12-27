using System.Collections.Generic;
using System.Text;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>屏幕模式（SystemSettings 里选，一个游戏一种）。</summary>
    public enum ScreenMode
    {
        /// <summary>横屏：设计区 1280×720，所有设备锁横屏、铺满。</summary>
        Landscape,

        /// <summary>竖屏：设计区 720×1280；手机锁竖屏、铺满，非手机（平板等）锁横屏、中间显示竖条、两边填充。</summary>
        Portrait,
    }

    /// <summary>
    /// 屏幕变了（转屏、改窗口大小、改分辨率、安全区变化、换了屏幕模式）。业务代码要按屏幕重新排布时订阅它；
    /// GameScreen 在主线程立即发布（Publish），这时 GameScreen 上的值已经是新的。
    /// </summary>
    public sealed class ScreenChangedEvent
    {
        public ScreenChangedEvent(Vector2Int screenSize, Rect contentRect, Rect safeArea)
        {
            ScreenSize = screenSize;
            ContentRect = contentRect;
            SafeArea = safeArea;
        }

        public Vector2Int ScreenSize { get; }
        public Rect ContentRect { get; }
        public Rect SafeArea { get; }

        public override string ToString() => $"ScreenChanged {ScreenSize.x}x{ScreenSize.y}, content {ContentRect}, safe {SafeArea}";
    }

    /// <summary>
    /// 屏幕的统一入口：屏幕模式、方向、画面区域、安全区、界面缩放都经它，屏幕变了发事件通知各处。
    /// 还管 Windows 包的显示设置。做法照 GameTime；
    /// - **画面区域 ContentRect**（像素）：游戏画面和界面实际画在哪。横屏模式、竖着拿的手机是全屏；竖屏模式下显示区域比 SystemSettings 的竖条比例（9:16）宽时，
    ///   是居中的竖条，两边由 ScreenFrame 填充。所有基础相机（CameraFit）和 UI 相机的视口都是它（ViewportRect）。
    /// - **安全区 SafeArea**（像素）：画面区域里避开刘海、挖孔、圆角的部分。界面上能点的东西放在 SafeAreaFitter 里。
    /// - **界面缩放**（UiScreenFit 用 UiScaleFor）：按"安全区里完整放下设计区"算，设计区 DesignSize 横屏 1280×720、竖屏 720×1280；多出来的地方露背景。
    /// - **方向**：原生手机上按模式和设备锁定（PlanOrientation：横屏模式锁横屏；竖屏模式手机锁竖屏、非手机锁横屏）。启动画面阶段用的是 Player Settings 的设置，
    ///   出包前检查它和模式一致。
    /// - 有变化时 Version 加一，并在 EventBus.Global 上发布 ScreenChangedEvent。运行器每帧开头核对一次（转屏、改窗口、安全区、SystemSettings 的值）。
    /// **业务代码不直接写 Screen.orientation、autorotateTo*、SetResolution、fullScreen / fullScreenMode，也不直接读 Screen.safeArea**，都通过这里：
    /// 出包前的代码检查会拦下（CodeRules 第 5 条）；运行时每帧核对自动旋转的设置，被绕过入口改掉的打 [Screen] 错误日志并改回。
    /// 在第一个场景加载前生效（BeforeSceneLoad）；Bootstrap 应用 SystemSettings 后马上 Refresh。开发者面板的 "Screen" 按钮显示 Describe()。仅限主线程。
    /// </summary>
    public static class GameScreen
    {
        /// <summary>横屏模式的设计区。界面的坐标约定：所有预制体按它摆，改它等于把所有界面重摆一遍，所以写在代码里（docs/architecture.md "写死的值放哪"）。</summary>
        public static readonly Vector2 LandscapeDesignSize = new Vector2(1280f, 720f);

        /// <summary>竖屏模式的设计区（同上）。</summary>
        public static readonly Vector2 PortraitDesignSize = new Vector2(720f, 1280f);

        /// <summary>画面区域和屏幕只差这么几个像素时当作全屏（不留一像素宽的边）。</summary>
        const float FullScreenTolerance = 2f;

        /// <summary>允许的方向。</summary>
        public readonly struct OrientationPlan
        {
            public OrientationPlan(bool portrait, bool landscape)
            {
                Portrait = portrait;
                Landscape = landscape;
            }

            /// <summary>竖屏（正向；倒过来的竖屏不用：带刘海的手机系统不支持）。</summary>
            public bool Portrait { get; }

            /// <summary>左右两个横向（跟着手机转）。</summary>
            public bool Landscape { get; }

            public override string ToString() => Portrait && Landscape ? "portrait + landscape" : Portrait ? "portrait" : Landscape ? "landscape" : "none";
        }

        /// <summary>Windows 包的一种显示设置。</summary>
        public readonly struct DisplayOption
        {
            public DisplayOption(bool fullScreen, int width, int height)
            {
                FullScreen = fullScreen;
                Width = width;
                Height = height;
            }

            /// <summary>全屏（无边框全屏窗口，显示器的分辨率）；false 是窗口（不能拖动改大小）。</summary>
            public bool FullScreen { get; }

            public int Width { get; }
            public int Height { get; }

            public override string ToString() => FullScreen ? $"Full screen ({Width}x{Height})" : $"Window {Width}x{Height}";
        }

        struct Inputs
        {
            public ScreenMode Mode;
            public float NonPhoneBelow;
            public float PortraitMaxAspect;
            public Vector2Int Screen;
            public Vector2Int Display;
            public Rect RawSafeArea;
            public int ForcedDeviceClass; // 0 = 不模拟，1 = 手机，2 = 非手机
            public bool SettingsApplied;

            public bool Same(Inputs o) => Mode == o.Mode && NonPhoneBelow == o.NonPhoneBelow && PortraitMaxAspect == o.PortraitMaxAspect && Screen == o.Screen &&
                                          Display == o.Display && RawSafeArea == o.RawSafeArea && ForcedDeviceClass == o.ForcedDeviceClass &&
                                          SettingsApplied == o.SettingsApplied;
        }

        static Inputs _inputs;
        static bool _initialized;

        // 方向：锁过没有、锁的是什么；屏幕没跟着转时的补锁（Watch）。
        static bool _orientationApplied;
        static OrientationPlan _appliedPlan;
        static float _nextReapply;
        static int _reapplies;
        static bool _forcedFixed;
        static float _releaseAt;

        /// <summary>锁了方向、屏幕却一直没转过去时，隔多久再锁一次（秒）、最多补几次。</summary>
        const float ReapplySeconds = 1f;
        const int MaxReapplies = 5;

        /// <summary>补锁时强制成固定方向，至少过这么久（并且屏幕已经转过去）才放回自动旋转（秒）。</summary>
        const float ReleaseDelaySeconds = 0.5f;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static Vector4? _simulatedInsets; // 左、下、右、上（像素）
        static bool? _simulatedPhone;
#endif

        // ---- 现在的状态 ----

        /// <summary>屏幕模式（SystemSettings 里的；没应用配置时是它的默认值）。</summary>
        public static ScreenMode Mode => _inputs.Mode;

        /// <summary>当前模式的设计区（界面单位）：界面缩放保证它完整显示在安全区里。</summary>
        public static Vector2 DesignSize => DesignSizeOf(Mode);

        public static Vector2 DesignSizeOf(ScreenMode mode) => mode == ScreenMode.Portrait ? PortraitDesignSize : LandscapeDesignSize;

        /// <summary>设计区的宽高比（宽 / 高）：CameraFit 按它保证设计视野完整显示。</summary>
        public static float DesignAspect => DesignSize.x / DesignSize.y;

        /// <summary>屏幕（窗口、浏览器里的画布）的像素大小。</summary>
        public static Vector2Int ScreenSize => _inputs.Screen;

        /// <summary>画面区域（像素，左下角为原点）：全屏，或竖屏模式下居中的竖条。</summary>
        public static Rect ContentRect { get; private set; }

        /// <summary>画面区域换算成相机视口（0–1）。</summary>
        public static Rect ViewportRect { get; private set; } = new Rect(0f, 0f, 1f, 1f);

        /// <summary>画面区域里的安全区（像素）。</summary>
        public static Rect SafeArea { get; private set; }

        /// <summary>两边有填充（画面区域比屏幕窄）。</summary>
        public static bool HasBars => ContentRect.width < ScreenSize.x;

        /// <summary>按屏幕形状算是手机（长边 / 短边不小于 SystemSettings 的阈值）。只在竖屏模式决定方向时有用。</summary>
        public static bool IsPhone { get; private set; } = true;

        /// <summary>现在的方向设置（原生手机上生效）。</summary>
        public static OrientationPlan Orientation { get; private set; }

        /// <summary>横屏模式下屏幕是竖着的、又锁不住方向（手机浏览器）：ScreenFrame 盖一层"请横过来"的提示。</summary>
        public static bool NeedsRotation { get; private set; }

        /// <summary>每次有变化加一。组件用它判断要不要重新套用（比订阅便宜，也不受订阅顺序影响）。</summary>
        public static int Version { get; private set; }

        /// <summary>当前平台能不能锁方向（原生安卓 / iOS）。</summary>
        public static bool CanLockOrientation => GameTime.IsNativeMobile;

        // ---- 规则（纯函数，测试也用它们核对） ----

        /// <summary>设备形状：长边 / 短边不小于 nonPhoneBelow 算手机。</summary>
        public static bool IsPhoneShaped(Vector2Int display, float nonPhoneBelow)
        {
            float longSide = Mathf.Max(display.x, display.y), shortSide = Mathf.Min(display.x, display.y);
            return shortSide <= 0f || longSide / shortSide >= nonPhoneBelow;
        }

        /// <summary>方向：横屏模式锁横屏；竖屏模式手机锁竖屏、非手机锁横屏（平板基本都横着用，用户定的）。</summary>
        public static OrientationPlan PlanOrientation(ScreenMode mode, bool isPhone) =>
            mode == ScreenMode.Portrait && isPhone ? new OrientationPlan(true, false) : new OrientationPlan(false, true);

        /// <summary>
        /// 画面区域：横屏模式全屏；竖屏模式下屏幕比 portraitMaxAspect（宽 / 高）宽时，是居中的、这个比例的竖条（上下顶满），否则全屏。
        /// </summary>
        public static Rect PlanContentRect(ScreenMode mode, Vector2Int screen, float portraitMaxAspect)
        {
            var full = new Rect(0f, 0f, screen.x, screen.y);
            if (mode != ScreenMode.Portrait || screen.x <= 0 || screen.y <= 0 || portraitMaxAspect <= 0f) return full;
            float width = Mathf.Round(screen.y * portraitMaxAspect);
            if (screen.x - width < FullScreenTolerance) return full;
            return new Rect(Mathf.Floor((screen.x - width) / 2f), 0f, width, screen.y);
        }

        /// <summary>界面缩放：设计区完整放进 area（像素）的最大缩放。</summary>
        public static float PlanUiScale(Vector2 design, Rect area) =>
            area.width <= 0f || area.height <= 0f || design.x <= 0f || design.y <= 0f ? 1f : Mathf.Min(area.width / design.x, area.height / design.y);

        /// <summary>两个矩形的交集；不相交时返回宽高为 0 的矩形。</summary>
        public static Rect Intersect(Rect a, Rect b)
        {
            float xMin = Mathf.Max(a.xMin, b.xMin), yMin = Mathf.Max(a.yMin, b.yMin);
            float xMax = Mathf.Min(a.xMax, b.xMax), yMax = Mathf.Min(a.yMax, b.yMax);
            return xMax <= xMin || yMax <= yMin ? new Rect(xMin, yMin, 0f, 0f) : Rect.MinMaxRect(xMin, yMin, xMax, yMax);
        }

        /// <summary>
        /// 一块画布（像素区域 canvasPixelRect，走 UI 相机的画布就是画面区域）该用的缩放：设计区完整放进它和安全区的交集。
        /// </summary>
        public static float UiScaleFor(Rect canvasPixelRect)
        {
            var area = Intersect(SafeArea, canvasPixelRect);
            if (area.width <= 0f || area.height <= 0f) area = canvasPixelRect;
            return PlanUiScale(DesignSize, area);
        }

        /// <summary>安全区在一块画布里的位置，换算成 0–1 的锚点（SafeAreaFitter 用）。</summary>
        public static Rect SafeAnchorsIn(Rect canvasPixelRect) => SafeAnchors(SafeArea, canvasPixelRect);

        /// <summary>安全区 safe（像素）在一块画布 canvasPixelRect 里的位置，换算成 0–1 的锚点（纯函数；编辑器的离线排布也用）。</summary>
        public static Rect SafeAnchors(Rect safe, Rect canvasPixelRect)
        {
            if (canvasPixelRect.width <= 0f || canvasPixelRect.height <= 0f) return new Rect(0f, 0f, 1f, 1f);
            safe = Intersect(safe, canvasPixelRect);
            if (safe.width <= 0f || safe.height <= 0f) return new Rect(0f, 0f, 1f, 1f);
            return Rect.MinMaxRect((safe.xMin - canvasPixelRect.xMin) / canvasPixelRect.width, (safe.yMin - canvasPixelRect.yMin) / canvasPixelRect.height,
                (safe.xMax - canvasPixelRect.xMin) / canvasPixelRect.width, (safe.yMax - canvasPixelRect.yMin) / canvasPixelRect.height);
        }

        // ---- Windows 包的显示设置 ----

        /// <summary>能不能改显示设置（只有 Windows 包；Editor 里改不了 Game 视图，手机和网页由系统决定）。</summary>
        public static bool SupportsDisplayOptions => Application.platform == RuntimePlatform.WindowsPlayer;

        /// <summary>
        /// 可选的显示设置：全屏（显示器的分辨率）+ 当前模式的几档窗口大小（SystemSettings，只列出放得进显示器的：宽不超过显示器，
        /// 高不超过显示器减去 SystemSettings 的余量）。窗口不能拖动改大小（Player Settings 的 Resizable Window 关着）。
        /// </summary>
        public static List<DisplayOption> DisplayOptions()
        {
            var list = new List<DisplayOption>();
            var monitor = Screen.currentResolution;
            list.Add(new DisplayOption(true, monitor.width, monitor.height));
            var settings = SystemSettings.Current;
            foreach (var size in settings.WindowSizes(Mode))
                if (size.x <= monitor.width && size.y <= monitor.height - settings.WindowHeightMargin)
                    list.Add(new DisplayOption(false, size.x, size.y));
            return list;
        }

        /// <summary>现在的显示设置。</summary>
        public static DisplayOption CurrentDisplay => new DisplayOption(Screen.fullScreenMode != FullScreenMode.Windowed, Screen.width, Screen.height);

        /// <summary>
        /// 改显示设置（以后设置界面调这里）。Unity 自己会记住最后一次的分辨率和全屏方式（玩家存档里 Screenmanager 开头的几项），下次启动沿用。
        /// 不支持的平台只打警告。生效要等到下一帧（之后 GameScreen 照常发 ScreenChangedEvent）。
        /// </summary>
        public static void SetDisplay(DisplayOption option)
        {
            if (!SupportsDisplayOptions)
            {
                GameLog.Warn($"[Screen] Display options are only supported in the Windows player ({Application.platform}); ignored {option}.");
                return;
            }
            Screen.SetResolution(option.Width, option.Height, option.FullScreen ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed);
            GameLog.Info($"[Screen] Display set to {option}.");
        }

        // ---- 测试口子（编译开关里：会改变行为） ----

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>模拟刘海 / 挖孔：安全区按屏幕四边缩进这些像素（左、下、右、上）。null 取消模拟。测试和开发者面板用。</summary>
        public static void DevSimulateSafeAreaInsets(Vector4? insets)
        {
            _simulatedInsets = insets;
            Refresh();
        }

        /// <summary>模拟设备形状（true = 手机，false = 非手机，null = 按屏幕算）。竖屏模式下决定方向；在手机上模拟非手机能测"锁横屏 + 中间竖条"。</summary>
        public static void DevSimulateDeviceClass(bool? isPhone)
        {
            _simulatedPhone = isPhone;
            Refresh();
        }

        public static Vector4? DevSimulatedSafeAreaInsets => _simulatedInsets;
        public static bool? DevSimulatedDeviceClass => _simulatedPhone;
#endif

        // ---- 说明 ----

        /// <summary>开发者面板显示的说明。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            var settings = SystemSettings.Current;
            var display = _inputs.Display;
            float ratio = Mathf.Max(display.x, display.y) / Mathf.Max(1f, Mathf.Min(display.x, display.y));
            sb.AppendLine($"Mode: {Mode} (design {DesignSize.x:F0}x{DesignSize.y:F0}); device: {(IsPhone ? "phone" : "non-phone")} " +
                          $"(display {display.x}x{display.y}, long/short {ratio:F2}, non-phone below {settings.NonPhoneAspectBelow:F2})");
            sb.AppendLine($"Screen: {ScreenSize.x}x{ScreenSize.y}; content {Format(ContentRect)}{(HasBars ? " (bars on both sides)" : "")}; safe {Format(SafeArea)}");
            sb.AppendLine($"UI scale: {UiScaleFor(ContentRect):F3} (design fits in the safe area); version {Version}");
            sb.AppendLine($"Orientation: {Orientation}{(CanLockOrientation ? "" : " (not locked on this platform)")}{(NeedsRotation ? "; asking to rotate the device" : "")}");
            if (SupportsDisplayOptions)
                sb.AppendLine($"Display: {CurrentDisplay}; options: {string.Join(", ", DisplayOptions())}");
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_simulatedInsets.HasValue || _simulatedPhone.HasValue)
                sb.AppendLine($"Simulated: {(_simulatedInsets.HasValue ? $"safe-area insets {_simulatedInsets.Value}" : "")}" +
                              $"{(_simulatedInsets.HasValue && _simulatedPhone.HasValue ? ", " : "")}{(_simulatedPhone.HasValue ? (_simulatedPhone.Value ? "phone" : "non-phone") : "")}");
#endif
            return sb.ToString().TrimEnd();
        }

        static string Format(Rect r) => $"({r.x:F0}, {r.y:F0}, {r.width:F0}x{r.height:F0})";

        // ---- 内部 ----

        /// <summary>核对一次（运行器每帧开头调，Bootstrap 应用配置后也调）：输入变了就重算、必要时重新锁方向、Version 加一、发布 ScreenChangedEvent。</summary>
        public static void Refresh()
        {
            var settings = SystemSettings.Current;
            var inputs = new Inputs
            {
                Mode = settings.ScreenMode,
                NonPhoneBelow = settings.NonPhoneAspectBelow,
                PortraitMaxAspect = settings.PortraitMaxAspect,
                Screen = new Vector2Int(Screen.width, Screen.height),
                Display = DisplayPixels(),
                RawSafeArea = RawSafeArea(),
                SettingsApplied = SystemSettings.IsApplied,
            };
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            inputs.ForcedDeviceClass = _simulatedPhone.HasValue ? (_simulatedPhone.Value ? 1 : 2) : 0;
#endif
            if (_initialized && inputs.Same(_inputs)) return;
            _initialized = true;
            _inputs = inputs;

            IsPhone = inputs.ForcedDeviceClass != 0 ? inputs.ForcedDeviceClass == 1 : IsPhoneShaped(inputs.Display, inputs.NonPhoneBelow);
            var content = PlanContentRect(inputs.Mode, inputs.Screen, inputs.PortraitMaxAspect);
            ContentRect = content;
            ViewportRect = inputs.Screen.x > 0 && inputs.Screen.y > 0
                ? new Rect(content.x / inputs.Screen.x, content.y / inputs.Screen.y, content.width / inputs.Screen.x, content.height / inputs.Screen.y)
                : new Rect(0f, 0f, 1f, 1f);
            var safe = Intersect(inputs.RawSafeArea, content);
            SafeArea = safe.width > 0f && safe.height > 0f ? safe : content;
            NeedsRotation = inputs.Mode == ScreenMode.Landscape && inputs.Screen.y > inputs.Screen.x && Application.isMobilePlatform && !CanLockOrientation;

            // 方向在 SystemSettings 应用之后才锁：之前的值是代码里的默认值，可能和这个游戏的模式不一样（会先锁错一次、转两下）；
            // 启动画面到这里之间的方向由 Player Settings 决定，出包前检查保证它和模式一致。
            var plan = PlanOrientation(inputs.Mode, IsPhone);
            Orientation = plan;
            if (inputs.SettingsApplied && (!_orientationApplied || !plan.Equals(_appliedPlan))) ApplyOrientation();

            Version++;
            EventBus.Global.Publish(new ScreenChangedEvent(inputs.Screen, ContentRect, SafeArea));
        }

        static Rect RawSafeArea()
        {
            var screen = new Rect(0f, 0f, Screen.width, Screen.height);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_simulatedInsets.HasValue)
            {
                var i = _simulatedInsets.Value;
                return Rect.MinMaxRect(screen.xMin + i.x, screen.yMin + i.y, screen.xMax - i.z, screen.yMax - i.w);
            }
#endif
            return Screen.safeArea;
        }

        /// <summary>判断设备形状用的显示器像素：原生手机是整块屏幕（分屏、转屏都不影响），其他平台是窗口。</summary>
        static Vector2Int DisplayPixels()
        {
            if (CanLockOrientation && Display.main != null && Display.main.systemWidth > 0 && Display.main.systemHeight > 0)
                return new Vector2Int(Display.main.systemWidth, Display.main.systemHeight);
            return new Vector2Int(Screen.width, Screen.height);
        }

        /// <summary>按 Orientation 锁方向（只在原生手机上：其他平台没有方向；Editor 里写这些会改到 Player Settings）。</summary>
        static void ApplyOrientation()
        {
            if (!CanLockOrientation) return;
            var plan = Orientation;
            _orientationApplied = true;
            _appliedPlan = plan;
            _reapplies = 0;
            _nextReapply = Time.realtimeSinceStartup + ReapplySeconds;
            bool forced = SetOrientation(plan);
            GameLog.Info($"[Screen] Orientation locked to {plan} ({Mode} mode, {(IsPhone ? "phone" : "non-phone")})" +
                         (forced ? $"; the screen is {Screen.width}x{Screen.height}, turning it first." : "."));
        }

        /// <summary>
        /// 只竖屏：固定竖屏。横屏（左右两个横向）：自动旋转，只在两个横向之间转——Unity 自己按传感器判断设备朝向、给系统发固定方向的请求，
        /// 设备拿着的朝向不在允许的范围里时它**停在当前方向不转**（在测试机上实测：平板路径竖着拿、锁横屏，屏幕一直竖着）。
        /// 所以屏幕现在是竖的就先强制成固定横向（LandscapeLeft），转过去以后 Watch 再放回自动旋转（之后左右两个横向都能转）。
        /// 一帧里只设一次 Screen.orientation：同一帧先设固定横向再设自动旋转，测试机上系统收到的是固定横向。返回是不是先强制了固定方向。
        /// </summary>
        static bool SetOrientation(OrientationPlan plan)
        {
            Screen.autorotateToPortrait = plan.Portrait;
            Screen.autorotateToPortraitUpsideDown = false;
            Screen.autorotateToLandscapeLeft = plan.Landscape;
            Screen.autorotateToLandscapeRight = plan.Landscape;
            _forcedFixed = false;
            if (plan.Portrait && !plan.Landscape)
            {
                Screen.orientation = ScreenOrientation.Portrait;
                return false;
            }
            if (Screen.height > Screen.width && !plan.Portrait)
            {
                Screen.orientation = ScreenOrientation.LandscapeLeft;
                _forcedFixed = true;
                _releaseAt = Time.realtimeSinceStartup + ReleaseDelaySeconds;
                return true;
            }
            Screen.orientation = ScreenOrientation.AutoRotation;
            return false;
        }

        /// <summary>
        /// 每帧核对（运行器调用），只在原生手机上、锁过方向之后：
        /// - 自动旋转的设置被绕过入口改掉的，打 [Screen] 错误并改回；
        /// - 先强制了固定横向的（SetOrientation），屏幕转过去、并且过了 ReleaseDelaySeconds 以后放回自动旋转（左右两个横向都能转）；
        /// - 屏幕的实际方向一直不在允许的范围里（锁了、系统没跟着转），每隔 ReapplySeconds 再锁一次，最多 MaxReapplies 次，还不行打 [Screen] 警告。
        /// </summary>
        internal static void Watch()
        {
            if (!CanLockOrientation || !_orientationApplied) return;
            var plan = Orientation;
            if (Screen.autorotateToPortrait != plan.Portrait || Screen.autorotateToPortraitUpsideDown || Screen.autorotateToLandscapeLeft != plan.Landscape ||
                Screen.autorotateToLandscapeRight != plan.Landscape)
            {
                GameLog.Error($"[Screen] Auto-rotation settings were changed outside GameScreen (portrait {Screen.autorotateToPortrait}, " +
                              $"landscape {Screen.autorotateToLandscapeLeft}/{Screen.autorotateToLandscapeRight}, expected {plan}); restored. Use GameScreen instead.");
                ApplyOrientation();
                return;
            }

            bool portraitScreen = Screen.height > Screen.width;
            float now = Time.realtimeSinceStartup;
            if (portraitScreen ? plan.Portrait : plan.Landscape)
            {
                _reapplies = 0;
                if (_forcedFixed && now >= _releaseAt)
                {
                    _forcedFixed = false;
                    Screen.orientation = ScreenOrientation.AutoRotation;
                    GameLog.Info($"[Screen] The screen turned to {(portraitScreen ? "portrait" : "landscape")}; back to auto-rotation within {plan}.");
                }
                return;
            }
            if (now < _nextReapply || _reapplies > MaxReapplies) return;
            _nextReapply = now + ReapplySeconds;
            _reapplies++;
            if (_reapplies <= MaxReapplies)
            {
                GameLog.Info($"[Screen] The screen is still {(portraitScreen ? "portrait" : "landscape")} ({Screen.width}x{Screen.height}) but {plan} is locked; locking again ({_reapplies}/{MaxReapplies}).");
                SetOrientation(plan);
            }
            else
            {
                GameLog.Warn($"[Screen] The screen is still {(portraitScreen ? "portrait" : "landscape")} ({Screen.width}x{Screen.height}) after locking {plan} {MaxReapplies + 1} times; giving up.");
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _initialized = false;
            _inputs = default;
            Version = 0;
            Orientation = default;
            _orientationApplied = false;
            _appliedPlan = default;
            _reapplies = 0;
            _nextReapply = 0f;
            _forcedFixed = false;
            _releaseAt = 0f;
            IsPhone = true;
            NeedsRotation = false;
            ViewportRect = new Rect(0f, 0f, 1f, 1f);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _simulatedInsets = null;
            _simulatedPhone = null;
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            Refresh();
            var go = new GameObject("[GameScreen]");
            Object.DontDestroyOnLoad(go);
            go.AddComponent<GameScreenRunner>();
        }
    }
}
