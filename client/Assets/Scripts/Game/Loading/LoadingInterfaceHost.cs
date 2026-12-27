using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 加载界面宿主：持有可见/进度/消息/提示状态，管理公共界面和可互换窗口的显示、交接与回退。
    /// 只使用 Configure 注入的资源管理器和常驻作用域，不直接读全局服务。
    /// 按目标场景准备界面：本地或已缓存的界面在显示前准备好，需要下载的界面先用公共界面并在后台下载，就绪后按进度边界交接；
    /// 失败或过期结果按代际和目标校验处理，失败不缓存，下次再试。
    /// </summary>
    public sealed class LoadingInterfaceHost : ILoadingInterfaceCallbacks
    {
        /// <summary>界面加载失败的类别：下载失败按警告处理，加载/打开失败按错误处理。</summary>
        enum FailureKind
        {
            Load,
            Download,
            Open,
        }

        sealed class ReadyInterface
        {
            public LoadingInterfaceDescriptor Descriptor;
            public LoadingInterfaceWindow Window;
        }

        sealed class InterfaceLoadOperation
        {
            public InterfaceLoadOperation(string prefabKey, bool needsDownload)
            {
                PrefabKey = prefabKey;
                NeedsDownload = needsDownload;
            }

            public string PrefabKey { get; }
            public bool NeedsDownload { get; }
            public FailureKind Kind { get; set; } = FailureKind.Load;
            public Exception Error { get; set; }
            public GameObject Prefab { get; set; }
            public readonly UniTaskCompletionSource<GameObject> Completion = new UniTaskCompletionSource<GameObject>();
        }

        readonly LoadingScreen _screen;
        readonly LoadingProgress _progress;
        readonly float _fillSpeed;

        IAssetManager _assets;
        AssetScope _persistentScope;

        bool _isVisible;
        float _displayedProgress;
        bool _ending;
        float _fadeAlpha;
        string _message;
        bool _barVisible = true;
        bool _promptVisible;
        string _promptMessage;
        string _promptFirstButton;
        string _promptSecondButton;
        bool _promptAwaiting;

        string _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
        string _targetInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
        string _lastInterfaceFallback;
        string _currentSceneKey = string.Empty;
        int _swapCount;
        int _generation;
        LoadingInterfaceWindow _activeWindow;
        bool _activeWindowShown;

        readonly Dictionary<string, ReadyInterface> _ready = new Dictionary<string, ReadyInterface>(StringComparer.Ordinal);
        readonly Dictionary<string, InterfaceLoadOperation> _loads = new Dictionary<string, InterfaceLoadOperation>(StringComparer.Ordinal);

        internal LoadingInterfaceHost(LoadingScreen screen, LoadingProgress progress, float fillSpeed)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _progress = progress ?? throw new ArgumentNullException(nameof(progress));
            _fillSpeed = fillSpeed;
            LoadingInterfaceRegistry.Changed += OnRegistryChanged;
        }

        /// <summary>加载是否正在显示。</summary>
        public bool IsVisible => _isVisible;

        /// <summary>当前激活的是不是内置的框架公共加载界面。</summary>
        public bool IsPublicActive => _activeInterfaceId == LoadingInterfaceRegistry.FrameworkPublic && _activeWindow == null;

        /// <summary>平滑后的显示进度。</summary>
        public float DisplayedProgress => _displayedProgress;

        /// <summary>当前激活的界面 id。</summary>
        public string ActiveInterfaceId => _activeInterfaceId;

        /// <summary>最近一次 PrepareSceneAsync 解析出的目标界面 id。</summary>
        public string TargetInterfaceId => _targetInterfaceId;

        /// <summary>
        /// 最近一次非公共界面准备/激活是否回退到框架公共界面：回退时记录失败的目标界面 id；
        /// 之后任意非公共界面成功激活（可见或隐藏准备）或测试复位时清空；可见/隐藏路径一致。
        /// </summary>
        public string LastInterfaceFallback => _lastInterfaceFallback;

        /// <summary>已显示的界面交换次数（只在加载界面可见时切换界面计数；隐藏准备不计数）。</summary>
        public int InterfaceSwapCount => _swapCount;

        /// <summary>当前完整状态快照。</summary>
        public LoadingInterfaceState State => CreateState();

        /// <summary>当前消息文字；没有时为 null。</summary>
        public string Message => _message;

        /// <summary>进度条是否显示。</summary>
        public bool BarVisible => _barVisible;

        /// <summary>提示区是否显示。</summary>
        public bool PromptVisible => _promptVisible;

        /// <summary>提示区文字；没有提示时为 null。</summary>
        public string PromptMessage => _promptMessage;

        /// <summary>提示区第一个按钮的文字。</summary>
        public string PromptFirstButton => _promptFirstButton;

        /// <summary>提示区第二个按钮的文字；null 表示只有一个按钮。</summary>
        public string PromptSecondButton => _promptSecondButton;

        /// <summary>是否正在等待提示按钮点击。</summary>
        public bool PromptAwaiting => _promptAwaiting;

        /// <summary>当前激活的窗口；公共界面激活时为 null。</summary>
        internal LoadingInterfaceWindow ActiveWindow => _activeWindow;

        internal bool HasInjectedAssets => _assets != null && _persistentScope != null;

        internal IAssetManager Assets => _assets;

        internal AssetScope PersistentScope => _persistentScope;

        internal string CurrentSceneKey => _currentSceneKey;

        /// <summary>装配/测试注入的资源管理器和常驻作用域（只保存，不启动任何检查/下载）。</summary>
        public void Configure(IAssetManager assets, AssetScope persistentScope)
        {
            _assets = assets;
            _persistentScope = persistentScope;
        }

        /// <summary>生成当前完整状态快照（值类型，不分配堆内存）。</summary>
        public LoadingInterfaceState CreateState() => new LoadingInterfaceState(
            _isVisible,
            _progress.Value,
            _displayedProgress,
            _progress.Stage,
            _message,
            _barVisible,
            _promptVisible,
            _promptMessage,
            _promptFirstButton,
            _promptSecondButton,
            _promptAwaiting,
            _fadeAlpha,
            _ending);

        // ---- 状态写入（LoadingScreen 门面调用） ----

        /// <summary>Begin 的复位：显示进度归零、进度条显示、消息收起（提示状态保留，和旧行为一致）。</summary>
        public void ResetForBegin()
        {
            _displayedProgress = 0f;
            _barVisible = true;
            _message = null;
            NotifyStateChanged();
        }

        /// <summary>收尾标记：EndAsync 开始至 Hide 完成。</summary>
        public void SetEnding(bool ending)
        {
            if (_ending == ending) return;
            _ending = ending;
            NotifyStateChanged();
        }

        /// <summary>更新淡入淡出遮罩不透明度。</summary>
        public void SetFadeAlpha(float alpha)
        {
            if (_fadeAlpha == alpha) return;
            _fadeAlpha = alpha;
            if (_activeWindow != null) ApplyWindowStateSafe(_activeWindow);
        }

        /// <summary>显示一行消息（消息区的文字；null 表示收起）。</summary>
        public void SetMessageText(string message)
        {
            _message = message;
            NotifyStateChanged();
        }

        /// <summary>设置进度条显隐。</summary>
        public void SetBarVisible(bool visible)
        {
            if (_barVisible == visible) return;
            _barVisible = visible;
            NotifyStateChanged();
        }

        /// <summary>进入提示状态：消息、提示文字、按钮和进度条显隐一次写入。</summary>
        public void ShowPromptState(string message, string firstButton, string secondButton, bool barVisible)
        {
            _message = message;
            _promptVisible = true;
            _promptMessage = message;
            _promptFirstButton = firstButton;
            _promptSecondButton = secondButton;
            _promptAwaiting = true;
            _barVisible = barVisible;
            NotifyStateChanged();
        }

        /// <summary>收起提示和消息区（不动进度条，进度条由调用方按原逻辑恢复）。</summary>
        public void ClearPromptUIState()
        {
            _promptVisible = false;
            _promptMessage = null;
            _promptFirstButton = null;
            _promptSecondButton = null;
            _promptAwaiting = false;
            _message = null;
            NotifyStateChanged();
        }

        /// <summary>由 LoadingScreen.Update 驱动：平滑显示进度并广播状态。</summary>
        public void Tick(float deltaTime)
        {
            if (!_isVisible) return;
            _displayedProgress = Mathf.MoveTowards(_displayedProgress, _progress.Value, _fillSpeed * deltaTime);
            NotifyStateChanged();
        }

        // ---- 显示/隐藏 ----

        /// <summary>显示加载界面：公共界面或已缓存/准备好的非公共窗口。</summary>
        public void Show()
        {
            if (_isVisible) return;
            _isVisible = true;
            if (_activeWindow != null)
            {
                LoadingInterfaceWindow window = _activeWindow;
                try
                {
                    window.gameObject.SetActive(true);
                    UiManager ui = UiManager.Instance;
                    if (ui != null) ui.ReplaceLoadingWindow(window.gameObject, this);
                    _activeWindowShown = true;
                    _screen.SetShown(false);
                    ApplyWindowStateOrThrow(window);
                    window.OnWindowShown();
                }
                catch (Exception e)
                {
                    HandleWindowOpenFailure(window, _activeInterfaceId, PrefabKeyForWindow(_activeInterfaceId, window), e, null, false);
                    _screen.ApplyLoadingVisible(true);
                    return;
                }
                _screen.ApplyLoadingVisible(true);
                GameLog.Info($"[Loading] interface active: '{_activeInterfaceId}' (progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage})");
                _screen.NotifyInterfaceActivated();
            }
            else
            {
                if (!IsPublicActive) ResetActiveToPublic();
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
                _screen.ApplyPublicState(CreateState(), true);
                _screen.ApplyLoadingVisible(true);
                _screen.NotifyInterfaceActivated();
            }
        }

        /// <summary>隐藏加载界面：关闭窗口槽/公共视觉，关掉相机、输入阻挡和界面系统的 Loading 状态。</summary>
        public void Hide()
        {
            if (!_isVisible)
            {
                if (_ending)
                {
                    _ending = false;
                    NotifyStateChanged();
                }
                return;
            }
            _screen.PrepareForInterfaceSwitch();
            _isVisible = false;
            _ending = false;
            LoadingInterfaceWindow window = _activeWindow;
            bool wasShown = _activeWindowShown;
            _activeWindow = null;
            _activeWindowShown = false;
            if (window != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(window.gameObject);
                DeactivateWindow(window, wasShown);
            }
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            _screen.SetShown(false);
            _screen.ApplyLoadingVisible(false);
        }

        // ---- 界面窗口 ----

        /// <summary>
        /// 把已准备好的非公共窗口设为激活界面（加载器在加载/绑定后调用；契约测试用它验证宿主行为）。
        /// 可见时在同一调用栈内完成先备新、再激活新、再退出旧的交接；隐藏时只缓存为下一次显示的目标。
        /// 可见时非公共交换遵循进度边界：达到阈值、正在收尾或已隐藏时不换并记为延后。
        /// </summary>
        public void PresentWindow(LoadingInterfaceWindow window, string interfaceId)
        {
            if (window == null) throw new ArgumentNullException(nameof(window));
            if (string.IsNullOrWhiteSpace(interfaceId) || string.Equals(interfaceId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
                throw new ArgumentException("A non-public loading interface id is required.", nameof(interfaceId));

            if (_activeWindow == window && _activeInterfaceId == interfaceId)
            {
                ApplyWindowStateSafe(window);
                return;
            }

            if (_isVisible && !LoadingInterfaceSwapPolicy.ShouldSwap(_isVisible, _ending, _displayedProgress, _screen.SwapMaxProgress))
            {
                GameLog.Info($"[Loading] interface deferred: '{interfaceId}' " +
                             $"(progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage}, threshold={_screen.SwapMaxProgress:F2})");
                return;
            }
            ActivateWindow(window, interfaceId);
        }

        /// <summary>
        /// 目标场景的界面准备。无映射/未知映射时目标为框架公共界面；已就绪的界面直接用（本地加载在隐藏时等就绪，
        /// 可见时异步加载后按进度边界交接）；需要下载的界面保持公共界面并在后台下载，不阻塞启动或场景加载。
        /// </summary>
        public async UniTask PrepareSceneAsync(string sceneKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SyncRegistryCache();
            _generation++;
            int generation = _generation;
            _currentSceneKey = sceneKey ?? string.Empty;
            LoadingInterfaceDescriptor target = ResolveTarget(sceneKey);
            _targetInterfaceId = target.Id;
            GameLog.Info($"[Loading] interface resolved: scene='{_currentSceneKey}' -> '{target.Id}' (generation={generation})");

            if (target.IsFrameworkPublic)
            {
                if (!IsPublicActive || _activeWindow != null) SwitchToPublic();
                return;
            }

            if (TryGetReadyEntry(target, out ReadyInterface ready))
            {
                if (_isVisible)
                {
                    if (_activeWindow == ready.Window && _activeInterfaceId == target.Id)
                    {
                        ApplyWindowStateSafe(ready.Window);
                        return;
                    }
                    if (LoadingInterfaceSwapPolicy.ShouldSwap(_isVisible, _ending, _displayedProgress, _screen.SwapMaxProgress))
                    {
                        ActivateWindow(ready.Window, target.Id);
                    }
                    else
                    {
                        GameLog.Info($"[Loading] interface deferred: '{target.Id}' " +
                                     $"(progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage}, threshold={_screen.SwapMaxProgress:F2})");
                    }
                }
                else
                {
                    ActivateWindow(ready.Window, target.Id);
                }
                return;
            }

            if (_activeWindow != null && string.Equals(_activeInterfaceId, target.Id, StringComparison.Ordinal))
            {
                // 已经是目标界面（例如已呈现的窗口）：保持当前界面并按最新状态刷新。
                ApplyWindowStateSafe(_activeWindow);
                return;
            }

            if (!HasInjectedAssets)
            {
                // 没注入资源管理器/常驻作用域时只有公共界面路径，本次显示确定用公共界面。
                if (!IsPublicActive || _activeWindow != null) SwitchToPublic();
                return;
            }

            // 目标非公共且尚未就绪或之前失败：本次可见显示必须是公共界面（不保留上一个非公共界面）。
            if (!IsPublicActive || _activeWindow != null) SwitchToPublic();

            if (_loads.TryGetValue(target.PrefabKey, out InterfaceLoadOperation existing))
            {
                if (!_isVisible && !existing.NeedsDownload)
                {
                    await HandleOperationAsync(existing, target, generation);
                }
                else
                {
                    HandleOperationAsync(existing, target, generation).Forget();
                }
                return;
            }

            long size;
            GameLog.Info($"[Loading] interface checking: '{target.Id}' key='{target.PrefabKey}' (generation={generation})");
            try
            {
                size = await _assets.GetDownloadSizeAsync(new[] { target.PrefabKey }, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                HandleInterfaceFailure(target, FailureKind.Load, e, generation, target.PrefabKey);
                return;
            }

            if (_loads.TryGetValue(target.PrefabKey, out existing))
            {
                if (!_isVisible && !existing.NeedsDownload)
                {
                    await HandleOperationAsync(existing, target, generation);
                }
                else
                {
                    HandleOperationAsync(existing, target, generation).Forget();
                }
                return;
            }

            bool needsDownload = size != 0;
            var operation = new InterfaceLoadOperation(target.PrefabKey, needsDownload);
            _loads[target.PrefabKey] = operation;
            GameLog.Info($"[Loading] interface loading: '{target.Id}' key='{target.PrefabKey}' size={size} " +
                         $"mode={(needsDownload ? "download" : "local")} (generation={generation})");
            RunLoadOperationAsync(operation);

            if (!needsDownload && !_isVisible)
            {
                // 隐藏时的本地/已缓存目标：等本地加载完成再返回，Begin 直接显示目标界面（不闪公共界面）。
                await HandleOperationAsync(operation, target, generation);
            }
            else
            {
                // 可见时本地加载与远程下载都在后台完成，就绪回调按边界决定交接或延后。
                HandleOperationAsync(operation, target, generation).Forget();
            }
        }

        /// <summary>测试复位：销毁缓存窗口、清掉窗口槽/缓存/代际/诊断，恢复公共界面。</summary>
        public void ResetForTests()
        {
            _screen.PrepareForInterfaceSwitch();
            _generation++;
            _loads.Clear();

            LoadingInterfaceWindow active = _activeWindow;
            bool wasShown = _activeWindowShown;
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            if (active != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(active.gameObject);
                DeactivateWindow(active, wasShown);
            }
            DestroyAllCachedWindows(keep: null);
            _targetInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            _lastInterfaceFallback = null;
            _swapCount = 0;
            _currentSceneKey = string.Empty;
            _displayedProgress = 0f;
            _ending = false;
            _fadeAlpha = 0f;
            _message = null;
            _barVisible = true;
            _promptVisible = false;
            _promptMessage = null;
            _promptFirstButton = null;
            _promptSecondButton = null;
            _promptAwaiting = false;
            if (_isVisible)
            {
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
            }
            _screen.ApplyPublicState(CreateState(), true);
        }

        /// <summary>LoadingScreen 销毁时的清理：关掉窗口槽，清掉宿主回调。</summary>
        internal void Dispose()
        {
            LoadingInterfaceRegistry.Changed -= OnRegistryChanged;
            LoadingInterfaceWindow window = _activeWindow;
            _activeWindow = null;
            _activeWindowShown = false;
            if (window != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(window.gameObject);
            }
            DestroyAllCachedWindows(keep: null);
            _loads.Clear();
        }

        // ---- ILoadingInterfaceCallbacks ----

        /// <summary>提示区按钮点击：校验当前提示与按钮，再交给 LoadingScreen 解析同一个等待源。</summary>
        public void PromptClicked(int index)
        {
            if (!_promptVisible) throw new InvalidOperationException("No prompt is showing.");
            if (!_isVisible) throw new InvalidOperationException($"Prompt button {index} is not showing.");
            if (index != 0 && _promptSecondButton == null)
                throw new InvalidOperationException($"Prompt button {index} is not showing.");
            _screen.ResolvePrompt(index == 0 ? 0 : 1);
        }

        /// <summary>活动窗口被外部销毁或失活：清掉槽/缓存，回到公共界面并保留当前状态。</summary>
        public void WindowLost(LoadingInterfaceWindow window)
        {
            if (window != null && _activeWindow != window) return;
            string lostId = _activeInterfaceId;
            LoadingInterfaceWindow active = _activeWindow;
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            if (_ready.TryGetValue(lostId, out ReadyInterface cached) && cached.Window == active)
            {
                _ready.Remove(lostId);
            }
            if (active != null && active != window) DeactivateWindow(active, true);
            if (!string.Equals(lostId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
            {
                _lastInterfaceFallback = lostId;
                if (_isVisible)
                {
                    _swapCount++;
                    LogSwap(lostId, LoadingInterfaceRegistry.FrameworkPublic);
                }
            }
            if (_isVisible)
            {
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
                _screen.ApplyPublicState(CreateState(), true);
                _screen.NotifyInterfaceActivated();
            }
        }

        // ---- 内部：选择/加载/回调 ----

        LoadingInterfaceDescriptor ResolveTarget(string sceneKey)
        {
            if (!string.IsNullOrWhiteSpace(sceneKey)
                && LoadingInterfaceRegistry.TryResolve(sceneKey, out LoadingInterfaceDescriptor binding)
                && !binding.IsFrameworkPublic
                && !string.IsNullOrWhiteSpace(binding.Id)
                && !string.IsNullOrWhiteSpace(binding.PrefabKey))
            {
                return binding;
            }
            return new LoadingInterfaceDescriptor(LoadingInterfaceRegistry.FrameworkPublic, string.Empty);
        }

        void RunLoadOperationAsync(InterfaceLoadOperation operation)
        {
            RunLoadOperationCoreAsync(operation).Forget();
        }

        async UniTaskVoid RunLoadOperationCoreAsync(InterfaceLoadOperation operation)
        {
            GameObject prefab = null;
            Exception error = null;
            FailureKind kind = FailureKind.Load;
            bool canceled = false;
            AssetScope scope = _persistentScope;
            IAssetManager assets = _assets;
            try
            {
                if (operation.NeedsDownload)
                {
                    try
                    {
                        await assets.DownloadAsync(new[] { operation.PrefabKey }, null, scope.Token);
                    }
                    catch (OperationCanceledException) when (scope.Token.IsCancellationRequested)
                    {
                        canceled = true;
                    }
                    catch (OperationCanceledException e)
                    {
                        error = e;
                        kind = FailureKind.Download;
                    }
                    catch (Exception e)
                    {
                        error = e;
                        kind = FailureKind.Download;
                    }
                }
                if (!canceled && error == null)
                {
                    try
                    {
                        prefab = await scope.LoadAsync<GameObject>(operation.PrefabKey, scope.Token);
                    }
                    catch (OperationCanceledException) when (scope.Token.IsCancellationRequested)
                    {
                        canceled = true;
                    }
                    catch (Exception e)
                    {
                        error = e;
                        kind = FailureKind.Load;
                    }
                }
            }
            finally
            {
                if (_loads.TryGetValue(operation.PrefabKey, out InterfaceLoadOperation current) && ReferenceEquals(current, operation))
                    _loads.Remove(operation.PrefabKey);
            }
            operation.Kind = kind;
            if (canceled)
            {
                operation.Completion.TrySetCanceled();
                return;
            }
            if (error != null)
            {
                operation.Error = error;
                // UniTaskCompletionSource 把 OperationCanceledException 当取消处理；这里只有 scope.Token 取消才算静默取消，
                // 其余（如下载/加载实现自己抛的取消异常）必须走失败回退与日志，不能变成无人观察的取消。
                Exception completionError = error is OperationCanceledException
                    ? new InvalidOperationException($"Loading interface operation was canceled: {error.Message}", error)
                    : error;
                operation.Completion.TrySetException(completionError);
                return;
            }
            operation.Prefab = prefab;
            operation.Completion.TrySetResult(prefab);
        }

        async UniTask HandleOperationAsync(InterfaceLoadOperation operation, LoadingInterfaceDescriptor target, int generation)
        {
            GameObject prefab;
            try
            {
                prefab = await operation.Completion.Task;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                HandleInterfaceFailure(target, operation.Kind, operation.Error ?? e, generation, operation.PrefabKey);
                return;
            }

            if (!IsDescriptorCurrent(target))
            {
                // 加载期间被注销/重置：不要再建窗口或缓存。
                return;
            }
            LoadingInterfaceWindow window;
            try
            {
                window = EnsureReadyWindow(target, prefab);
            }
            catch (Exception e)
            {
                HandleInterfaceFailure(target, FailureKind.Open, e, generation, target.PrefabKey);
                return;
            }

            bool current = IsCurrent(generation, target);
            GameLog.Info($"[Loading] interface ready: '{target.Id}' (key='{target.PrefabKey}', generation={generation}, current={current})");
            if (!current) return; // 过期成功只缓存 ready，不切换界面

            if (_isVisible)
            {
                if (_activeWindow == window && _activeInterfaceId == target.Id)
                {
                    ApplyWindowStateSafe(window);
                    return;
                }
                if (LoadingInterfaceSwapPolicy.ShouldSwap(_isVisible, _ending, _displayedProgress, _screen.SwapMaxProgress))
                {
                    ActivateWindow(window, target.Id);
                }
                else
                {
                    GameLog.Info($"[Loading] interface deferred: '{target.Id}' " +
                                 $"(progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage}, threshold={_screen.SwapMaxProgress:F2})");
                }
            }
            else
            {
                ActivateWindow(window, target.Id);
            }
        }

        LoadingInterfaceWindow EnsureReadyWindow(LoadingInterfaceDescriptor target, GameObject prefab)
        {
            if (_ready.TryGetValue(target.Id, out ReadyInterface cached))
            {
                if (cached.Descriptor.PrefabKey == target.PrefabKey && cached.Window != null) return cached.Window;
                _ready.Remove(target.Id);
                DestroyWindow(cached.Window);
            }
            if (prefab == null)
                throw new InvalidOperationException($"Loading interface '{target.Id}' loaded a null prefab for key '{target.PrefabKey}'.");
            if (prefab.GetComponent<LoadingInterfaceWindow>() == null)
                throw new InvalidOperationException($"'{target.PrefabKey}' has no LoadingInterfaceWindow component on its root.");

            LoadingInterfaceWindow window = null;
            GameObject instance = null;
            Exception logged = null;
            void Capture(string condition, string stackTrace, LogType type)
            {
                if (logged != null) return;
                if (type == LogType.Exception || (type == LogType.Error && stackTrace != null && stackTrace.IndexOf("Awake", StringComparison.Ordinal) >= 0))
                    logged = new InvalidOperationException(condition);
            }
            Application.logMessageReceived += Capture;
            try
            {
                instance = UnityEngine.Object.Instantiate(prefab);
                UnityEngine.Object.DontDestroyOnLoad(instance);
                window = instance.GetComponent<LoadingInterfaceWindow>();
                if (window == null)
                    throw new InvalidOperationException($"'{target.PrefabKey}' has no LoadingInterfaceWindow component on its root.");
                if (!instance.activeSelf) instance.SetActive(true);
                instance.SetActive(false);
                if (logged != null) throw logged;
                window.Bind(this);
                LoadingInterfaceState state = CreateState();
                window.ApplyState(in state);
            }
            catch
            {
                if (window != null) DestroyWindow(window);
                else if (instance != null) UnityEngine.Object.Destroy(instance);
                throw;
            }
            finally
            {
                Application.logMessageReceived -= Capture;
            }
            _ready[target.Id] = new ReadyInterface { Descriptor = target, Window = window };
            return window;
        }

        bool TryGetReadyEntry(LoadingInterfaceDescriptor target, out ReadyInterface ready)
        {
            if (_ready.TryGetValue(target.Id, out ready))
            {
                if (ready.Descriptor.PrefabKey == target.PrefabKey && ready.Window != null) return true;
                _ready.Remove(target.Id);
                DestroyWindow(ready.Window);
                ready = null;
            }
            return false;
        }

        void HandleInterfaceFailure(LoadingInterfaceDescriptor target, FailureKind kind, Exception e, int generation, string prefabKey)
        {
            bool current = IsCurrent(generation, target);
            if (!current)
            {
                GameLog.Info($"[Loading] interface failed (stale, ignored): '{target.Id}' (generation={generation}, key='{prefabKey}'): {e.Message}");
                return;
            }
            _lastInterfaceFallback = target.Id;
            string key = string.IsNullOrEmpty(prefabKey) ? target.PrefabKey : prefabKey;
            string message;
            if (kind == FailureKind.Download)
            {
                message = $"[Loading] interface failed: downloading '{target.Id}' (key='{key}') failed; falling back to '{LoadingInterfaceRegistry.FrameworkPublic}': {e}";
                GameLog.Warn(message);
            }
            else
            {
                message = $"[Loading] Failed to use loading interface '{target.Id}' (interface failed: key='{key}'); " +
                          $"falling back to '{LoadingInterfaceRegistry.FrameworkPublic}': {e}";
                GameLog.Error(message);
            }
            EnsurePublicActive();
            if (_ready.TryGetValue(target.Id, out ReadyInterface cached))
            {
                _ready.Remove(target.Id);
                if (cached.Window != null) DestroyWindow(cached.Window);
            }
            string title = kind == FailureKind.Download
                ? $"Loading interface download failed: {target.Id}"
                : $"Loading interface failed: {target.Id}";
            DevHooks.AskAsync(title, $"Target: {target.Id}\nPrefab key: {key}\nScene: {_currentSceneKey}\n{e}", DevHooks.CloseButtons, 0).Forget();
        }

        void HandleWindowOpenFailure(LoadingInterfaceWindow window, string interfaceId, string prefabKey, Exception e,
            LoadingInterfaceWindow oldWindow, bool oldWasShown)
        {
            _lastInterfaceFallback = interfaceId;
            string key = prefabKey ?? string.Empty;
            GameLog.Error($"[Loading] Failed to use loading interface '{interfaceId}' (interface failed opening" +
                          $"{(string.IsNullOrEmpty(key) ? "" : $" key='{key}'")}): falling back to '{LoadingInterfaceRegistry.FrameworkPublic}': {e}");
            UiManager ui = UiManager.Instance;
            if (ui != null)
            {
                if (window != null) ui.CloseLoadingWindow(window.gameObject);
                if (oldWindow != null && oldWindow != window) ui.CloseLoadingWindow(oldWindow.gameObject);
            }
            if (window != null)
            {
                RemoveCachedWindowReference(window);
                DeactivateWindow(window, false);
                DestroyWindow(window);
            }
            if (oldWindow != null && oldWindow != window)
            {
                DeactivateWindow(oldWindow, oldWasShown);
            }
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            if (_isVisible)
            {
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
                _screen.ApplyPublicState(CreateState(), true);
                _screen.NotifyInterfaceActivated();
            }
            DevHooks.AskAsync($"Loading interface failed: {interfaceId}",
                $"Target: {interfaceId}\nPrefab key: {key}\nScene: {_currentSceneKey}\n{e}", DevHooks.CloseButtons, 0).Forget();
        }

        void HandleActiveWindowStateFailure(LoadingInterfaceWindow window, Exception e)
        {
            string interfaceId = _activeInterfaceId;
            string key = PrefabKeyForWindow(interfaceId, window);
            HandleWindowOpenFailure(window, interfaceId, key, e, null, false);
        }

        string PrefabKeyForWindow(string interfaceId, LoadingInterfaceWindow window)
        {
            if (window != null && _ready.TryGetValue(interfaceId, out ReadyInterface cached) && cached.Window == window)
                return cached.Descriptor.PrefabKey;
            if (TryGetDescriptor(interfaceId, out LoadingInterfaceDescriptor descriptor))
                return descriptor.PrefabKey;
            return string.Empty;
        }

        bool RemoveCachedWindowReference(LoadingInterfaceWindow window)
        {
            if (window == null) return false;
            string foundId = null;
            foreach (KeyValuePair<string, ReadyInterface> pair in _ready)
            {
                if (pair.Value.Window == window)
                {
                    foundId = pair.Key;
                    break;
                }
            }
            if (foundId == null) return false;
            _ready.Remove(foundId);
            return true;
        }

        void EnsurePublicActive()
        {
            string oldId = _activeInterfaceId;
            LoadingInterfaceWindow old = _activeWindow;
            bool oldShown = _activeWindowShown;
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            bool changed = old != null || !string.Equals(oldId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal);
            if (old != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(old.gameObject);
                DeactivateWindow(old, oldShown);
            }
            if (_isVisible)
            {
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
                _screen.ApplyPublicState(CreateState(), true);
                if (changed) _screen.NotifyInterfaceActivated();
            }
        }

        void ActivateWindow(LoadingInterfaceWindow window, string interfaceId)
        {
            LoadingInterfaceWindow oldWindow = _activeWindow;
            bool oldWasShown = _activeWindowShown;
            string oldId = _activeInterfaceId;
            _screen.PrepareForInterfaceSwitch();
            try
            {
                window.Bind(this);
                ApplyWindowStateOrThrow(window);
                if (_isVisible)
                {
                    window.gameObject.SetActive(true);
                    UiManager ui = UiManager.Instance;
                    if (ui != null) ui.ReplaceLoadingWindow(window.gameObject, this);
                    _activeWindow = window;
                    _activeInterfaceId = interfaceId;
                    _activeWindowShown = true;
                    window.OnWindowShown();
                    _screen.SetShown(false);
                    if (oldWindow != null && oldWindow != window) DeactivateWindow(oldWindow, oldWasShown);
                    if (!string.Equals(oldId, interfaceId, StringComparison.Ordinal))
                    {
                        _swapCount++;
                        LogSwap(oldId, interfaceId);
                    }
                    _lastInterfaceFallback = null;
                    GameLog.Info($"[Loading] interface active: '{interfaceId}' " +
                                 $"(progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage})");
                    _screen.NotifyInterfaceActivated();
                }
                else
                {
                    if (window.gameObject.activeSelf) window.gameObject.SetActive(false);
                    _activeWindow = window;
                    _activeInterfaceId = interfaceId;
                    _activeWindowShown = false;
                    _lastInterfaceFallback = null;
                    if (oldWindow != null && oldWindow != window)
                    {
                        UiManager ui = UiManager.Instance;
                        if (ui != null) ui.CloseLoadingWindow(oldWindow.gameObject);
                        DeactivateWindow(oldWindow, oldWasShown);
                    }
                }
            }
            catch (Exception e)
            {
                HandleWindowOpenFailure(window, interfaceId, PrefabKeyForWindow(interfaceId, window), e, oldWindow, oldWasShown);
            }
        }

        void SwitchToPublic()
        {
            string oldId = _activeInterfaceId;
            LoadingInterfaceWindow window = _activeWindow;
            bool wasShown = _activeWindowShown;
            _screen.PrepareForInterfaceSwitch();
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            if (window != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(window.gameObject);
                DeactivateWindow(window, wasShown);
            }
            if (_isVisible)
            {
                _screen.ApplyPendingPublicView();
                _screen.SetShown(true);
                _screen.ApplyPublicState(CreateState(), true);
            }
            if (_isVisible && !string.Equals(oldId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
            {
                _swapCount++;
                LogSwap(oldId, LoadingInterfaceRegistry.FrameworkPublic);
                _screen.NotifyInterfaceActivated();
            }
        }

        void ResetActiveToPublic()
        {
            LoadingInterfaceWindow window = _activeWindow;
            bool wasShown = _activeWindowShown;
            _activeWindow = null;
            _activeWindowShown = false;
            _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            if (window != null)
            {
                UiManager ui = UiManager.Instance;
                if (ui != null) ui.CloseLoadingWindow(window.gameObject);
                DeactivateWindow(window, wasShown);
            }
        }

        // ---- 内部：状态广播 ----

        void NotifyStateChanged()
        {
            if (IsPublicActive)
            {
                _screen.ApplyPublicState(CreateState(), false);
                return;
            }
            if (_activeWindow != null) ApplyWindowStateSafe(_activeWindow);
        }

        void ApplyWindowStateOrThrow(LoadingInterfaceWindow window)
        {
            LoadingInterfaceState state = CreateState();
            window.ApplyState(in state);
        }

        void ApplyWindowStateSafe(LoadingInterfaceWindow window)
        {
            if (window == null) return;
            try
            {
                ApplyWindowStateOrThrow(window);
            }
            catch (Exception e)
            {
                HandleActiveWindowStateFailure(window, e);
            }
        }

        // ---- 内部：登记表变化/缓存清理 ----

        void OnRegistryChanged()
        {
            SyncRegistryCache();
        }

        void SyncRegistryCache()
        {
            List<string> stale = null;
            foreach (KeyValuePair<string, ReadyInterface> pair in _ready)
            {
                if (!IsDescriptorCurrent(pair.Value.Descriptor))
                    (stale ?? (stale = new List<string>())).Add(pair.Key);
            }
            if (stale != null)
            {
                foreach (string id in stale)
                {
                    if (!_ready.TryGetValue(id, out ReadyInterface entry)) continue;
                    _ready.Remove(id);
                    if (entry.Window == null) continue;
                    if (entry.Window == _activeWindow)
                    {
                        string lostId = _activeInterfaceId;
                        bool wasShown = _activeWindowShown;
                        _activeWindow = null;
                        _activeWindowShown = false;
                        _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
                        UiManager ui = UiManager.Instance;
                        if (ui != null) ui.CloseLoadingWindow(entry.Window.gameObject);
                        DeactivateWindow(entry.Window, wasShown);
                        _lastInterfaceFallback = lostId;
                        if (_isVisible && !string.Equals(lostId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
                        {
                            _swapCount++;
                            LogSwap(lostId, LoadingInterfaceRegistry.FrameworkPublic);
                        }
                        if (_isVisible)
                        {
                            _screen.ApplyPendingPublicView();
                            _screen.SetShown(true);
                            _screen.ApplyPublicState(CreateState(), true);
                            _screen.NotifyInterfaceActivated();
                        }
                    }
                    DestroyWindow(entry.Window);
                }
            }
            if (_activeWindow != null
                && !string.Equals(_activeInterfaceId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal)
                && _ready.TryGetValue(_activeInterfaceId, out ReadyInterface activeEntry)
                && activeEntry.Window == _activeWindow)
            {
                // 场景映射被删掉（接口仍登记/缓存可用）：本次显示确定回退公共界面，缓存保留供别处复用。
                bool stillMapped = LoadingInterfaceRegistry.TryResolve(_currentSceneKey, out LoadingInterfaceDescriptor mapped)
                                   && !mapped.IsFrameworkPublic && mapped.Id == _activeInterfaceId;
                if (!stillMapped)
                {
                    string lostId = _activeInterfaceId;
                    bool wasShown = _activeWindowShown;
                    LoadingInterfaceWindow window = _activeWindow;
                    _activeWindow = null;
                    _activeWindowShown = false;
                    _activeInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
                    UiManager ui = UiManager.Instance;
                    if (ui != null) ui.CloseLoadingWindow(window.gameObject);
                    DeactivateWindow(window, wasShown);
                    _lastInterfaceFallback = lostId;
                    if (_isVisible && !string.Equals(lostId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
                    {
                        _swapCount++;
                        LogSwap(lostId, LoadingInterfaceRegistry.FrameworkPublic);
                    }
                    if (_isVisible)
                    {
                        _screen.ApplyPendingPublicView();
                        _screen.SetShown(true);
                        _screen.ApplyPublicState(CreateState(), true);
                        _screen.NotifyInterfaceActivated();
                    }
                }
            }
            if (!string.Equals(_targetInterfaceId, LoadingInterfaceRegistry.FrameworkPublic, StringComparison.Ordinal))
            {
                bool stillMapped = LoadingInterfaceRegistry.TryResolve(_currentSceneKey, out LoadingInterfaceDescriptor resolved)
                                   && !resolved.IsFrameworkPublic
                                   && resolved.Id == _targetInterfaceId;
                bool stillRegistered = TryGetDescriptor(_targetInterfaceId, out _);
                if (!stillRegistered || !stillMapped)
                    _targetInterfaceId = LoadingInterfaceRegistry.FrameworkPublic;
            }
        }

        bool IsDescriptorCurrent(LoadingInterfaceDescriptor descriptor)
        {
            if (descriptor.IsFrameworkPublic || string.IsNullOrEmpty(descriptor.Id)) return false;
            return LoadingInterfaceRegistry.TryGet(descriptor.Id, out LoadingInterfaceDescriptor current)
                   && !current.IsFrameworkPublic
                   && !string.IsNullOrWhiteSpace(current.PrefabKey)
                   && current.PrefabKey == descriptor.PrefabKey;
        }

        bool TryGetDescriptor(string interfaceId, out LoadingInterfaceDescriptor descriptor)
        {
            if (!string.IsNullOrWhiteSpace(interfaceId)
                && LoadingInterfaceRegistry.TryGet(interfaceId, out descriptor)
                && !descriptor.IsFrameworkPublic
                && !string.IsNullOrWhiteSpace(descriptor.PrefabKey))
            {
                return true;
            }
            descriptor = default;
            return false;
        }

        bool IsCurrent(int generation, LoadingInterfaceDescriptor target)
            => generation == _generation && string.Equals(_targetInterfaceId, target.Id, StringComparison.Ordinal);

        void DestroyAllCachedWindows(LoadingInterfaceWindow keep)
        {
            foreach (KeyValuePair<string, ReadyInterface> pair in _ready)
            {
                if (pair.Value.Window != null && pair.Value.Window != keep) DestroyWindow(pair.Value.Window);
            }
            _ready.Clear();
        }

        void DestroyWindow(LoadingInterfaceWindow window)
        {
            if (window == null) return;
            UnityEngine.Object.Destroy(window.gameObject);
        }

        static void DeactivateWindow(LoadingInterfaceWindow window, bool callHidden)
        {
            if (window == null) return;
            if (callHidden)
            {
                try
                {
                    window.OnWindowHidden();
                }
                catch (Exception e)
                {
                    GameLog.Exception(e);
                }
            }
            if (window != null && window.gameObject.activeSelf) window.gameObject.SetActive(false);
        }

        void LogSwap(string fromId, string toId)
        {
            GameLog.Info($"[Loading] interface swapped: {fromId} -> {toId} " +
                         $"(progress={_progress.Value:F2}, displayed={_displayedProgress:F2}, stage={_progress.Stage})");
        }
    }
}
