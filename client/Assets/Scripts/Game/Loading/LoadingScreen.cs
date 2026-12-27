using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Input;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game
{
    /// <summary>
    /// Loading 画面：换场景、下载时盖住游戏，显示进度条、阶段文字、提示和按钮，样子可以换成能热更的远程版。
    /// 它随包，预制体是 Assets/Prefabs/Boot/LoadingScreen.prefab。不走 Addressables：初始化失败时也要能显示。
    /// 由 Bootstrap 创建一次，跨场景常驻（DontDestroyOnLoad）；SceneLoader 用它显示场景切换的进度。排在开发者界面之下。
    /// 组成：
    /// - 功能界面（_canvas：进度条、阶段文字、提示和按钮）：始终是随包的这一份；走 UI 相机、放 LoadingUI 层（没有 UI 系统时保持 Overlay）。
    /// - Loading 相机：显示时开启，清屏、只渲染 LoadingStage 层（3D 展示）。显示时通知 UiManager：场景主相机改成"什么都不画"（不关掉，Camera.main 照常能用），
    ///   UI 相机挂到 Loading 相机上、只渲染 LoadingUI 层（旧场景的界面不会透出来）；隐藏时反过来。
    /// - 表现层（LoadingView，放在展示台 _stage 下）：随包保底版 _defaultView，和远程版（RemoteLoadingView 加载后交给 SetRemoteView，可以热更）。
    ///   正在显示时不换版本，等下一次显示；启动那一次例外，用渐变换过去。
    /// 显示的进度会平滑追赶 Progress.Value，不会跳变。玩家可见的文字来自随包的启动阶段文字（BootTexts.json，各语言），用随包字体显示。
    /// 提示区（PromptAsync / ChooseAsync）：进度条上方一行文字 + 一个或两个按钮（横排，在一个带 HorizontalLayoutGroup 的容器里，关着的按钮不占位置），
    /// 用于下载失败时的 Retry、用手机流量下载前的询问、强更检查的"去更新 / 以后再说"（可以收起进度条）。
    /// 可见状态、内容状态和相机/输入/界面系统的 Loading 状态分开：IsVisible 来自宿主，SetShown 只管公共内置视觉。
    /// </summary>
    public sealed class LoadingScreen : MonoBehaviour
    {
        [Tooltip("功能界面的画布（进度条、提示）。")]
        [SerializeField] Canvas _canvas;

        [SerializeField] GameObject _content;
        [SerializeField] GameObject _barGroup;
        [SerializeField] RectTransform _barFill;
        [SerializeField] Text _percentText;
        [SerializeField] Text _stageText;
        [SerializeField] Text _messageText;

        [Tooltip("提示区的按钮（Retry / Download / 去更新），平时隐藏。")]
        [SerializeField] Button _promptButton;

        [Tooltip("提示区的第二个按钮（以后再说），只有两个选项时显示，排在第一个右边。")]
        [SerializeField] Button _secondaryButton;

        [Tooltip("显示的进度每秒最多前进多少（0–1）。")]
        [SerializeField] float _fillSpeed = 1.5f;

        [Tooltip("结束时最多等多久让进度条走满（秒）。")]
        [SerializeField] float _maxFinishWait = 0.5f;

        [Tooltip("显示、隐藏时的淡入淡出时间（秒，真实时间）。")]
        [SerializeField] float _fadeSeconds = 0.2f;

        [Tooltip("Loading 相机（URP 基础相机，只在显示时开启）。")]
        [SerializeField] Camera _loadingCamera;

        [Tooltip("展示台：表现层（LoadingView）的父节点，离场景内容远一点。")]
        [SerializeField] Transform _stage;

        [Tooltip("随包保底版的表现层。")]
        [SerializeField] LoadingView _defaultView;

        [Tooltip("换表现时的渐变遮罩（功能界面里最底下的一层，平时透明）。")]
        [SerializeField] Image _fade;

        LoadingView _currentView;
        LoadingView _remoteInstance;
        GameObject _remotePrefab;
        GameObject _pendingPrefab;
        bool _swapping;
        bool _cameraDirty;
        int _crossfadeVersion;
        GameObject _crossfadePrefab;
        bool _crossfadeApplied;

        LoadingInterfaceHost _host;
        float _swapMaxProgress = 0.90f;

        UniTaskCompletionSource<int> _prompt;
        System.IDisposable _inputBlock;
        static int _mainThreadId;

        // 公共内置界面的写入缓存：只对变化字段写控件（和宿主状态保持一致）。
        bool _publicApplied;
        float _writtenBarValue = float.NaN;
        int _writtenPercent = -1;
        string _writtenStage;
        string _writtenMessage;
        bool _writtenMessageActive;
        bool _writtenBarGroupActive;
        bool _writtenFirstActive;
        bool _writtenSecondActive;
        string _writtenFirstButton;
        string _writtenSecondButton;

        public static LoadingScreen Instance { get; private set; }

        /// <summary>加载界面激活事件的值：哪套界面、哪个场景、当时的进度/显示进度/阶段。</summary>
        public readonly struct InterfaceActivation
        {
            public InterfaceActivation(bool visible, string interfaceId, string sceneKey, float progressValue,
                float displayedProgress, string stage, float unscaledTime)
            {
                Visible = visible;
                InterfaceId = interfaceId ?? LoadingInterfaceRegistry.FrameworkPublic;
                SceneKey = sceneKey ?? string.Empty;
                ProgressValue = progressValue;
                DisplayedProgress = displayedProgress;
                Stage = stage ?? string.Empty;
                UnscaledTime = unscaledTime;
            }

            /// <summary>激活时加载界面是否可见。</summary>
            public bool Visible { get; }

            /// <summary>当前激活的界面 id。</summary>
            public string InterfaceId { get; }

            /// <summary>准备阶段的场景 key。</summary>
            public string SceneKey { get; }

            /// <summary>真实进度值。</summary>
            public float ProgressValue { get; }

            /// <summary>平滑后的显示进度。</summary>
            public float DisplayedProgress { get; }

            /// <summary>当前阶段文字。</summary>
            public string Stage { get; }

            /// <summary>激活时的真实时间（秒）。</summary>
            public float UnscaledTime { get; }
        }

        /// <summary>加载界面可见激活/交换时触发（诊断/截图工具监听真实显示路径用）。</summary>
        public event System.Action<InterfaceActivation> InterfaceActivated;

        internal void NotifyInterfaceActivated()
        {
            if (_host == null || !IsVisible) return;
            System.Action<InterfaceActivation> handlers = InterfaceActivated;
            if (handlers == null) return;
            LoadingInterfaceState state = _host.State;
            var activation = new InterfaceActivation(true, _host.ActiveInterfaceId, _host.CurrentSceneKey,
                state.ProgressValue, state.DisplayedProgress, state.Stage, Time.unscaledTime);
            foreach (System.Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((System.Action<InterfaceActivation>)handler)(activation);
                }
                catch (System.Exception e)
                {
                    GameLog.Exception(e);
                }
            }
        }

        public LoadingProgress Progress { get; } = new LoadingProgress();

        public bool IsVisible => _host != null && _host.IsVisible;

        /// <summary>界面上当前显示的进度（平滑后的值）。</summary>
        public float DisplayedValue => _host != null ? _host.DisplayedProgress : 0f;

        /// <summary>正在显示的消息（初始化失败的提示，或 PromptAsync 的提示文字）；没有则为 null。</summary>
        public string Message => IsVisible ? _host.Message : null;

        /// <summary>提示区的按钮文字；没有提示时为 null。</summary>
        public string PromptButtonText => IsVisible && _host.PromptVisible ? _host.PromptFirstButton : null;

        /// <summary>提示区第二个按钮的文字；没有提示、或者只有一个按钮时为 null。</summary>
        public string SecondaryButtonText =>
            IsVisible && _host.PromptVisible && _host.PromptSecondButton != null ? _host.PromptSecondButton : null;

        /// <summary>进度条显示着没有（ChooseAsync 可以收起它）。</summary>
        public bool IsBarVisible => IsVisible && _host.BarVisible;

        public bool IsPrompting => _host != null && _host.PromptVisible;

        /// <summary>Loading 相机。</summary>
        public Camera LoadingCamera => _loadingCamera;

        /// <summary>当前的表现层（保底版或远程版）。</summary>
        public LoadingView CurrentView => _currentView;

        /// <summary>当前用的是远程版。</summary>
        public bool IsRemoteViewInUse => _remoteInstance != null && _currentView == _remoteInstance;

        /// <summary>有远程版在等下一次显示时换上。</summary>
        public bool HasPendingView => _pendingPrefab != null;

        /// <summary>正在渐变换表现（启动那一次）。</summary>
        public bool IsSwappingView => _swapping;

        /// <summary>远程版的预制体（在用的，或者在等下一次显示的）；没有时为 null。</summary>
        public GameObject RemoteViewPrefab => _pendingPrefab != null ? _pendingPrefab : _remotePrefab;

        /// <summary>当前激活的加载界面 id；默认是内置的 FrameworkPublic。</summary>
        public string ActiveInterfaceId => _host != null ? _host.ActiveInterfaceId : LoadingInterfaceRegistry.FrameworkPublic;

        /// <summary>最近一次 PrepareSceneAsync 解析出的目标界面 id；默认是内置的 FrameworkPublic。</summary>
        public string TargetInterfaceId => _host != null ? _host.TargetInterfaceId : LoadingInterfaceRegistry.FrameworkPublic;

        /// <summary>最近一次回退到框架公共界面时失败的目标界面 id；没有回退过时为 null。</summary>
        public string LastInterfaceFallback => _host != null ? _host.LastInterfaceFallback : null;

        /// <summary>界面交换次数。</summary>
        public int InterfaceSwapCount => _host != null ? _host.InterfaceSwapCount : 0;

        /// <summary>加载界面宿主（状态与窗口操作；业务代码用上面的公开门面）。</summary>
        public LoadingInterfaceHost InterfaceHost => _host;

        /// <summary>
        /// 允许把非公共加载界面换成玩家的进度上限：平滑后的显示进度大于或等于它时不再替换。
        /// 默认 0.90；只接受 0 到 1 之间的值。
        /// </summary>
        public float SwapMaxProgress
        {
            get => _swapMaxProgress;
            set
            {
                if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f || value > 1f)
                    throw new System.ArgumentOutOfRangeException(nameof(value), value, "SwapMaxProgress must be between 0 and 1.");
                _swapMaxProgress = value;
            }
        }

        /// <summary>从预制体创建；已存在则直接返回。</summary>
        public static LoadingScreen EnsureCreated(LoadingScreen prefab)
        {
            if (Instance != null) return Instance;
            if (prefab == null) throw new System.InvalidOperationException("LoadingScreen prefab is not assigned (Bootstrap).");
            var screen = Instantiate(prefab);
            screen.name = prefab.name;
            DontDestroyOnLoad(screen.gameObject);
            return screen;
        }

        /// <summary>
        /// 注入资源管理器和常驻作用域（Bootstrap 在 Services.Publish 之后、测试在装配时调用）。
        /// 只保存引用，不在这里启动任何加载界面检查或下载。
        /// </summary>
        public void ConfigureLoadingInterfaces(IAssetManager assets, AssetScope persistentScope)
        {
            if (_host == null) throw new System.InvalidOperationException("LoadingScreen has not been initialized yet.");
            _host.Configure(assets, persistentScope);
        }

        /// <summary>
        /// 在显示加载界面前按目标场景准备加载界面。没有映射或映射到未知界面时目标为 FrameworkPublic，行为与默认路径一致。
        /// </summary>
        public UniTask PrepareSceneAsync(string sceneKey, CancellationToken ct = default)
        {
            if (_host == null) throw new System.InvalidOperationException("LoadingScreen has not been initialized yet.");
            return _host.PrepareSceneAsync(sceneKey, ct);
        }

        /// <summary>测试复位：清空加载界面登记和场景映射、清掉宿主缓存/代际/诊断并恢复公共界面。</summary>
        public void ResetLoadingInterfacesForTests()
        {
            LoadingInterfaceRegistry.Reset();
            StartupSceneProvider.Reset();
            if (_host != null) _host.ResetForTests();
        }

        /// <summary>
        /// 开始一段加载。界面隐藏时显示出来、进度从 0 开始；已经显示时（例如启动流程接着进入第一个场景）接着当前进度走。
        /// </summary>
        public LoadingProgress Begin()
        {
            if (!IsVisible || (Message != null && !IsPrompting))
            {
                Progress.Reset();
                _host.ResetForBegin();
                Show();
            }
            return Progress;
        }

        /// <summary>结束：进度设为 1，等进度条走满（最多 _maxFinishWait 秒）后隐藏。</summary>
        public async UniTask EndAsync(CancellationToken ct = default)
        {
            Progress.Complete();
            _host.SetEnding(true);
            try
            {
                float deadline = Time.unscaledTime + _maxFinishWait;
                while (IsVisible && DisplayedValue < 1f && Time.unscaledTime < deadline)
                    await UniTask.Yield(ct);
                Hide();
            }
            catch (System.OperationCanceledException)
            {
                _host.SetEnding(false);
                throw;
            }
        }

        /// <summary>隐藏：关闭加载界面窗口/公共视觉，关掉 Loading 相机和展示台，UI 相机挂回场景主相机。</summary>
        public void Hide()
        {
            _host?.Hide();
        }

        void Show()
        {
            _host.Show();
        }

        /// <summary>
        /// 公共视觉适配器：只控制内置公共界面的功能界面和表现台显隐，不动相机、输入阻挡和 UiManager 的 Loading 状态。
        /// </summary>
        public void SetShown(bool shown)
        {
            _content.SetActive(shown);
            _stage.gameObject.SetActive(shown);
        }

        /// <summary>
        /// 加载可见性对应的相机/输入/界面系统状态：Loading 相机开关、玩法输入阻挡、UI 相机绑定 Loading 相机。
        /// 和公共视觉效果分开，非公共加载界面激活时保持这些状态。
        /// </summary>
        internal void ApplyLoadingVisible(bool visible)
        {
            _loadingCamera.enabled = visible;
            // 显示时挡住玩法输入：Loading 盖着画面时按的键不算，隐藏后要重新按。
            if (visible) _inputBlock ??= GameInput.Block("Loading is shown", destroyCancellationToken);
            else
            {
                _inputBlock?.Dispose();
                _inputBlock = null;
            }
            UiManager ui = UiManager.Instance;
            if (ui == null) return;
            if (visible) ui.EnterLoading(_loadingCamera);
            else ui.ExitLoading();
        }

        /// <summary>把宿主状态写到公共内置界面控件（只写变化的字段）。</summary>
        internal void ApplyPublicState(in LoadingInterfaceState state, bool force)
        {
            bool all = force || !_publicApplied;
            _publicApplied = true;

            if (all || !(_writtenBarValue == state.DisplayedProgress))
            {
                _writtenBarValue = state.DisplayedProgress;
                _barFill.anchorMax = new Vector2(state.DisplayedProgress, 1f);
            }
            int percent = Mathf.FloorToInt(state.DisplayedProgress * 100f);
            if (all || percent != _writtenPercent)
            {
                _writtenPercent = percent;
                _percentText.text = $"{percent}%";
            }
            string stage = state.Stage ?? "";
            if (all || _writtenStage != stage)
            {
                _writtenStage = stage;
                _stageText.text = stage;
            }
            string message = state.Message;
            bool messageActive = message != null;
            if (all || _writtenMessageActive != messageActive || (messageActive && _writtenMessage != message))
            {
                _writtenMessageActive = messageActive;
                _writtenMessage = message;
                if (messageActive)
                {
                    _messageText.text = message;
                    _messageText.gameObject.SetActive(true);
                }
                else
                {
                    _messageText.gameObject.SetActive(false);
                }
            }
            if (all || _writtenBarGroupActive != state.BarVisible)
            {
                _writtenBarGroupActive = state.BarVisible;
                _barGroup.SetActive(state.BarVisible);
            }

            bool firstActive = state.PromptVisible;
            if (all || _writtenFirstActive != firstActive)
            {
                _writtenFirstActive = firstActive;
                _promptButton.gameObject.SetActive(firstActive);
            }
            if (firstActive)
            {
                string first = state.PromptFirstButton;
                if (all || _writtenFirstButton != first)
                {
                    _writtenFirstButton = first;
                    _promptButton.GetComponentInChildren<Text>(true).text = first;
                }
            }
            bool secondActive = state.PromptVisible && state.PromptSecondButton != null;
            if (all || _writtenSecondActive != secondActive)
            {
                _writtenSecondActive = secondActive;
                _secondaryButton.gameObject.SetActive(secondActive);
            }
            if (secondActive)
            {
                string second = state.PromptSecondButton;
                if (all || _writtenSecondButton != second)
                {
                    _writtenSecondButton = second;
                    _secondaryButton.GetComponentInChildren<Text>(true).text = second;
                }
            }
        }

        /// <summary>回到公共界面显示前应用排队的远程表现层，并在需要时恢复 Loading 相机的位置和参数。</summary>
        internal void ApplyPendingPublicView()
        {
            if (_pendingPrefab != null) ApplyView(_pendingPrefab);
            else if (_cameraDirty && _currentView != null)
            {
                _cameraDirty = false;
                PlaceCamera();
            }
        }

        // ---- 表现层 ----

        /// <summary>
        /// 换成远程版的表现层（prefab 根节点上要有 LoadingView）。没在显示：马上换；正在显示且当前是公共界面：crossfadeIfVisible 为 true 时渐变换过去
        /// （只有启动那一次这样做），否则等下一次显示时再换；正在显示但不是公共界面或正在渐变时，记为待换，回到公共界面显示前再应用。
        /// 和在用的是同一个预制体时什么也不做。
        /// </summary>
        public void SetRemoteView(GameObject prefab, bool crossfadeIfVisible)
        {
            if (prefab == null) throw new System.ArgumentNullException(nameof(prefab));
            if (prefab == _remotePrefab && _currentView == _remoteInstance && _pendingPrefab == null) return;
            if (!IsVisible) ApplyView(prefab);
            else if (crossfadeIfVisible && !_swapping && _host != null && _host.IsPublicActive) CrossfadeAsync(prefab).Forget();
            else _pendingPrefab = prefab;
        }

        /// <summary>换回随包保底版，销毁远程版的实例（测试用）。</summary>
        public void UseDefaultView()
        {
            CancelCrossfadeForPublicSwitch();
            _pendingPrefab = null;
            if (_remoteInstance != null) Destroy(_remoteInstance.gameObject);
            _remoteInstance = null;
            _remotePrefab = null;
            if (IsVisible && _host != null && !_host.IsPublicActive)
            {
                // 非公共界面正在显示：只更新公共适配器的选择，回到公共界面时再应用相机参数。
                if (_defaultView != null) _defaultView.gameObject.SetActive(true);
                _currentView = _defaultView;
                _cameraDirty = true;
                return;
            }
            Activate(_defaultView);
        }

        /// <summary>
        /// 公共界面切走或隐藏前调用：取消在途的公共表现层渐变（不触碰公共视觉），未应用的预制体转为待换，下次回到公共界面再应用。
        /// </summary>
        internal void PrepareForInterfaceSwitch()
        {
            if (!_swapping) return;
            _crossfadeVersion++;
            bool applied = _crossfadeApplied;
            GameObject prefab = _crossfadePrefab;
            _swapping = false;
            _crossfadePrefab = null;
            _crossfadeApplied = false;
            if (!applied && prefab != null) _pendingPrefab = prefab;
            SetFade(0f);
        }

        void CancelCrossfadeForPublicSwitch()
        {
            if (!_swapping) return;
            _crossfadeVersion++;
            _swapping = false;
            _crossfadePrefab = null;
            _crossfadeApplied = false;
            SetFade(0f);
        }

        void ApplyView(GameObject prefab)
        {
            _pendingPrefab = null;
            var go = Instantiate(prefab, _stage, false);
            var view = go.GetComponent<LoadingView>();
            if (view == null)
            {
                Destroy(go);
                GameLog.Error($"[Loading] '{prefab.name}' has no LoadingView on its root; keeping the current loading view.");
                return;
            }
            PrepareView(view);
            if (_remoteInstance != null) Destroy(_remoteInstance.gameObject);
            _remoteInstance = view;
            _remotePrefab = prefab;
            Activate(view);
        }

        void Activate(LoadingView view)
        {
            if (_defaultView != null) _defaultView.gameObject.SetActive(view == _defaultView);
            if (_remoteInstance != null) _remoteInstance.gameObject.SetActive(view == _remoteInstance);
            _currentView = view;
            PlaceCamera();
        }

        /// <summary>整理表现层：画布下的放 LoadingUI 层、走 UI 相机（排在功能界面之下），其余放 LoadingStage 层；灯只照 LoadingStage 层。</summary>
        void PrepareView(LoadingView view)
        {
            int stage = UiManager.LoadingStageLayer;
            int ui = UiManager.LoadingUiLayer;
            UiManager.SetLayerRecursively(view.gameObject, stage);
            var manager = UiManager.Instance;
            foreach (var canvas in view.GetComponentsInChildren<Canvas>(true))
            {
                var parent = canvas.transform.parent;
                if (parent != null && parent.GetComponentInParent<Canvas>(true) != null) continue; // 嵌套的画布跟着根画布走
                int order = UiManager.LoadingViewSorting + Mathf.Clamp(canvas.sortingOrder, 0, UiManager.SceneSortingMax);
                if (manager != null) manager.BindCanvas(canvas, ui, order);
                else UiManager.SetLayerRecursively(canvas.gameObject, ui);
            }
            foreach (var light in view.GetComponentsInChildren<Light>(true)) light.cullingMask = UiManager.LayerBit(stage);
        }

        void PlaceCamera()
        {
            _cameraDirty = false;
            var view = _currentView;
            if (view != null && view.CameraAnchor != null)
                _loadingCamera.transform.SetPositionAndRotation(view.CameraAnchor.position, view.CameraAnchor.rotation);
            else
                _loadingCamera.transform.SetPositionAndRotation(_stage.position + new Vector3(0f, 0f, -10f), Quaternion.identity);
            if (view == null) return;
            // 视角是设计宽高比下的值，CameraFit 按画面区域保证它完整显示。
            if (_loadingCamera.TryGetComponent<CameraFit>(out var fit)) fit.DesignFieldOfView = view.FieldOfView;
            else _loadingCamera.fieldOfView = view.FieldOfView;
            _loadingCamera.backgroundColor = view.Background;
            if (_fade != null)
            {
                var c = view.Background;
                _fade.color = new Color(c.r, c.g, c.b, _fade.color.a);
            }
        }

        bool CanCrossfadePublic => IsVisible && _host != null && _host.IsPublicActive;

        async UniTaskVoid CrossfadeAsync(GameObject prefab)
        {
            int version = ++_crossfadeVersion;
            _crossfadePrefab = prefab;
            _crossfadeApplied = false;
            _swapping = true;
            try
            {
                await FadeAsync(0f, 1f, version);
                if (version != _crossfadeVersion) return;
                if (!CanCrossfadePublic)
                {
                    _pendingPrefab = prefab;
                    return;
                }
                ApplyView(prefab);
                _crossfadeApplied = true;
                await FadeAsync(1f, 0f, version);
            }
            catch (System.OperationCanceledException)
            {
            }
            finally
            {
                if (version == _crossfadeVersion)
                {
                    _swapping = false;
                    _crossfadePrefab = null;
                    _crossfadeApplied = false;
                    SetFade(0f);
                }
            }
        }

        async UniTask FadeAsync(float from, float to, int version)
        {
            for (float t = 0f; t < _fadeSeconds && IsVisible && version == _crossfadeVersion; t += Time.unscaledDeltaTime)
            {
                if (!CanCrossfadePublic) return;
                SetFade(Mathf.Lerp(from, to, t / _fadeSeconds));
                await UniTask.Yield(destroyCancellationToken);
                if (version != _crossfadeVersion) return;
            }
            if (version == _crossfadeVersion && IsVisible && CanCrossfadePublic) SetFade(to);
        }

        void SetFade(float alpha)
        {
            if (_fade != null)
            {
                var c = _fade.color;
                _fade.color = new Color(c.r, c.g, c.b, alpha);
            }
            if (_host != null && _host.IsPublicActive) _host.SetFadeAlpha(alpha);
        }

        /// <summary>显示一行消息并隐藏进度条（例如初始化失败）。正在等的提示按取消处理。</summary>
        public void ShowMessage(string message)
        {
            _prompt?.TrySetCanceled();
            ClosePrompt();
            _host.SetMessageText(message);
            _host.SetBarVisible(false);
            Show();
        }

        /// <summary>
        /// 在进度条上方显示一行提示和一个按钮（进度条保持显示），等玩家点按钮。Loading 界面隐藏着时会显示出来。
        /// 同一时间只有一个提示，新的会顶掉旧的（旧的按取消处理）。ct 取消时收起提示，抛 OperationCanceledException。
        /// </summary>
        public async UniTask PromptAsync(string message, string buttonText, CancellationToken ct = default)
            => await ChooseAsync(message, buttonText, null, false, ct);

        /// <summary>
        /// 和 PromptAsync 一样，但可以有第二个按钮（secondButton 不为 null 时，排在右边），返回被点的按钮序号（0 / 1）。
        /// hideBar 为 true 时提示期间收起进度条（例如要更新才能进游戏，进度不会再走了），提示收起时恢复。
        /// </summary>
        public async UniTask<int> ChooseAsync(string message, string firstButton, string secondButton, bool hideBar, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _prompt?.TrySetCanceled();

            var prompt = new UniTaskCompletionSource<int>();
            _prompt = prompt;
            _host.ShowPromptState(message, firstButton, secondButton, !hideBar);
            Show();
            int mainThread = _mainThreadId != 0 ? _mainThreadId : Thread.CurrentThread.ManagedThreadId;
            try
            {
                // 主线程取消同步生效（调用方立刻看到提示已收起）；计时器线程（CancelAfter）取消回到主线程再改界面状态。
                using (ct.CanBeCanceled ? ct.Register(() =>
                       {
                           if (Thread.CurrentThread.ManagedThreadId == mainThread) prompt.TrySetCanceled(ct);
                           else UniTask.Post(() => prompt.TrySetCanceled(ct));
                       }) : default)
                    return await prompt.Task;
            }
            finally
            {
                if (_prompt == prompt)
                {
                    ClosePrompt();
                    _host.SetBarVisible(true);
                }
            }
        }

        /// <summary>模拟点击提示区的按钮（测试用；index 0 是第一个、1 是第二个），走的是和真实点击相同的回调。</summary>
        public void ClickPromptButton(int index = 0)
        {
            _host.PromptClicked(index);
        }

        /// <summary>宿主按钮回调解开当前等待的提示。</summary>
        internal void ResolvePrompt(int index)
        {
            _prompt?.TrySetResult(index);
        }

        void ClosePrompt()
        {
            _prompt = null;
            _host?.ClearPromptUIState();
        }

        void Awake()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            _host = new LoadingInterfaceHost(this, Progress, _fillSpeed);
            _promptButton.onClick.AddListener(() => _host.PromptClicked(0));
            _promptButton.gameObject.SetActive(false);
            _secondaryButton.onClick.AddListener(() => _host.PromptClicked(1));
            _secondaryButton.gameObject.SetActive(false);

            _loadingCamera.enabled = false;
            _loadingCamera.cullingMask = UiManager.LayerBit(UiManager.LoadingStageLayer);
            var ui = UiManager.Instance;
            if (ui != null) ui.BindCanvas(_canvas, UiManager.LoadingUiLayer, UiManager.LoadingSorting);
            else UiManager.SetLayerRecursively(_canvas.gameObject, UiManager.LoadingUiLayer);
            SetFade(0f);
            if (_defaultView != null) PrepareView(_defaultView);
            Activate(_defaultView);

            // 预制体里功能界面是打开的：宿主初始为隐藏，把公共视觉和相机/输入状态收起来。
            _content.SetActive(false);
            _stage.gameObject.SetActive(false);
            ApplyLoadingVisible(false);
        }

        void OnDestroy()
        {
            _host?.Dispose();
            if (Instance == this) Instance = null;
        }

        void Update()
        {
            if (!IsVisible) return;
            _host.Tick(Time.unscaledDeltaTime);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Instance = null;
            _mainThreadId = 0;
        }
    }
}
