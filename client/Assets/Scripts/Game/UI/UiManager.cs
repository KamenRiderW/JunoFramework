using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Input;
using JunoFramework.Game.Quality;
using JunoFramework.Game.UI.Controls;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 界面系统：管所有窗口的打开、叠放和关闭，返回键先给最上面的窗口。
    /// 通过 Services.Ui 取。常驻（DontDestroyOnLoad），由 Bootstrap 最先从预制体 Assets/Prefabs/Boot/UiRoot.prefab 创建，不依赖 Addressables。
    /// - **UI 相机**：预制体里的 UICamera，渲染 UI 层和提示层（Notice）。跟着"当前的主相机"：平时是当前场景的主相机（标成 MainCamera 的），
    ///   Loading 显示时是 Loading 相机（这时只渲染 Loading 自己的界面层和提示层，旧场景的界面不会透出来）。Loading 显示期间场景主相机保持开启
    ///   （Camera.main 照常能用）但什么都不画（cullingMask = 0、纯色清屏、不做后处理），隐藏时还原。
    ///  **两种结构**（按屏幕模式定，见 SeparateCameraBlocker）：横屏模式（画面在所有设备上都铺满）下 UI 相机是单独的基础相机，
    ///   在主相机之后画（深度 SeparateCameraDepth）、不清屏、直接画到屏幕上，始终是原分辨率，3D 主相机按画质档位降分辨率（GameQuality）；
    ///   竖屏模式下 UI 相机是叠加相机，放进所跟的主相机的相机栈，界面跟着 3D 一起降分辨率（画面不铺满时 URP 14 要先把视口不是整屏的基础相机
    ///   画到中间贴图，单独画会盖掉主相机的画面）。UI 相机用界面渲染器（不带任何效果），不开 HDR、MSAA、后处理、深度图和不透明贴图。
    /// - **层和栈**（都走 UI 相机，排序从小到大）：操作层 -100（触屏控件，不进栈）→ 场景自己的界面 0–999（画布上挂 UiCanvasBinder）
    ///   → **窗口栈** 1000 起（窗口、弹窗、确认框，按打开的先后）→ 过渡挡板 19000 → **系统栈** 20000 起（框架的系统提示）
    ///   → Loading 的表现层 29000 / Loading 界面 30000 → 提示层 31000（渲染层 Notice，Loading 期间也画）。开发者界面不走相机，在最上面。
    ///   放进哪个栈由接口决定：OpenAsync / ConfirmAsync 是窗口栈，OpenSystemAsync / SystemConfirmAsync 是系统栈（只给框架用）。
    /// - **打开**：按 key 打开，每个界面用自己的作用域加载；显示顺序是调用的先后（不是加载完的先后）。一份的界面已经在栈里就回到它（关掉它上面的）、调 OnReopen；
    ///   打开途中它下面的界面（调用时的栈顶）被关了、或者切了场景（窗口栈、操作层），这一次作废。
    /// - **关闭就是出栈**：关一个界面先从栈顶往下关掉它上面的，再关它；每个界面关闭时 Lifetime 当场取消 → OnClose → 撤销挡住玩法输入 → 销毁 → 释放资源，同一帧生效。
    /// - **过渡挡板**（防止同时点两下）：窗口栈的界面正在打开时挡住窗口栈和下面的点击，挡到打开完的下一帧（UiTransitionBlocker）。
    /// - **返回键**：系统栈最上面处理返回键的 → 窗口正在打开时取消最近一次打开 → 窗口栈最上面处理返回键的 → 当前场景的 SceneEntry.OnBack
    ///   （第 5 项补充 2）；Loading 显示时、开发者界面挡着时不处理。
    /// - **切场景**：SceneLoader 在旧场景 OnExit 之后 CloseSceneUi（窗口栈、操作层；系统栈、提示层不关），新场景加载完调 AdoptScene
    ///   （找主相机、让场景相机不渲染 UI、提示、Loading 和两边填充的层）。
    /// - **屏幕适配**：UI 相机的视口跟着 GameScreen 的画面区域；各层画布挂 UiScreenFit（按设计区和安全区缩放）。
    /// 失败处理：界面打不开（key 写错、预制体上没有 UiPanel、类型 / 参数 / 层不对、OnOpen 抛异常）是本地配置类失败：打 [UI] 错误日志，开发者模式另外弹详情，返回 null。
    /// 仅限主线程。
    /// </summary>
    public sealed class UiManager : MonoBehaviour
    {
        public const int UiRenderLayer = 5;
        public const string LoadingStageLayerName = "LoadingStage";
        public const string LoadingUiLayerName = "LoadingUI";

        /// <summary>提示层的渲染层（第 10 层）：UI 相机平时和 Loading 时都渲染它。</summary>
        public const string NoticeLayerName = "Notice";

        /// <summary>画面区域两边填充的渲染层（第 11 层，ScreenFrame 的相机只渲染它）。</summary>
        public const string ScreenFrameLayerName = "ScreenFrame";

        /// <summary>操作层（触屏控件）：在场景自己的界面下面。</summary>
        public const int ControlsSorting = -100;

        /// <summary>场景自己的界面用 0 到这个值的排序。</summary>
        public const int SceneSortingMax = 999;

        /// <summary>窗口栈的起点：第 i 个界面占 WindowSorting + 10i 起的 10 个号（UiStack）。</summary>
        public const int WindowSorting = 1000;

        /// <summary>过渡挡板：在窗口栈上面、系统栈下面。也是窗口栈排序号的上限。</summary>
        public const int BlockerSorting = 19000;

        /// <summary>系统栈的起点（框架的系统提示）。</summary>
        public const int SystemSorting = 20000;

        public const int LoadingViewSorting = 29000;
        public const int LoadingSorting = 30000;

        /// <summary>可互换加载界面窗口的排序起点（保留 30001–30999，在提示层 31000 之下）。</summary>
        public const int LoadingInterfaceSorting = 30001;

        /// <summary>提示层：在 Loading 界面之上（开发者界面不走相机，永远在最上面）。</summary>
        public const int NoticeSorting = 31000;

        /// <summary>UI 相机单独画时（横屏结构）的深度：在场景主相机、Loading 相机（100）之后。游戏自己加的基础相机深度要小于它。</summary>
        public const float SeparateCameraDepth = 1000f;

        /// <summary>走 UI 相机的画布离相机的距离。</summary>
        public const float PlaneDistance = 100f;
        public const string ConfirmPopupKey = FrameworkKeys.UI_ConfirmPopup;
        public const string ToastKey = FrameworkKeys.UI_Toast;

        /// <summary>打开的去处（调用的接口决定）。</summary>
        enum Target
        {
            Window,
            System,
            Controls,
            Notice,
        }

        enum OpenOutcome
        {
            Failed,
            Opened,

            /// <summary>类型或参数不对（等着同一个 key 的那一次自己再开：它的可能是对的，B2）。</summary>
            WrongArgs,

            /// <summary>被调用方自己的 ct 取消（等着的那一次自己再开）。</summary>
            CallerCancelled,

            /// <summary>作废：下面的界面被关了、切了场景、返回键取消。</summary>
            Voided,
        }

        /// <summary>一次正在进行的打开（加载预制体那一段）。</summary>
        sealed class Opening
        {
            public string Key;
            public Target Target;
            public long Seq;
            public UiPanel Anchor;
            public float Since;
            public CancellationTokenSource Cts;
            public bool CancelledByBack;
            public OpenOutcome Outcome = OpenOutcome.Failed;
            public readonly UniTaskCompletionSource Done = new UniTaskCompletionSource();
        }

        /// <summary>一次打开的计时（慢打开诊断用）。</summary>
        /// <remarks>
        /// 只在诊断开着的入口才读时钟。
        /// 没走到的段先等于上一段的结束，算出来是 0。
        /// 只在本地变量里传递，正常打开路径不构造日志字符串。
        /// </remarks>
        struct OpenTiming
        {
            public bool Enabled;
            public double Start;
            public double WaitEnd;
            public double ReopenEnd;
            public double LoadEnd;
            public bool LoadEnded;
            public double InstantiateEnd;
            public double OnOpenEnd;
            public double End;

            /// <summary>入口采样：诊断开着才开始计时。</summary>
            public static OpenTiming Begin(bool enabled)
            {
                double start = enabled ? Now() : 0;
                return new OpenTiming
                {
                    Enabled = enabled, Start = start, WaitEnd = start, ReopenEnd = start,
                    LoadEnd = start, InstantiateEnd = start, OnOpenEnd = start, End = start,
                };
            }
        }

        [SerializeField] Camera _camera;

        [Tooltip("界面打开要等的时候（过渡挡板上）转圈用的点的图。随包（UiRoot 是 Boot 的预制体）；不填就不显示转圈。")]
        [SerializeField] Sprite _openingIndicatorDot;

        [Tooltip("转圈的颜色（一圈由淡到浓，透明度按它的乘）。")]
        [SerializeField] Color _openingIndicatorColor = Color.white;

        RectTransform _controlsRoot;
        RectTransform _noticeRoot;
        UiStack _windows;
        UiStack _system;
        UiTransitionBlocker _blocker;
        readonly List<UiPanel> _loose = new List<UiPanel>(); // 操作层、提示层（不进栈）
        readonly Dictionary<string, Opening>[] _opening = { new Dictionary<string, Opening>(), new Dictionary<string, Opening>(), new Dictionary<string, Opening>(), new Dictionary<string, Opening>() };
        readonly List<Opening> _pending = new List<Opening>();
        IAssetManager _assets;
        int _generation;
        long _seq;
        bool _closingScene;
        static bool _quitting;

        GameObject _loadingWindowRoot;
        ILoadingInterfaceCallbacks _loadingWindowCallbacks;
        bool _loadingWindowBound;

        Camera _sceneCamera;
        MutedCamera _muted;
        Camera _loadingCamera;
        Camera _attachedTo;
        bool _separate;

        public static UiManager Instance { get; private set; }

        /// <summary>UI 相机。</summary>
        public Camera Camera => _camera;

        /// <summary>当前场景的主相机（AdoptScene 找到的），没有时为 null。</summary>
        public Camera SceneCamera => _sceneCamera;

        /// <summary>UI 相机现在跟着哪个主相机（叠加结构时在它的相机栈里，单独画时在它之后画），没有时为 null。</summary>
        public Camera AttachedCamera => _attachedTo;

        /// <summary>UI 相机是单独的基础相机（横屏结构：直接画到屏幕、始终原分辨率）；false 时是叠在主相机上的叠加相机。</summary>
        public bool UsesSeparateCamera => _separate;

        /// <summary>
        /// UI 相机为什么不能单独画（能的时候是 null）：竖屏模式（一个游戏一种模式；竖屏时界面跟着 3D 一起降，同样的设置在各种设备上效果一致）、
        /// 两边有填充（视口不是整屏）、平台的屏幕要先经过一次 sRGB 转换（URP 会让每台基础相机先画到中间贴图，单独画会盖掉主相机的画面）。
        /// </summary>
        public static string SeparateCameraBlocker
        {
            get
            {
                if (GameScreen.Mode != ScreenMode.Landscape) return "portrait mode";
                if (GameScreen.HasBars) return "bars beside the content";
                if (Display.main.requiresSrgbBlitToBackbuffer) return "the back buffer needs an sRGB blit on this platform";
                return null;
            }
        }

        /// <summary>UI 相机跟着这台相机，而且结构是对的（叠加：在它的相机栈里；单独画：是基础相机、不在它的栈里）。</summary>
        public bool IsAttachedTo(Camera baseCamera)
        {
            if (baseCamera == null || _attachedTo != baseCamera || _camera == null) return false;
            if (!_camera.TryGetComponent<UniversalAdditionalCameraData>(out var uiData)) return false;
            bool stacked = baseCamera.TryGetComponent<UniversalAdditionalCameraData>(out var data) && data.cameraStack.Contains(_camera);
            return _separate ? uiData.renderType == CameraRenderType.Base && !stacked : uiData.renderType == CameraRenderType.Overlay && stacked;
        }

        /// <summary>Loading 正在显示（UI 相机挂在 Loading 相机上）。</summary>
        public bool IsLoadingActive => _loadingCamera != null;

        public static int LoadingStageLayer => LayerMask.NameToLayer(LoadingStageLayerName);
        public static int LoadingUiLayer => LayerMask.NameToLayer(LoadingUiLayerName);
        public static int NoticeRenderLayer => LayerMask.NameToLayer(NoticeLayerName);
        public static int ScreenFrameRenderLayer => LayerMask.NameToLayer(ScreenFrameLayerName);

        /// <summary>UI 相机平时渲染的层：UI + 提示层。</summary>
        public static int NormalCameraMask => (1 << UiRenderLayer) | LayerBit(NoticeRenderLayer);

        /// <summary>UI 相机在 Loading 显示时渲染的层：Loading 界面层 + 提示层。</summary>
        public static int LoadingCameraMask => LayerBit(LoadingUiLayer) | LayerBit(NoticeRenderLayer);

        /// <summary>这一层的界面放在哪个渲染层：提示层是 Notice，其余是 UI。</summary>
        public static int RenderLayerOf(UiLayer layer) => layer == UiLayer.Notice ? NoticeRenderLayer : UiRenderLayer;

        /// <summary>从预制体创建；已存在则直接返回。</summary>
        public static UiManager EnsureCreated(UiManager prefab)
        {
            if (Instance != null) return Instance;
            if (prefab == null) throw new InvalidOperationException("UiRoot prefab is not assigned (Bootstrap).");
            var ui = Instantiate(prefab);
            ui.name = prefab.name;
            DontDestroyOnLoad(ui.gameObject);
            return ui;
        }

        /// <summary>Addressables 初始化后由 Bootstrap 调用；之前 OpenAsync 会失败。</summary>
        public void Bind(IAssetManager assets) => _assets = assets ?? throw new ArgumentNullException(nameof(assets));

        // ---- 加载界面窗口单槽 ----

        /// <summary>加载界面窗口槽是否占用。</summary>
        public bool HasLoadingWindow => _loadingWindowBound;

        /// <summary>加载界面窗口槽当前的根节点；没有时为 null。</summary>
        public GameObject LoadingWindowRoot => _loadingWindowRoot;

        /// <summary>
        /// 打开单槽加载界面窗口（仅框架 Loading 宿主用）：把根/子画布绑到 LoadingUI 层（30001 起，保留到 30999），
        /// 由 UI 相机渲染；CloseSceneUi 不关闭它，跨场景常驻。根节点应该已经激活。
        /// </summary>
        public void OpenLoadingWindow(GameObject root, ILoadingInterfaceCallbacks callbacks)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (_loadingWindowBound && !object.ReferenceEquals(_loadingWindowRoot, root) && _loadingWindowRoot != null)
            {
                GameLog.Error($"[Loading] A loading interface window '{_loadingWindowRoot.name}' is already open; " +
                              $"refusing to open '{root.name}' in the single slot. Replace it instead.");
                return;
            }
            _loadingWindowRoot = root;
            _loadingWindowCallbacks = callbacks;
            _loadingWindowBound = true;
            BindLoadingWindow(root);
        }

        /// <summary>替换单槽里的加载界面窗口（同帧交接用）；旧根节点由本方法停用，callbacks 为 null 时沿用原来的回调。</summary>
        public void ReplaceLoadingWindow(GameObject root, ILoadingInterfaceCallbacks callbacks = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            GameObject previous = _loadingWindowBound && _loadingWindowRoot != null && !object.ReferenceEquals(_loadingWindowRoot, root)
                ? _loadingWindowRoot
                : null;
            if (callbacks != null) _loadingWindowCallbacks = callbacks;
            _loadingWindowRoot = root;
            _loadingWindowBound = true;
            BindLoadingWindow(root);
            if (previous != null && previous.activeSelf) previous.SetActive(false);
        }

        /// <summary>关闭单槽里的加载界面窗口：清槽并停用该根节点（不销毁，由宿主处理生命周期）。</summary>
        public void CloseLoadingWindow(GameObject root)
        {
            if (!_loadingWindowBound) return;
            if (_loadingWindowRoot != null && !object.ReferenceEquals(_loadingWindowRoot, root)) return;
            GameObject closing = _loadingWindowRoot;
            _loadingWindowRoot = null;
            _loadingWindowCallbacks = null;
            _loadingWindowBound = false;
            if (closing != null && closing.activeSelf) closing.SetActive(false);
        }

        /// <summary>窗口组件被外部销毁/失活时调用：active 窗口丢失则清槽、记一次错误并通知宿主回退。</summary>
        internal void NotifyLoadingWindowLost(LoadingInterfaceWindow window)
        {
            if (!_loadingWindowBound) return;
            if (window == null) return;
            if (_loadingWindowRoot != null && !object.ReferenceEquals(window.gameObject, _loadingWindowRoot)) return;
            HandleLoadingWindowLost(window);
        }

        void HandleLoadingWindowLost(LoadingInterfaceWindow window)
        {
            if (!_loadingWindowBound) return;
            ILoadingInterfaceCallbacks callbacks = _loadingWindowCallbacks;
            GameObject root = _loadingWindowRoot;
            _loadingWindowRoot = null;
            _loadingWindowCallbacks = null;
            _loadingWindowBound = false;
            if (_quitting) return;
            string name = window != null ? window.name : root != null ? root.name : "(destroyed)";
            GameLog.Error($"[Loading] Loading interface window '{name}' was destroyed or deactivated outside the loading host; " +
                          "falling back to FrameworkPublic.");
            if (callbacks == null) return;
            try
            {
                callbacks.WindowLost(window);
            }
            catch (Exception e)
            {
                GameLog.Exception(e);
            }
        }

        void BindLoadingWindow(GameObject root)
        {
            if (root == null) return;
            int maxExtra = NoticeSorting - 1 - LoadingInterfaceSorting;
            bool boundAny = false;
            foreach (Canvas canvas in root.GetComponentsInChildren<Canvas>(true))
            {
                Transform parent = canvas.transform.parent;
                if (parent != null && parent.GetComponentInParent<Canvas>(true) != null) continue; // 嵌套画布跟根画布走
                boundAny = true;
                int current = canvas.sortingOrder;
                int extra = current >= LoadingInterfaceSorting && current < NoticeSorting
                    ? current - LoadingInterfaceSorting
                    : current;
                int order = LoadingInterfaceSorting + Mathf.Clamp(extra, 0, maxExtra);
                BindCanvas(canvas, LoadingUiLayer, order);
            }
            if (!boundAny) SetLayerRecursively(root, LoadingUiLayer);
        }

        void CheckLoadingWindowSlot()
        {
            if (!_loadingWindowBound) return;
            if (_loadingWindowRoot == null || !_loadingWindowRoot.activeInHierarchy)
                HandleLoadingWindowLost(null);
        }

        // ---- 打开 ----

        /// <summary>
        /// 按 key 打开界面，放进窗口栈（预制体根节点上要有 UiPanel，声明的层是 Window）。一份的界面已经在栈里：关掉它上面的、调 OnReopen，返回它。
        /// 同一个 key 正在打开：等那一次开完再来一遍（那一次因为参数、类型不对或者被它自己的 ct 取消而没开成时，这一次自己开）。
        /// 打不开：打 [UI] 错误日志（开发者模式弹详情），返回 null。打开途中它下面的界面被关了、切了场景、按了返回键：作废，返回 null。
        /// ct 取消：抛取消异常。带类型参数的界面（UiPanel&lt;TArgs&gt;）参数不是 TArgs 也不是 null：按打不开处理（已经开着时不调 OnReopen、不关它上面的）。
        /// </summary>
        public UniTask<UiPanel> OpenAsync(string key, object args = null, CancellationToken ct = default) => OpenCoreAsync(key, args, ct, null, Target.Window);

        /// <summary>打开并要求是 T 类型；类型不对按打不开处理（在实例化、调 OnReopen 之前查，不碰已经开着的界面）。</summary>
        public async UniTask<T> OpenAsync<T>(string key, object args = null, CancellationToken ct = default) where T : UiPanel =>
            (T)await OpenCoreAsync(key, args, ct, typeof(T), Target.Window);

        /// <summary>
        /// 打开带类型参数的界面（UiPanel&lt;TArgs&gt;）：参数类型和界面要的不一样时编译不过。
        /// 其余和 OpenAsync&lt;T&gt; 一样（预制体上不是 TPanel 按打不开处理）。
        /// </summary>
        public UniTask<TPanel> OpenAsync<TPanel, TArgs>(string key, TArgs args, CancellationToken ct = default) where TPanel : UiPanel<TArgs> =>
            OpenAsync<TPanel>(key, args, ct);

        /// <summary>
        /// 打开框架的系统提示，放进系统栈（只给框架用：断线遮罩等）。窗口栈的开关、切场景都不影响系统栈；不立过渡挡板。其余和 OpenAsync 一样。
        /// </summary>
        public UniTask<UiPanel> OpenSystemAsync(string key, object args = null, CancellationToken ct = default) => OpenCoreAsync(key, args, ct, null, Target.System);

        /// <summary>打开操作层的界面（触屏控件，声明的层是 Controls）：不进栈、不立过渡挡板，切场景时关掉（打开途中切了场景就作废）。</summary>
        public UniTask<UiPanel> OpenControlsAsync(string key, CancellationToken ct = default) => OpenCoreAsync(key, null, ct, null, Target.Controls);

        async UniTask<UiPanel> OpenCoreAsync(string key, object args, CancellationToken ct, Type expected, Target target)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("UI key is null or empty.", nameof(key)); // 不是一次打开，不记；诊断从这行之后开始
            var timing = OpenTiming.Begin(DiagnosticsEnabled);
            var stack = StackOf(target);
            var anchor = stack?.Top;
            int generation = _generation;
            bool sceneBound = IsSceneBound(target);
            if (sceneBound && _closingScene)
            {
                GameLog.Info($"[UI] Not opening '{key}': the scene's UI is being closed.");
                FinishNow(ref timing, key, target, "Skipped");
                return null;
            }
            bool blocks = target == Target.Window;
            // 挡板在 try 之外（既有边界）：它抛异常时不算一次打开、不记诊断（plan 第 11 节）。
            if (blocks) _blocker.Raise();
            try
            {
                while (true)
                {
                    var existing = FindIn(target, key);
                    if (existing != null && !existing.AllowMultiple)
                    {
                        var problem = Mismatch(key, existing, args, expected, target, out bool wrongArgs);
                        if (problem != null)
                        {
                            Fail(key, new InvalidOperationException(problem));
                            FinishNow(ref timing, key, target, wrongArgs ? "WrongArgs" : "Failed");
                            return null;
                        }
                        ReturnTo(existing);
                        SafeCall(existing, "OnReopen", () => existing.OnReopen(args)); // OnReopen 抛异常时 SafeCall 打 Error，这里照常记 Reopened/ClosedItself
                        timing.ReopenEnd = timing.Enabled ? Now() : 0;
                        timing.End = timing.ReopenEnd;
                        bool closed = existing.IsClosed;
                        Finish(key, target, closed ? "ClosedItself" : "Reopened", timing);
                        return closed ? null : existing;
                    }
                    if (!_opening[(int)target].TryGetValue(key, out var pending)) break;
                    try
                    {
                        await pending.Done.Task.AttachExternalCancellation(ct);
                    }
                    catch (OperationCanceledException)
                    {
                        timing.WaitEnd = timing.Enabled ? Now() : 0;
                        timing.End = timing.WaitEnd;
                        Finish(key, target, "Cancelled", timing);
                        throw;
                    }
                    timing.WaitEnd = timing.Enabled ? Now() : 0;
                    if (IsVoid(sceneBound, anchor, generation))
                    {
                        FinishNow(ref timing, key, target, "Voided");
                        return null;
                    }
                    // 先开的那一次开成了：再来一遍（一份的回到它，多份的再开一个）。参数、类型不对或者被它自己的 ct 取消：这一次自己开（B2）。
                    // 别的（作废、key 写错、OnOpen 抛异常）这一次也不开，不重复报错。
                    if (pending.Outcome != OpenOutcome.Opened && pending.Outcome != OpenOutcome.WrongArgs && pending.Outcome != OpenOutcome.CallerCancelled)
                    {
                        FinishNow(ref timing, key, target, "Skipped");
                        return null;
                    }
                }
                if (_assets == null)
                {
                    Fail(key, new InvalidOperationException("The UI system is not bound to an asset manager yet (Bootstrap has not finished)."));
                    FinishNow(ref timing, key, target, "Failed");
                    return null;
                }
                return await LoadAndOpenAsync(key, args, ct, expected, target, stack, anchor, generation, timing);
            }
            catch (OperationCanceledException)
            {
                // 等待路径/加载路径已经记过 Cancelled；入口的取消原样抛，不再记（一次调用最多一条）。
                throw;
            }
            catch (Exception)
            {
                // 只发生在入口代码、还没记过的异常：记 Failed 后原样抛。
                FinishNow(ref timing, key, target, "Failed");
                throw;
            }
            finally
            {
                if (blocks) _blocker.Release();
            }
        }

        async UniTask<UiPanel> LoadAndOpenAsync(string key, object args, CancellationToken ct, Type expected, Target target, UiStack stack, UiPanel anchor, int generation, OpenTiming timing)
        {
            var opening = new Opening
            {
                Key = key, Target = target, Seq = ++_seq, Anchor = anchor, Since = Time.realtimeSinceStartup,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(ct),
            };
            AssetScope scope = null;
            bool handedOver = false;
            string outcome = "Failed"; // 结局标签只在日志里用，OpenOutcome 不改
            try
            {
                // 作用域也在 try 里建：建失败时 finally 照样会完成 Done、清掉登记，同 key 的下一次打开不会等一个永远不完成的打开。
                scope = _assets.CreateScope("UI " + key);
                _opening[(int)target][key] = opening;
                _pending.Add(opening);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (_devOpenDelay > 0f) await UniTask.Delay(TimeSpan.FromSeconds(_devOpenDelay), DelayType.Realtime, cancellationToken: opening.Cts.Token);
#endif
                var prefab = await scope.LoadAsync<GameObject>(key, opening.Cts.Token);
                MarkLoadEnd(ref timing);
                timing.LoadEnded = true;
                if (IsVoid(IsSceneBound(target), anchor, generation))
                {
                    opening.Outcome = OpenOutcome.Voided;
                    outcome = "Voided";
                    GameLog.Info($"[UI] Opening '{key}' was dropped: {(anchor != null && anchor.IsClosed ? $"the panel below it ('{anchor.Key}') closed" : "the scene changed")} while it loaded.");
                    return null;
                }
                var template = prefab.GetComponent<UiPanel>();
                if (template == null) throw new InvalidOperationException($"'{key}' has no UiPanel component on its root.");
                var problem = Mismatch(key, template, args, expected, target, out bool wrongArgs);
                if (problem != null)
                {
                    if (wrongArgs) opening.Outcome = OpenOutcome.WrongArgs;
                    outcome = wrongArgs ? "WrongArgs" : "Failed";
                    Fail(key, new InvalidOperationException(problem));
                    return null;
                }

                var go = Instantiate(prefab, RootOf(target), false);
                SetLayerRecursively(go, target == Target.Notice ? NoticeRenderLayer : UiRenderLayer);
                var panel = go.GetComponent<UiPanel>();
                panel.Key = key;
                panel.Scope = scope;
                panel.Seq = opening.Seq;
                handedOver = true;
                if (stack != null)
                {
                    UiStack.PrepareCanvas(panel);
                    stack.Insert(panel);
                }
                else
                {
                    _loose.Add(panel);
                    panel.SortingOrder = SortingOf(panel.Layer);
                    go.transform.SetAsLastSibling();
                }
                if (panel.BlocksGameplayInput) panel.InputBlock = GameInput.Block($"UI '{key}' is open", panel.Lifetime);
                GameLog.Info($"[UI] Opened '{key}' ({Where(panel)}).");
                timing.InstantiateEnd = timing.Enabled ? Now() : 0;
                try
                {
                    try
                    {
                        panel.OnOpen(args);
                    }
                    finally
                    {
                        // OnOpen 段只算 OnOpen 调用本身：先记结束，再 Close + Fail。
                        timing.OnOpenEnd = timing.Enabled ? Now() : 0;
                    }
                }
                catch (Exception e)
                {
                    outcome = "Failed";
                    Close(panel);
                    Fail(key, new InvalidOperationException($"{panel.GetType().Name}.OnOpen threw; the panel was closed.", e));
                    return null;
                }
                if (panel.IsClosed) // OnOpen 里自己关掉了（例：服务没建好）
                {
                    outcome = "ClosedItself";
                    return null;
                }
                opening.Outcome = OpenOutcome.Opened;
                outcome = "Opened";
                return panel;
            }
            catch (OperationCanceledException)
            {
                if (!timing.LoadEnded)
                {
                    // 取消发生在加载返回之前（含 DevSimulateOpenDelay）：这段算进 load。
                    MarkLoadEnd(ref timing);
                }
                if (ct.IsCancellationRequested)
                {
                    opening.Outcome = OpenOutcome.CallerCancelled;
                    outcome = "Cancelled";
                    throw;
                }
                opening.Outcome = OpenOutcome.Voided;
                outcome = "Voided";
                GameLog.Info($"[UI] Opening '{key}' was cancelled ({(opening.CancelledByBack ? "back key" : "the panel below it closed or the scene changed")}).");
                return null;
            }
            catch (Exception e)
            {
                if (!timing.LoadEnded)
                {
                    // 加载本身失败（例：key 写错）：把尝试的时长算进 load。
                    MarkLoadEnd(ref timing);
                }
                outcome = "Failed";
                Fail(key, e);
                return null;
            }
            finally
            {
                MarkEnd(ref timing); // 清理之前取，日志清理之后打
                if (!handedOver) scope?.Dispose();
                if (_opening[(int)target].TryGetValue(key, out var current) && current == opening) _opening[(int)target].Remove(key);
                _pending.Remove(opening);
                opening.Cts.Dispose();
                opening.Done.TrySetResult();
                Finish(key, target, outcome, timing);
            }
        }

        /// <summary>界面和这一次打开对不上的地方（声明的层和接口、期望的类型、参数），对得上返回 null。wrongArgs：是类型或参数不对。</summary>
        static string Mismatch(string key, UiPanel panel, object args, Type expected, Target target, out bool wrongArgs)
        {
            wrongArgs = false;
            var layer = panel.Layer;
            bool layerOk = target == Target.Notice ? layer == UiLayer.Notice : target == Target.Controls ? layer == UiLayer.Controls : layer == UiLayer.Window;
            if (!layerOk)
                return $"'{key}' ({panel.GetType().Name}) is a {layer} panel; open it with " +
                       (layer == UiLayer.Notice ? "ShowToast" : layer == UiLayer.Controls ? "OpenControlsAsync" : "OpenAsync / OpenSystemAsync") + ".";
            wrongArgs = true;
            if (expected != null && !expected.IsInstanceOfType(panel)) return $"'{key}' is a {panel.GetType().Name}, not a {expected.Name}.";
            if (!panel.AcceptsArgs(args))
                return $"'{key}' ({panel.GetType().Name}) takes {panel.ArgsType?.Name} as its open args, not {args?.GetType().Name ?? "null"}.";
            wrongArgs = false;
            return null;
        }

        static bool IsSceneBound(Target target) => target == Target.Window || target == Target.Controls;

        /// <summary>这一次打开（调用时记下的底和场景代数）还算不算数：底被关了，或者跟着场景的界面切了场景，就作废。</summary>
        bool IsVoid(bool sceneBound, UiPanel anchor, int generation) =>
            (sceneBound && generation != _generation) || (anchor != null && anchor.IsClosed);

        UiStack StackOf(Target target) => target == Target.Window ? _windows : target == Target.System ? _system : null;

        RectTransform RootOf(Target target) =>
            target == Target.Window ? _windows.Root : target == Target.System ? _system.Root : target == Target.Controls ? _controlsRoot : _noticeRoot;

        UiPanel FindIn(Target target, string key)
        {
            var stack = StackOf(target);
            if (stack != null) return stack.Find(key);
            var layer = target == Target.Notice ? UiLayer.Notice : UiLayer.Controls;
            for (int i = _loose.Count - 1; i >= 0; i--)
                if (!_loose[i].IsClosed && _loose[i].Key == key && _loose[i].Layer == layer) return _loose[i];
            return null;
        }

        /// <summary>回到已经开着的界面：在栈里的关掉它上面的；不进栈的提到同层最上面。</summary>
        void ReturnTo(UiPanel panel)
        {
            if (panel.Stack != null) CloseAbove(panel);
            else panel.transform.SetAsLastSibling();
        }

        static string Where(UiPanel panel) => panel.Stack != null ? $"{panel.Stack.Name}, sorting {panel.SortingOrder}" : $"{panel.Layer} layer";

        // ---- 关闭 ----

        /// <summary>
        /// 关闭界面（关闭就是出栈）：在栈里的先从栈顶往下把它上面的一个一个关掉，再关它。每关一个：Lifetime 取消 → OnClose →
        /// 撤销挡住玩法输入 → 隐藏、销毁 → 释放作用域，同步、同一帧生效。已经关了没有影响。
        /// </summary>
        public void Close(UiPanel panel)
        {
            if (panel == null || panel.IsClosed) return;
            CloseAbove(panel);
            CloseOne(panel);
        }

        /// <summary>从栈顶往下关到 panel 上面一个（每一步重新取栈顶：回调里又开、又关界面时照样对）。</summary>
        void CloseAbove(UiPanel panel)
        {
            var stack = panel.Stack;
            if (stack == null || !stack.Contains(panel)) return;
            int guard = stack.Count + 64;
            while (!panel.IsClosed && guard-- > 0)
            {
                var top = stack.Top;
                if (top == null || top == panel) break;
                CloseOne(top);
            }
        }

        void CloseOne(UiPanel panel)
        {
            if (panel == null || panel.IsClosed) return;
            panel.IsClosed = true;
            if (panel.Stack != null) panel.Stack.Remove(panel);
            else _loose.Remove(panel);
            CancelOpeningsAbove(panel);
            panel.EndLifetime();
            SafeCall(panel, "OnClose", panel.OnClose);
            panel.InputBlock?.Dispose();
            panel.InputBlock = null;
            var scope = panel.Scope;
            panel.Scope = null;
            panel.gameObject.SetActive(false);
            Destroy(panel.gameObject);
            scope?.Dispose();
            GameLog.Info($"[UI] Closed '{panel.Key}'.");
        }

        /// <summary>调用时栈顶是它的那些打开（打开途中它被关了）：取消，作废。</summary>
        void CancelOpeningsAbove(UiPanel panel) => CancelOpenings(o => o.Anchor == panel);

        /// <summary>
        /// 取消符合条件的打开。先抄一份再取消：取消时打开的那一段可能当场接着跑完（从 _pending 里拿掉自己），它的调用方还可能再关、再开界面（重入），
        /// 所以每次用自己的列表（冷路径，只在有要取消的时候分配）。
        /// </summary>
        void CancelOpenings(Predicate<Opening> match)
        {
            List<Opening> list = null;
            foreach (var opening in _pending)
                if (match(opening)) (list ??= new List<Opening>()).Add(opening);
            if (list == null) return;
            foreach (var opening in list) Cancel(opening);
        }

        static void Cancel(Opening opening)
        {
            try
            {
                opening.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 刚好结束了
            }
            catch (Exception e)
            {
                GameLog.Error($"[UI] Cancelling the open of '{opening.Key}' threw: {e}");
            }
        }

        /// <summary>
        /// 关掉跟着场景的界面（切场景时 SceneLoader 在旧场景 OnExit 之后调用）：窗口栈从上往下全关、操作层关，正在打开的窗口栈、操作层界面作废，
        /// 关的过程中回调里同步开的窗口也作废。系统栈、提示层不关（系统提示只由框架关；提示跨场景、盖在 Loading 上）。
        /// </summary>
        public void CloseSceneUi()
        {
            _generation++;
            _closingScene = true;
            try
            {
                CancelOpenings(o => IsSceneBound(o.Target));
                int guard = _windows.Count + 64;
                while (_windows.Top != null && guard-- > 0) CloseOne(_windows.Top);
                for (int i = _loose.Count - 1; i >= 0; i--)
                    if (i < _loose.Count && _loose[i].Layer == UiLayer.Controls) CloseOne(_loose[i]);
            }
            finally
            {
                _closingScene = false;
            }
        }

        // ---- 查询 ----

        /// <summary>开着的这个 key 的界面（多份的是最上面那个），没有时为 null。按系统栈、窗口栈、不进栈的层找。</summary>
        public UiPanel Find(string key)
        {
            var found = _system.Find(key) ?? _windows.Find(key);
            if (found != null) return found;
            for (int i = _loose.Count - 1; i >= 0; i--)
                if (!_loose[i].IsClosed && _loose[i].Key == key) return _loose[i];
            return null;
        }

        public bool IsOpen(string key) => Find(key) != null;

        /// <summary>开着的界面，从下到上：操作层、窗口栈、系统栈、提示层。</summary>
        public List<UiPanel> OpenPanels
        {
            get
            {
                var list = new List<UiPanel>();
                AddLoose(list, UiLayer.Controls);
                for (int i = 0; i < _windows.Count; i++) list.Add(_windows[i]);
                for (int i = 0; i < _system.Count; i++) list.Add(_system[i]);
                AddLoose(list, UiLayer.Notice);
                return list;
            }
        }

        void AddLoose(List<UiPanel> list, UiLayer layer)
        {
            var root = layer == UiLayer.Notice ? _noticeRoot : _controlsRoot;
            for (int c = 0; c < root.childCount; c++)
            {
                var panel = root.GetChild(c).GetComponent<UiPanel>();
                if (panel != null && !panel.IsClosed) list.Add(panel);
            }
        }

        /// <summary>窗口栈里开着的界面个数。</summary>
        public int WindowCount => _windows.Count;

        /// <summary>系统栈里开着的界面个数。</summary>
        public int SystemCount => _system.Count;

        /// <summary>窗口栈最上面的界面，没有时为 null。</summary>
        public UiPanel TopWindow => _windows.Top;

        /// <summary>返回键会落到的界面（系统栈、窗口栈最上面一个处理返回键的），没有时为 null。</summary>
        public UiPanel BackTarget => _system.BackTarget ?? _windows.BackTarget;

        /// <summary>
        /// 有没有开着的界面要求显示鼠标光标（NeedsCursor）。直接下标遍历系统栈、窗口栈和不进栈的层，不创建列表、不分配。
        /// </summary>
        public bool AnyPanelNeedsCursor
        {
            get
            {
                for (int i = _system.Count - 1; i >= 0; i--)
                {
                    var panel = _system[i];
                    if (!panel.IsClosed && panel.NeedsCursor) return true;
                }
                for (int i = _windows.Count - 1; i >= 0; i--)
                {
                    var panel = _windows[i];
                    if (!panel.IsClosed && panel.NeedsCursor) return true;
                }
                for (int i = _loose.Count - 1; i >= 0; i--)
                {
                    var panel = _loose[i];
                    if (!panel.IsClosed && panel.NeedsCursor) return true;
                }
                return false;
            }
        }

        /// <summary>有窗口栈的界面正在打开（过渡挡板挡着）。</summary>
        public bool IsOpeningWindow => _blocker != null && _blocker.OpeningCount > 0;

        /// <summary>过渡挡板（测试看它挡没挡、转圈出没出）。</summary>
        public UiTransitionBlocker TransitionBlocker => _blocker;

        /// <summary>下一个进窗口栈的界面那一段的第 0 个号：垫在它下面的东西（弹窗的模糊背景）用。</summary>
        public int NextWindowUnderlaySorting => _windows.NextUnderlaySorting;

        /// <summary>这一层的父节点（测试用）：Window 是窗口栈的画布。</summary>
        public RectTransform GetLayerRoot(UiLayer layer) => layer == UiLayer.Notice ? _noticeRoot : layer == UiLayer.Controls ? _controlsRoot : _windows.Root;

        /// <summary>系统栈的画布（测试用）。</summary>
        public RectTransform SystemRoot => _system.Root;

        /// <summary>不进栈的层的排序（进栈的界面是窗口栈的起点）。</summary>
        public static int SortingOf(UiLayer layer)
        {
            switch (layer)
            {
                case UiLayer.Notice: return NoticeSorting;
                case UiLayer.Controls: return ControlsSorting;
                default: return WindowSorting;
            }
        }

        /// <summary>给人看的状态（开发者面板的 "UI" 按钮）：两个栈从下到上、不进栈的、正在打开的、挡板。</summary>
        public string Describe()
        {
            var sb = new StringBuilder();
            DescribeStack(sb, _windows);
            DescribeStack(sb, _system);
            sb.AppendLine($"Other layers ({_loose.Count}):");
            foreach (var panel in _loose) sb.AppendLine($"  - {panel.Key} [{panel.GetType().Name}] {panel.Layer}");
            float now = Time.realtimeSinceStartup;
            sb.AppendLine($"Opening ({_pending.Count}):");
            foreach (var opening in _pending) sb.AppendLine($"  - {opening.Key} → {opening.Target}, {now - opening.Since:F1} s, below: {opening.Anchor?.Key ?? "nothing"}");
            sb.Append($"Transition blocker: {(_blocker != null && _blocker.IsBlocking ? "blocking" : "off")}" +
                      $"{(_blocker != null && _blocker.IsIndicatorShowing ? ", spinner showing" : "")}; back target: {BackTarget?.Key ?? "none"}");
            return sb.ToString();
        }

        static void DescribeStack(StringBuilder sb, UiStack stack)
        {
            sb.AppendLine($"{stack.Name} ({stack.Count}, bottom → top):");
            for (int i = 0; i < stack.Count; i++)
            {
                var panel = stack[i];
                sb.AppendLine($"  - {panel.Key} [{panel.GetType().Name}] sorting {panel.SortingOrder}{(panel.BlocksGameplayInput ? ", blocks gameplay input" : "")}");
            }
        }

        // ---- 返回键、暂停键 ----

        /// <summary>
        /// 处理一次返回键：系统栈最上面处理返回键的 → 窗口正在打开时取消最近一次打开（加载卡住时能退出来）→ 窗口栈最上面处理返回键的 →
        /// 当前场景（SceneEntry.OnBack，只在进入之后、离开之前）。处理了返回 true。Loading 显示时、开发者界面挡着时不处理。
        /// </summary>
        public bool HandleBack()
        {
            if (IsLoadingActive || DevHooks.IsCoveringScreen) return false;
            var system = _system.BackTarget;
            if (system != null)
            {
                SafeCall(system, "OnBack", system.OnBack);
                return true;
            }
            if (IsOpeningWindow)
            {
                Opening latest = null;
                foreach (var opening in _pending)
                    if (opening.Target == Target.Window && (latest == null || opening.Seq > latest.Seq)) latest = opening;
                if (latest != null)
                {
                    latest.CancelledByBack = true;
                    Cancel(latest);
                }
                return true;
            }
            var window = _windows.BackTarget;
            if (window != null)
            {
                SafeCall(window, "OnBack", window.OnBack);
                return true;
            }
            return SceneEntry != null && SceneEntry.Back();
        }

        /// <summary>
        /// 处理一次暂停键（玩法动作 Pause）：窗口正在打开、Loading 显示时、开发者界面挡着时不处理。
        /// 否则先看系统栈、再看窗口栈：最上面一个处理返回键或暂停键的界面决定结果——它重写 HandlesPauseKey 就调 OnPauseKey
        /// （异常由 SafeCall 接住，不回落场景入口），否则吞掉按键；两个栈都没有这样的界面时交给当前场景（SceneEntry.OnPauseKey）。
        /// 处理了返回 true。
        /// </summary>
        public bool HandlePauseKey()
        {
            if (IsLoadingActive || DevHooks.IsCoveringScreen || IsOpeningWindow) return false;
            if (TryHandlePauseKey(_system, out bool handled)) return handled;
            if (TryHandlePauseKey(_windows, out handled)) return handled;
            return SceneEntry != null && SceneEntry.PauseKey();
        }

        /// <summary>
        /// 从栈顶往下找第一个处理返回键或暂停键的界面；找到就处理这一按键（先定位、再回调，回调里关窗口不改变目标）。
        /// 处理了返回 true 并写 handled；没有这样的界面返回 false。
        /// </summary>
        static bool TryHandlePauseKey(UiStack stack, out bool handled)
        {
            handled = false;
            UiPanel target = null;
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                var panel = stack[i];
                if (!panel.IsClosed && (panel.HandlesBack || panel.HandlesPauseKey))
                {
                    target = panel;
                    break;
                }
            }
            if (target == null) return false;
            if (target.HandlesPauseKey)
            {
                handled = true;
                SafeCall(target, "OnPauseKey", target.OnPauseKey);
            }
            return true;
        }

        /// <summary>当前场景的入口，返回键的第二级（SceneLoader 在场景加载完时设置；没有入口时为 null）。</summary>
        internal SceneEntry SceneEntry { get; set; }

        // ---- 通用界面 ----

        /// <summary>
        /// 确认弹窗（UI/ConfirmPopup，窗口栈）：点确定返回 true；取消、返回键、被关掉、打不开都返回 false。ct 取消时关掉弹窗、抛取消异常。
        /// 每次一个新的确认框，叠在最上面（不再顶掉前一个）。按钮文字 null = 默认的"确定""取消"（文本表），cancel 是空字符串时只有确定按钮。
        /// 要分清"玩家取消"和"被关掉"的用 ConfirmResultAsync。
        /// </summary>
        public async UniTask<bool> ConfirmAsync(string title, string message, string ok = null, string cancel = null, CancellationToken ct = default) =>
            await ConfirmCoreAsync(title, message, ok, cancel, ct, Target.Window) == UiConfirmResult.Confirmed;

        /// <summary>和 ConfirmAsync 一样，返回三种结果：确定、玩家取消（取消按钮、返回键）、被关掉（连带关掉、切场景、打不开）。</summary>
        public UniTask<UiConfirmResult> ConfirmResultAsync(string title, string message, string ok = null, string cancel = null, CancellationToken ct = default) =>
            ConfirmCoreAsync(title, message, ok, cancel, ct, Target.Window);

        /// <summary>
        /// 系统提示的确认框（放进系统栈；只给框架用：连接中断、被踢、要更新这些）：窗口栈的开关、切场景都不影响它，返回键先给它。其余和 ConfirmAsync 一样。
        /// </summary>
        public async UniTask<bool> SystemConfirmAsync(string title, string message, string ok = null, string cancel = null, CancellationToken ct = default) =>
            await ConfirmCoreAsync(title, message, ok, cancel, ct, Target.System) == UiConfirmResult.Confirmed;

        async UniTask<UiConfirmResult> ConfirmCoreAsync(string title, string message, string ok, string cancel, CancellationToken ct, Target target)
        {
            // 结果的来源在这里建、随参数交给弹窗：等的是这一个框自己的结果。
            var completion = new UniTaskCompletionSource<UiConfirmResult>();
            var popup = await OpenCoreAsync(ConfirmPopupKey, new ConfirmPopup.Options(title, message, ok, cancel) { Completion = completion }, ct, typeof(ConfirmPopup), target);
            if (popup == null) return UiConfirmResult.Dismissed;
            using (ct.CanBeCanceled ? ct.Register(() => popup.Close()) : default)
            {
                var answer = await completion.Task;
                ct.ThrowIfCancellationRequested();
                return answer;
            }
        }

        /// <summary>
        /// 飘字提示（UI/Toast，提示层）：屏幕正中出现，已有的往上推，seconds 秒后淡出消失（0 或负数 = 用飘字预制体上的默认时长）；规则见 Toast。
        /// 业务代码不要直接调它，走全局提示处理（JunoFramework.Game.Hot.NoticeCenter.Show 或 NoticeEvent）。
        /// </summary>
        public void ShowToast(string text, float seconds = 0f) =>
            OpenCoreAsync(ToastKey, new Toast.Options(text, seconds), default, null, Target.Notice).Forget();

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        float _devOpenDelay;

        /// <summary>测试口子（只在编译开关里）：慢打开诊断开着没有，默认开。冒烟运行器只在真正开跑时关（平时 Play 保持开）。</summary>
        public static bool DevOpenDiagnostics = true;

        /// <summary>测试口子（只在编译开关里）：慢打开诊断用的时钟（秒），null = 真实时间（Time.realtimeSinceStartupAsDouble）。</summary>
        public static Func<double> DevOpenDiagnosticsClock;

        /// <summary>诊断开不开：入口和结束各看一次（挡住 Run 前已在飞行的打开）。</summary>
        static bool DiagnosticsEnabled => DevOpenDiagnostics;

        /// <summary>诊断计时用的时钟：Editor/开发包可用测试口子换成假时钟。</summary>
        static double Now() => DevOpenDiagnosticsClock != null ? DevOpenDiagnosticsClock() : Time.realtimeSinceStartupAsDouble;

        /// <summary>测试口子（只在编译开关里）：之后的每次打开在加载预制体之前多等这么多秒（真实时间），测"打开要等"时的过渡挡板和转圈；0 = 不等。</summary>
        public void DevSimulateOpenDelay(float seconds) => _devOpenDelay = Mathf.Max(0f, seconds);

        /// <summary>测试口子（只在编译开关里）：关掉系统栈里的所有界面（冒烟测试收尾时用；正式的代码由框架自己按规则关）。</summary>
        public void DevCloseSystem()
        {
            int guard = _system.Count + 64;
            while (_system.Top != null && guard-- > 0) CloseOne(_system.Top);
        }
#else
        /// <summary>正式包诊断恒开（Warn 不裁剪），入口/结束的两次检查都通过。</summary>
        static bool DiagnosticsEnabled => true;

        /// <summary>正式包计时用真实时间；测试口子只在 Editor/开发包里编译。</summary>
        static double Now() => Time.realtimeSinceStartupAsDouble;
#endif

        // ---- 相机 ----

        /// <summary>
        /// 进入一个场景（SceneLoader 在场景加载完时调用；Bootstrap 对 Boot 场景调用）：找到场景的主相机（标成 MainCamera 的），
        /// 让它不渲染 UI 层、提示层、Loading 的两层和两边填充的层、场景的灯不照 Loading 展示层，然后把 UI 相机挂上去
        /// （Loading 正在显示时先让它"什么都不画"，Loading 隐藏时再挂）。主相机要挂 CameraFit（视口是画面区域），没挂的补上并打警告。
        /// </summary>
        public void AdoptScene(Scene scene)
        {
            var camera = FindMainCamera(scene);
            if (camera == null)
                GameLog.Warn($"[UI] Scene '{scene.name}' has no camera tagged MainCamera: the UI will not be visible in it.");
            else if (!camera.TryGetComponent<CameraFit>(out _))
            {
                GameLog.Warn($"[UI] Main camera '{camera.name}' in scene '{scene.name}' has no CameraFit; adding it at runtime. Add it to the scene instead.", camera);
                camera.gameObject.AddComponent<CameraFit>();
            }

            int stage = LayerBit(LoadingStageLayer);
            if (camera != null)
                camera.cullingMask &= ~((1 << UiRenderLayer) | stage | LayerBit(LoadingUiLayer) | LayerBit(NoticeRenderLayer) | LayerBit(ScreenFrameRenderLayer));
            foreach (var root in scene.GetRootGameObjects())
            foreach (var light in root.GetComponentsInChildren<Light>(true))
                light.cullingMask &= ~stage;

            Unmute(); // 旧场景的相机（一般已经随旧场景销毁）
            _sceneCamera = camera;
            if (IsLoadingActive) Mute(camera);
            else Attach(camera);
        }

        /// <summary>Loading 显示时调用：场景主相机改成"什么都不画"，UI 相机挂到 Loading 相机上、只渲染 Loading 界面层和提示层。</summary>
        public void EnterLoading(Camera loadingCamera)
        {
            if (loadingCamera == null) throw new ArgumentNullException(nameof(loadingCamera));
            _loadingCamera = loadingCamera;
            Mute(_sceneCamera);
            _camera.cullingMask = LoadingCameraMask;
            Attach(loadingCamera);
        }

        /// <summary>Loading 隐藏时调用：场景主相机恢复原样，UI 相机挂回它、渲染 UI 层和提示层。</summary>
        public void ExitLoading()
        {
            if (!IsLoadingActive) return;
            _loadingCamera = null;
            Unmute();
            _camera.cullingMask = NormalCameraMask;
            Attach(_sceneCamera);
        }

        /// <summary>场景主相机正处在 Loading 期间的"什么都不画"状态。</summary>
        public bool IsSceneCameraMuted => _muted.Camera != null && _muted.Camera == _sceneCamera;

        /// <summary>
        /// Loading 盖着时让场景主相机"什么都不画"：不渲染任何层、纯色清屏（不画天空盒）、不做后处理。不关掉它：
        /// Loading 期间场景里的脚本已经在跑（Start、Update、SceneEntry.LoadAsync），Camera.main 要照常能用。
        /// </summary>
        void Mute(Camera camera)
        {
            if (camera == null || _muted.Camera == camera) return;
            Unmute();
            _muted = new MutedCamera { Camera = camera, CullingMask = camera.cullingMask, ClearFlags = camera.clearFlags };
            camera.cullingMask = 0;
            camera.clearFlags = CameraClearFlags.SolidColor;
            if (camera.TryGetComponent<UniversalAdditionalCameraData>(out var data))
            {
                _muted.HasData = true;
                _muted.PostProcessing = data.renderPostProcessing;
                data.renderPostProcessing = false;
            }
        }

        /// <summary>还原 Mute 改过的值；场景代码在这期间自己改过的值保留它的。</summary>
        void Unmute()
        {
            var muted = _muted;
            _muted = default;
            var camera = muted.Camera;
            if (camera == null) return; // 没有，或者已随场景销毁
            if (camera.cullingMask == 0) camera.cullingMask = muted.CullingMask;
            if (camera.clearFlags == CameraClearFlags.SolidColor) camera.clearFlags = muted.ClearFlags;
            if (muted.HasData && camera.TryGetComponent<UniversalAdditionalCameraData>(out var data) && !data.renderPostProcessing)
                data.renderPostProcessing = muted.PostProcessing;
        }

        struct MutedCamera
        {
            public Camera Camera;
            public int CullingMask;
            public CameraClearFlags ClearFlags;
            public bool HasData;
            public bool PostProcessing;
        }

        /// <summary>场景自己的界面（UiCanvasBinder 调用）：改成走 UI 相机，整棵层级设成 UI 层。排序应在 0–SceneSortingMax。</summary>
        public void BindSceneCanvas(Canvas canvas)
        {
            if (canvas.sortingOrder < 0 || canvas.sortingOrder > SceneSortingMax)
                GameLog.Warn($"[UI] Scene canvas '{canvas.name}' has sorting order {canvas.sortingOrder}; scene UI should use 0–{SceneSortingMax}.", canvas);
            BindCanvas(canvas, UiRenderLayer, canvas.sortingOrder);
        }

        /// <summary>让画布走 UI 相机（Screen Space - Camera），整棵层级设成 layer。</summary>
        public void BindCanvas(Canvas canvas, int layer, int sortingOrder)
        {
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = _camera;
            canvas.planeDistance = PlaneDistance;
            canvas.sortingOrder = sortingOrder;
            SetLayerRecursively(canvas.gameObject, layer);
        }

        public static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform) SetLayerRecursively(child.gameObject, layer);
        }

        public static int LayerBit(int layer) => layer >= 0 ? 1 << layer : 0;

        /// <summary>场景里第一个标成 MainCamera 的相机（含未激活的）。</summary>
        public static Camera FindMainCamera(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return null;
            foreach (var root in scene.GetRootGameObjects())
            foreach (var camera in root.GetComponentsInChildren<Camera>(true))
                if (camera.CompareTag("MainCamera")) return camera;
            return null;
        }

        void Attach(Camera baseCamera)
        {
            if (_attachedTo != null && _attachedTo.TryGetComponent<UniversalAdditionalCameraData>(out var old))
                old.cameraStack.Remove(_camera);
            _attachedTo = null;
            if (baseCamera == null) return;

            if (!baseCamera.TryGetComponent<UniversalAdditionalCameraData>(out var data))
            {
                // 运行时补加的组件在 WebGL 包里可能出问题（见 docs/platforms.md），场景里的相机应该自带。
                GameLog.Warn($"[UI] Camera '{baseCamera.name}' has no UniversalAdditionalCameraData; adding it at runtime. Add it to the scene instead.", baseCamera);
                data = baseCamera.gameObject.AddComponent<UniversalAdditionalCameraData>();
            }
            // 单独画时 UI 相机自己是基础相机，按深度排在它之后，不进它的相机栈
            if (!_separate && !data.cameraStack.Contains(_camera)) data.cameraStack.Add(_camera);
            _attachedTo = baseCamera;
        }

        /// <summary>
        /// 按屏幕模式选 UI 相机的结构（见 SeparateCameraBlocker）。force：不管有没有变化都重新设一遍（Awake）。
        /// 只有模式变了（测试里临时切模式）才会换；换的时候把 UI 相机从所跟的主相机的栈里拿出来，叠加结构时再放回去。
        /// </summary>
        void ApplyStructure(bool force)
        {
            bool separate = SeparateCameraBlocker == null;
            if (!force && separate == _separate) return;
            if (!_camera.TryGetComponent<UniversalAdditionalCameraData>(out var data))
            {
                GameLog.Error("[UI] The UI camera has no UniversalAdditionalCameraData (UiRoot prefab); the UI will not be drawn.", _camera);
                return;
            }
            var target = _attachedTo;
            _separate = separate;
            data.renderType = separate ? CameraRenderType.Base : CameraRenderType.Overlay;
            Attach(target);
        }

        /// <summary>
        /// UI 相机固定的设置（两种结构一样）：不清屏（URP 把 Depth 当成清颜色，要用 Nothing）、深度排在最后、用界面渲染器，不开 HDR、MSAA、后处理、
        /// 深度图和不透明贴图、阴影——单独画时这些都会让 URP 先画到中间贴图，再拷到屏幕时把主相机的画面盖掉。
        /// </summary>
        void ConfigureCamera()
        {
            _camera.clearFlags = CameraClearFlags.Nothing;
            _camera.depth = SeparateCameraDepth;
            _camera.allowHDR = false;
            _camera.allowMSAA = false;
            if (!_camera.TryGetComponent<UniversalAdditionalCameraData>(out var data)) return;
            data.renderPostProcessing = false;
            data.antialiasing = AntialiasingMode.None;
            data.requiresDepthOption = CameraOverrideOption.Off;
            data.requiresColorOption = CameraOverrideOption.Off;
            data.renderShadows = false;
            data.SetRenderer(GameQuality.Settings.UiRendererIndex);
        }

        // ---- 生命周期 ----

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            if (_camera == null) GameLog.Error("[UI] UiRoot has no UI camera assigned.", this);
            else
            {
                _camera.cullingMask = NormalCameraMask;
                ConfigureCamera();
            }
            if (NoticeRenderLayer < 0) GameLog.Error($"[UI] Render layer '{NoticeLayerName}' is missing (Tags and Layers); notices will not be visible.", this);
            if (ScreenFrameRenderLayer < 0) GameLog.Error($"[UI] Render layer '{ScreenFrameLayerName}' is missing (Tags and Layers); the bars beside the portrait column will not be drawn.", this);
            ApplyViewport(true);
            _controlsRoot = CreateLayer("ControlsLayer", UiRenderLayer, ControlsSorting);
            _windows = new UiStack("window stack", CreateLayer("WindowStack", UiRenderLayer, WindowSorting), WindowSorting, BlockerSorting, false);
            _blocker = CreateLayer("TransitionBlocker", UiRenderLayer, BlockerSorting).gameObject.AddComponent<UiTransitionBlocker>();
            _blocker.Setup(_openingIndicatorDot, _openingIndicatorColor);
            _system = new UiStack("system stack", CreateLayer("SystemStack", UiRenderLayer, SystemSorting), SystemSorting, LoadingViewSorting, true);
            _noticeRoot = CreateLayer("NoticeLayer", NoticeRenderLayer, NoticeSorting);
        }

        void OnDestroy()
        {
            _loadingWindowRoot = null;
            _loadingWindowCallbacks = null;
            _loadingWindowBound = false;
            if (Instance == this) Instance = null;
        }

        void Update()
        {
            ApplyViewport(false);
            CheckLoadingWindowSlot();
            if (GameInput.BackPressed) HandleBack();
            if (GameInput.PausePressed) HandlePauseKey();
        }

        int _viewportVersion = -1;

        /// <summary>
        /// UI 相机的视口跟着 GameScreen 的画面区域：叠加相机实际画在所挂的基础相机的视口里（CameraFit 设的），
        /// 但走 UI 相机的画布按 UI 相机自己的视口排布、判断点击，所以两边要一致。屏幕变了时也重新选 UI 相机的结构（模式可能换了）。
        /// </summary>
        void ApplyViewport(bool force)
        {
            if (_camera == null || (!force && _viewportVersion == GameScreen.Version)) return;
            _viewportVersion = GameScreen.Version;
            _camera.rect = GameScreen.ViewportRect;
            ApplyStructure(force);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Instance = null;
            _quitting = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevOpenDiagnostics = true;
            DevOpenDiagnosticsClock = null;
#endif
            Application.quitting -= OnQuitting;
            Application.quitting += OnQuitting;
        }

        static void OnQuitting() => _quitting = true;

        /// <summary>
        /// 界面被外部销毁（没经过 Close）：从栈里拿掉、取消 Lifetime、释放它的作用域。不连带关上面的（销毁的先后不确定，退出时不碰别的对象）；
        /// 不是在退出游戏、退出 Play 时打一条警告（应该用 Close）。
        /// </summary>
        internal void Forget(UiPanel panel)
        {
            panel.IsClosed = true;
            if (panel.Stack != null) panel.Stack.Remove(panel);
            else _loose.Remove(panel);
            CancelOpeningsAbove(panel);
            panel.EndLifetime();
            panel.InputBlock?.Dispose();
            panel.InputBlock = null;
            panel.Scope?.Dispose();
            panel.Scope = null;
            if (!_quitting) GameLog.Warn($"[UI] '{panel.Key}' ({panel.GetType().Name}) was destroyed without Close(); forgot it and released its assets. Close panels with Close().", this);
        }

        RectTransform CreateLayer(string name, int renderLayer, int sorting)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = renderLayer };
            go.transform.SetParent(transform, false);
            var canvas = go.AddComponent<Canvas>();
            var scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = GameScreen.DesignSize;
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            go.AddComponent<GraphicRaycaster>();
            BindCanvas(canvas, renderLayer, sorting);
            go.AddComponent<UiScreenFit>(); // 按设计区和安全区缩放
            return (RectTransform)go.transform;
        }

        /// <summary>记下结束时间（入口采到的开关决定读不读时钟）。</summary>
        static void MarkEnd(ref OpenTiming timing) => timing.End = timing.Enabled ? Now() : 0;

        /// <summary>记下结束时间并打慢打开日志（入口的返回点统一走这里）。</summary>
        static void FinishNow(ref OpenTiming timing, string key, Target target, string outcome)
        {
            MarkEnd(ref timing);
            Finish(key, target, outcome, timing);
        }

        /// <summary>记下加载段结束（正常返回、取消/失败补记统一走这里）。</summary>
        static void MarkLoadEnd(ref OpenTiming timing) => timing.LoadEnd = timing.Enabled ? Now() : 0;

        /// <summary>一次打开结束时打一条慢打开 Warn（固定前缀、五段、outcome）。</summary>
        /// <remarks>
        /// 只在总耗时 ≥ 转圈阈值时打。
        /// 必须在清理之后调用。
        /// 日志订阅者抛异常、诊断自己出错都不能破坏打开结果，所以整行包在 try/catch 里。
        /// 入口和结束各看一次开关：入口没计时或结束时已关都不打。
        /// </remarks>
        static void Finish(string key, Target target, string outcome, OpenTiming timing)
        {
            if (!timing.Enabled || !DiagnosticsEnabled) return;
            double total = Math.Max(0d, timing.End - timing.Start);
            if (total < Mathf.Max(0f, SystemSettings.Current.UiOpeningIndicatorDelaySeconds)) return;
            try
            {
                GameLog.Warn($"[UI] Slow open '{key}' ({target}): {Milliseconds(total)} ms; " +
                             $"wait {Milliseconds(timing.WaitEnd - timing.Start)}, reopen {Milliseconds(timing.ReopenEnd - timing.WaitEnd)}, " +
                             $"load {Milliseconds(timing.LoadEnd - timing.WaitEnd)}, instantiate {Milliseconds(timing.InstantiateEnd - timing.LoadEnd)}, " +
                             $"OnOpen {Milliseconds(timing.OnOpenEnd - timing.InstantiateEnd)}; outcome {outcome}.");
            }
            catch
            {
                // 诊断日志不能改变打开结果（例如日志订阅者抛异常）。
            }
        }

        /// <summary>秒换成四舍五入的毫秒；负数（时钟回拨）按 0。</summary>
        static int Milliseconds(double seconds) => (int)Math.Round(Math.Max(0d, seconds) * 1000d, MidpointRounding.AwayFromZero);

        static void SafeCall(UiPanel panel, string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                GameLog.Error($"[UI] {panel.GetType().Name}.{what} threw ({panel.Key}): {e}", panel);
            }
        }

        static void Fail(string key, Exception e)
        {
            GameLog.Error($"[UI] Failed to open '{key}': {e}");
            DevHooks.AskAsync($"UI open failed: {key}", e.ToString(), DevHooks.CloseButtons, 0).Forget();
        }
    }
}
