using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者界面：DEV、开发者面板、对话框和实时性能显示的小窗，一直在、换场景不销毁，盖在所有界面上面。
    /// 性能显示的小窗是 PerfHud。由 Bootstrap 最先创建（通过 DevHooks.EnsureUi），跨场景常驻，排在所有界面之上。
    /// 只在 Editor 和开发包里有（JunoFramework.Dev 程序集），正式包里没有。业务代码不直接调它，通过 DevHooks（DevInstaller 挂上）。
    /// 隐藏操作：在安全区左上角 2 秒内连点 5 次，或按 ` 键，打开 / 关闭面板。开发者模式关着时也能用（DEV 标记只在开发者模式开着时显示）。
    /// 读输入走 GameInput 给框架用的那部分（指针按下、键盘按键），只读不拦截，不影响游戏自己的点击。
    /// 面板（DevOverlay.Panel.cs）：左边一列是分组（DevGroup），右边是这一组的按钮，每个按钮旁边一行英文说明；
    /// 按钮由各模块登记在 Contracts 的 DevActionRegistry 里（DevOverlay 只转发和显示；可选模块不需要引用这个程序集）。
    /// 面板自带的按钮：Status 组的 Event Bus、Game Time、Log、Build Info、Hot Update，Tests &amp; Scenes 组的 Clear Download Cache。
    /// 对话框两种：ShowDialogAsync 给业务代码（经 DevHooks）和跑完才弹的结果，开发者模式关着时不显示；
    /// ShowPanelDialogAsync 给面板上点了马上弹的，开发者模式关着时也显示（是人主动点的）。
    /// </summary>
    public sealed partial class DevOverlay : MonoBehaviour
    {
        const int SortingOrder = 32000;
        const int MaxDetailsLength = 12000;
        const Key PanelKey = Key.Backquote;

        /// <summary>面板自带的按钮（Status 组）：全局事件系统的订阅和最近的事件（EventBus.Global.Describe()），同时打一条 [Dev] 日志。</summary>
        public const string EventBusAction = "Event Bus";

        /// <summary>面板自带的按钮（Status 组）：GameTime 的申请和帧率（客户端的时间；服务器的业务时间是 Server Time 组）。</summary>
        public const string GameTimeAction = "Game Time";

        /// <summary>面板自带的按钮（Status 组）：日志页（DevLog 收集的最近几百条日志，按级别、标签筛选，Copy 复制当前筛选的全部）。</summary>
        public const string LogAction = "Log";

        /// <summary>面板自带的按钮（Status 组）：完整的包信息（面板顶上只留一行简短的）。</summary>
        public const string BuildInfoAction = "Build Info";

        /// <summary>面板自带的按钮（Status 组）：热更新的 guard/已验证内容/备份状态和这次启动的补丁结果。</summary>
        public const string HotUpdateAction = "Hot Update";

        /// <summary>面板自带的轮换行（Tests &amp; Scenes 组）：清空已下载的 bundle 缓存，结果写在 Now 里。WebGL 上不可用。</summary>
        public const string ClearCacheAction = "Clear Download Cache";

        /// <summary>轮换行在这个平台上什么都不改时，Now 里写的。</summary>
        public const string NotAvailable = "not available on this platform";

        sealed class DialogRequest
        {
            public string Title;
            public string Details;
            public string[] Buttons;
            public int FallbackIndex;

            /// <summary>面板上点出来的（ShowPanelDialogAsync）：开发者模式关着时照样显示。</summary>
            public bool FromPanel;

            public bool Done;
            public CancellationTokenRegistration Registration;
            public readonly UniTaskCompletionSource<int> Completion = new UniTaskCompletionSource<int>();
        }

        /// <summary>登记的一个按钮（测试和文档核对用）。</summary>
        public readonly struct ActionInfo
        {
            public readonly string Group;
            public readonly string Label;
            public readonly string Description;
            public readonly bool IsSetting;

            public ActionInfo(string group, string label, string description, bool isSetting)
            {
                Group = group;
                Label = label;
                Description = description;
                IsSetting = isSetting;
            }
        }

        public static DevOverlay Instance { get; private set; }

        readonly CornerTapDetector _tapDetector = new CornerTapDetector();
        readonly List<DialogRequest> _pending = new List<DialogRequest>();
        readonly List<Button> _dialogButtons = new List<Button>();
        readonly List<RectTransform> _safeRects = new List<RectTransform>();
        DialogRequest _current;
        Rect _appliedSafeArea;
        Vector2Int _appliedScreenSize;

        GameObject _badge;
        Text _status;
        static string _statusText;

        GameObject _dialog;
        Text _dialogTitle;
        Text _dialogDetails;
        ScrollRect _dialogScroll;
        RectTransform _dialogButtonRow;
        Button _copyButton;

        static string _clearCacheResult;

        // ---- 登记按钮 ----

        /// <summary>
        /// 在开发者面板的 group 组里加一个普通按钮：点了先关面板再执行 onClick。description 是按钮旁边的一行英文说明（必须给）。
        /// DevOverlay 创建之前也可以调用。按钮文字全局唯一：同名的只保留最后一次登记（换了组的打一条 [Dev] 警告）。游戏层不需要知道是谁登记的。
        /// 动作存在 Contracts 的 DevActionRegistry 里，这里只转发；可选模块直接往注册表登记，不需要引用这个程序集。
        /// </summary>
        public static void RegisterAction(DevGroup group, string label, string description, Action onClick) =>
            DevActionRegistry.RegisterAction(group, label, description,
                onClick ?? throw new ArgumentNullException(nameof(onClick)));

        /// <summary>
        /// 加一个轮换的设置（画质、音量、模拟刘海这类）：点了调 next，**面板不关**，那一行写着 "Now: " + current() 的值
        /// （点完马上重画一次，下一帧再画一次：有的值帧末才生效）。在这个平台上不起作用的也登记（平台统一策略），
        /// next 什么都不改、current 返回 NotAvailable。其余同 RegisterAction。
        /// </summary>
        public static void RegisterSetting(DevGroup group, string label, string description, Func<string> current, Action next)
        {
            Action click = next ?? throw new ArgumentNullException(nameof(next));
            Func<string> value = current ?? throw new ArgumentNullException(nameof(current));
            DevActionRegistry.RegisterSetting(group, label, description, value, click);
        }

        /// <summary>去掉一个按钮（测试临时加的、热更代码不再要的）。这一组没有按钮了，左边就不显示这一组。返回原来有没有。</summary>
        public static bool UnregisterAction(string label) => DevActionRegistry.UnregisterAction(label);

        public static IReadOnlyList<string> ActionLabels
        {
            get
            {
                var actions = DevActionRegistry.Actions;
                var labels = new List<string>(actions.Count);
                foreach (var action in actions) labels.Add(action.Label);
                return labels;
            }
        }

        /// <summary>登记的所有按钮（分组、文字、说明、是不是轮换行），按登记的先后。</summary>
        public static IReadOnlyList<ActionInfo> RegisteredActions
        {
            get
            {
                var actions = DevActionRegistry.Actions;
                var infos = new List<ActionInfo>(actions.Count);
                foreach (var action in actions)
                    infos.Add(new ActionInfo(action.Group.Name, action.Label, action.Description, action.IsSetting));
                return infos;
            }
        }

        /// <summary>轮换行现在的值（和面板上 Now 后面的一样）；不是轮换行时返回 null。</summary>
        public static string CurrentValueOf(string label)
        {
            var action = Find(label) ?? throw new ArgumentException($"No developer action '{label}'.", nameof(label));
            return action.IsSetting ? SafeCurrent(action) : null;
        }

        static DevAction Find(string label) => DevActionRegistry.Find(label);

        static string SafeCurrent(DevAction action)
        {
            try
            {
                return action.Current() ?? "";
            }
            catch (Exception e)
            {
                Debug.LogError($"[Dev] The current value of '{action.Label}' threw: {e}");
                return "(error)";
            }
        }

        /// <summary>点一个按钮：普通按钮先关面板再执行；轮换行不关面板、重画 Now。处理函数抛异常时在这里接住、打 [Dev] 错误，面板照常。</summary>
        void Invoke(DevAction action)
        {
            if (!action.IsSetting) ClosePanel();
            try
            {
                if (action.Dialog != null)
                {
                    InvokeDialogAsync(action).Forget();
                    return;
                }
                action.OnClick();
            }
            catch (Exception e)
            {
                Debug.LogError($"[Dev] Developer action '{action.Label}' threw: {e}");
            }
            if (action.IsSetting) OnSettingChanged();
        }

        /// <summary>模块自己的对话框动作：用 JunoFramework.Dev 安装的对话框；异常在这里接住、打 [Dev] 错误，面板照常。</summary>
        static async UniTaskVoid InvokeDialogAsync(DevAction action)
        {
            var dialog = DevActionRegistry.Dialog;
            if (dialog == null)
            {
                Debug.LogWarning($"[Dev] Developer action '{action.Label}' needs the dev dialog, but it is not installed.");
                return;
            }
            try
            {
                await action.Dialog(dialog);
            }
            catch (Exception e)
            {
                Debug.LogError($"[Dev] Developer action '{action.Label}' threw: {e}");
            }
        }

        /// <summary>
        /// 在 DEV 标记下面显示一行状态文字（例如 Run Smoke Tests 的进度），不挡操作；null 或空串隐藏。
        /// 开发者模式关着时也显示（只有开发工具会设置它，测试过程中会切换开发者模式）。DevOverlay 创建之前也可以调用。
        /// </summary>
        public static void SetStatus(string text)
        {
            _statusText = string.IsNullOrEmpty(text) ? null : text;
            if (Instance != null) Instance.RefreshStatus();
        }

        public static string StatusText => _statusText;

        /// <summary>创建开发者界面；已存在则直接返回。</summary>
        public static DevOverlay EnsureCreated()
        {
            if (Instance != null) return Instance;
            var go = new GameObject("DevOverlay");
            DontDestroyOnLoad(go);
            return go.AddComponent<DevOverlay>();
        }

        // ---- 对话框 ----

        /// <summary>
        /// 在开发者模式下显示对话框，返回被点击按钮的序号。多个请求排队，一次显示一个。
        /// 开发者模式关着、或 DevOverlay 不存在时不显示，直接返回 fallbackIndex；显示或排队期间开发者模式被关掉，
        /// 也返回 fallbackIndex。所以 fallbackIndex 应该是"普通模式下的处理方式"。ct 取消时关闭对话框并抛 OperationCanceledException。
        /// 给业务代码（经 DevHooks）和跑完才弹的结果（测量工具、冒烟测试的汇总）用；面板上点了马上弹的用 ShowPanelDialogAsync。
        /// </summary>
        public static UniTask<int> ShowDialogAsync(string title, string details, IReadOnlyList<string> buttons, int fallbackIndex, CancellationToken ct = default)
        {
            if (buttons == null || buttons.Count == 0) throw new ArgumentException("At least one button is required.", nameof(buttons));
            if (fallbackIndex < 0 || fallbackIndex >= buttons.Count) throw new ArgumentOutOfRangeException(nameof(fallbackIndex));
            if (ct.IsCancellationRequested) return UniTask.FromCanceled<int>(ct);
            if (!DevMode.Enabled || Instance == null) return UniTask.FromResult(fallbackIndex);
            return Instance.Enqueue(title, details, buttons, fallbackIndex, false, ct);
        }

        /// <summary>
        /// 面板上点了马上弹的对话框（看状态的、"不支持"的提示）：开发者模式关着时也显示，开着时关掉开发者模式也不收掉（人主动点的）。
        /// 和业务代码的对话框排同一个队。DevOverlay 不存在或被销毁时按最后一个按钮结束。其余同 ShowDialogAsync。
        /// </summary>
        public static UniTask<int> ShowPanelDialogAsync(string title, string details, IReadOnlyList<string> buttons, CancellationToken ct = default)
        {
            if (buttons == null || buttons.Count == 0) throw new ArgumentException("At least one button is required.", nameof(buttons));
            if (ct.IsCancellationRequested) return UniTask.FromCanceled<int>(ct);
            if (Instance == null) return UniTask.FromResult(buttons.Count - 1);
            return Instance.Enqueue(title, details, buttons, buttons.Count - 1, true, ct);
        }

        public static bool IsDialogShowing => Instance != null && Instance._current != null;

        /// <summary>面板或对话框正挡着画面。</summary>
        public static bool IsCoveringScreen => Instance != null && (Instance._current != null || Instance._panel.activeSelf);

        public bool IsBadgeVisible => _badge.activeSelf;
        public int PendingDialogCount => _pending.Count;
        public string CurrentDialogTitle => _current?.Title;
        public string CurrentDialogDetails => _current != null ? _dialogDetails.text : null;

        /// <summary>处理一次点击（屏幕坐标、秒）。Update 用真实输入调用它，测试可以直接喂数据。</summary>
        public void HandleTap(Vector2 screenPosition, float time)
        {
            if (_tapDetector.Tap(screenPosition, Screen.safeArea, time))
                TogglePanel();
        }

        // ---- 供测试和自动化使用：模拟点击，走的是和真实点击相同的回调 ----

        public void ClickDialogButton(int index)
        {
            if (_current == null) throw new InvalidOperationException("No dialog is showing.");
            if (index < 0 || index >= _current.Buttons.Length) throw new ArgumentOutOfRangeException(nameof(index));
            _dialogButtons[index].onClick.Invoke();
        }

        public void ClickBadge() => _badge.GetComponent<Button>().onClick.Invoke();

        /// <summary>模拟点击面板上的按钮，和真的点一样：普通按钮先关面板再执行，轮换行不关面板。不用先打开面板、切到那一组。</summary>
        public void ClickAction(string label) => Invoke(Find(label) ?? throw new ArgumentException($"No developer action '{label}'.", nameof(label)));

        // ---- 生命周期 ----

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            BuildUi();
            DevMode.Changed += OnDevModeChanged;
            RefreshBadge();
        }

        void OnDestroy()
        {
            if (Instance != this) return;
            Instance = null;
            DevMode.Changed -= OnDevModeChanged;

            // 还在等的对话框按普通模式处理（面板对话框按最后一个按钮），避免调用方永远等下去。界面正在销毁，不再碰 UI。
            var waiting = new List<DialogRequest>(_pending);
            if (_current != null) waiting.Insert(0, _current);
            _pending.Clear();
            _current = null;
            foreach (var r in waiting)
            {
                r.Done = true;
                r.Registration.Dispose();
                r.Completion.TrySetResult(r.FallbackIndex);
            }
        }

        void Update()
        {
            ApplySafeArea();
            if (_panel.activeSelf) UpdatePanel();
            if (GameInput.TryGetPointerDown(out var position, out _)) HandleTap(position, Time.unscaledTime);
            if (GameInput.KeyPressed(PanelKey)) TogglePanel();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Instance = null;
            DevActionRegistry.Reset();
            _statusText = null;
            _clearCacheResult = null;
            _selectedGroup = null;
            RegisterAction(DevGroups.Status, EventBusAction, "Event subscriptions and recent events.", ShowEventBus);
            RegisterAction(DevGroups.Status, GameTimeAction, "Time scale requests and frame rate (the client's time).", ShowGameTime);
            RegisterAction(DevGroups.Status, LogAction, $"Recent {DevLog.Capacity} log lines; filter by level and tag, copy.", () => ShowLogAsync().Forget());
            RegisterAction(DevGroups.Status, BuildInfoAction, "Build type, platform, versions, remote URL, bundles.", ShowBuildInfo);
            RegisterAction(DevGroups.Status, HotUpdateAction, "Hot-update guard, verified content, backup and this start's patch result.", ShowHotUpdate);
            RegisterSetting(DevGroups.TestsAndScenes, ClearCacheAction, "Delete downloaded bundles to test a first download.", ClearCacheState, ClearDownloadCache);
        }

        // ---- 面板自带的按钮 ----

        /// <summary>
        /// 日志页：新的在前。按钮：Level（全部 → 警告及以上 → 只看错误，循环）、Tag（全部 → 缓冲区里出现过的标签依次 → 全部）、Clear（清空缓冲区）、Close。
        /// 点筛选按钮后按新条件重新打开。面板对话框：开发者模式关着时也显示。
        /// </summary>
        static async UniTaskVoid ShowLogAsync()
        {
            var level = DevLog.Level.Info;
            string tag = null;
            while (true)
            {
                var entries = DevLog.Snapshot(level, tag);
                string title = $"Log: {entries.Count} of {DevLog.Count} (latest {DevLog.Capacity})" +
                               (level != DevLog.Level.Info ? $", {level}+" : "") + (tag != null ? $", [{tag}]" : "");
                string text = entries.Count == 0 ? "(no entries)" : DevLog.Format(entries);
                var buttons = new[] { $"Level: {(level == DevLog.Level.Info ? "All" : level + "+")}", $"Tag: {tag ?? "All"}", "Clear", "Close" };
                int choice = await ShowPanelDialogAsync(title, text, buttons);
                if (choice == 0)
                {
                    level = level == DevLog.Level.Error ? DevLog.Level.Info : level + 1;
                }
                else if (choice == 1)
                {
                    var tags = DevLog.Tags();
                    int index = tag == null ? -1 : tags.IndexOf(tag);
                    tag = index + 1 < tags.Count ? tags[index + 1] : null;
                }
                else if (choice == 2)
                {
                    DevLog.Clear();
                }
                else
                {
                    return;
                }
            }
        }

        static void ShowEventBus() => ShowAndLog(EventBusAction, EventBus.Global.Describe());

        /// <summary>GameTime 的状态：timeScale 和它的申请（谁、为什么）、帧率设置和实际值（第 5 项补充 3）。</summary>
        static void ShowGameTime() => ShowAndLog(GameTimeAction, GameTime.Describe());

        static void ShowBuildInfo() => ShowAndLog(BuildInfoAction, DescribeBuild());

        /// <summary>热更新的状态（热更新流程）：这次启动的 guard/补丁结果、guard 文件里的已验证/pending/备份、运行时目录缓存。</summary>
        static void ShowHotUpdate() => ShowAndLog(HotUpdateAction, HotUpdateStatus.Describe());

        /// <summary>面板对话框显示 text，同时打一条 [Dev] 日志。</summary>
        static void ShowAndLog(string title, string text)
        {
            Debug.Log($"[Dev] {title}: {text}");
            ShowPanelDialogAsync(title, text, DevHooks.CloseButtons).Forget();
        }

        /// <summary>完整的包信息：开发包 / 正式包、开发者模式的默认值、平台和版本、远程 catalog 地址、资源包在包里和远程的各几个、全部下载的状态。</summary>
        public static string DescribeBuild()
        {
            string remote = Services.IsReady ? Services.Assets.RemoteCatalogUrl ?? "none" : "not initialized";
            var (inPackage, remoteBundles) = Services.IsReady ? Services.Assets.CountBundles() : (0, 0);
            var full = Services.IsReady ? Services.Scenes.FullDownload : null;
            var sb = new StringBuilder();
            sb.AppendLine($"Build: {(Debug.isDebugBuild ? "Development" : "Release")}");
            sb.AppendLine($"Developer mode: {(DevMode.Enabled ? "ON" : "OFF")} (default {(DevMode.DefaultEnabled ? "ON" : "OFF")})");
            sb.AppendLine($"Platform: {Application.platform}; Unity {Application.unityVersion}; App {Application.version} ({Application.identifier})");
            sb.AppendLine($"Remote catalog: {remote}");
            sb.AppendLine($"Bundles: {inPackage} in package, {remoteBundles} remote");
            sb.Append(full != null ? $"Full download: {full.State}, {RemoteContent.FormatSize(full.RemainingBytes)} left" : "Full download: -");
            return sb.ToString();
        }

        static string ClearCacheState()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return NotAvailable; // WebGL 的缓存在浏览器里，由浏览器管理
#else
            return _clearCacheResult ?? "(not run yet)";
#endif
        }

        /// <summary>
        /// 清空已下载的 bundle 缓存（测"首次下载"用）。正在使用的 bundle 清不了，会跳过（当前场景的资源一般都在用），
        /// 结果写在这一行的 Now 里。**要在空闲时用**：正在加载中的 bundle 检测不到，清掉会让那次加载失败；场景切换中（SceneLoader.IsLoading）直接拒绝。
        /// </summary>
        static void ClearDownloadCache()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            Debug.Log($"[Dev] Clear download cache: {NotAvailable} (the browser manages its cache).");
#else
            string result;
            if (!Services.IsReady)
            {
                result = "not initialized";
            }
            else if (Services.Scenes.IsLoading)
            {
                // 正在加载中的 bundle 不算"已加载"，清掉会让那次加载读到被删的文件（手机上实测："Unable to open archive file"）。
                // 场景切换（下载 / 预加载）时不清；其他代码自己发起的加载检测不到，所以这个按钮要在空闲时用。
                result = "busy (loading)";
            }
            else
            {
                _clearCacheResult = "clearing...";
                ClearDownloadCacheAsync().Forget();
                return;
            }
            _clearCacheResult = result;
            Debug.Log($"[Dev] Clear download cache: {result}");
#endif
        }

        /// <summary>显式清缓存是异步结果；active/pending 跳过，上一版/基线一起删。</summary>
        static async UniTaskVoid ClearDownloadCacheAsync()
        {
            try
            {
                var result = await Services.Assets.ClearDownloadCacheAsync();
                string text = !result.Performed ? "not available"
                    : result.InUse > 0 ? $"cleared {result.Cleared}, {result.InUse} in use"
                    : result.Cleared > 0 ? $"cleared {result.Cleared}"
                    : "nothing cached";
                if (result.Failed > 0) text += $", {result.Failed} failed";
                _clearCacheResult = text;
                Debug.Log($"[Dev] Clear download cache: {text}");
            }
            catch (Exception e)
            {
                _clearCacheResult = "failed: " + e.Message;
                Debug.LogError($"[Dev] Clear download cache failed: {e}");
            }
        }

        // ---- 对话框队列 ----

        UniTask<int> Enqueue(string title, string details, IReadOnlyList<string> buttons, int fallbackIndex, bool fromPanel, CancellationToken ct)
        {
            var names = new string[buttons.Count];
            for (int i = 0; i < names.Length; i++) names[i] = buttons[i];

            var request = new DialogRequest
            {
                Title = title ?? "",
                Details = details ?? "",
                Buttons = names,
                FallbackIndex = fallbackIndex,
                FromPanel = fromPanel,
            };
            if (ct.CanBeCanceled)
                request.Registration = ct.Register(() => Cancel(request, ct));

            _pending.Add(request);
            ShowNext();
            return request.Completion.Task;
        }

        void Resolve(DialogRequest request, int index)
        {
            if (Detach(request, true))
                request.Completion.TrySetResult(index);
        }

        void Cancel(DialogRequest request, CancellationToken ct)
        {
            // 在取消回调里，不 Dispose 自己的注册。
            if (Detach(request, false))
                request.Completion.TrySetCanceled(ct);
        }

        // 先更新界面状态、再完成 Task：等待方恢复执行时看到的已经是新状态。
        bool Detach(DialogRequest request, bool disposeRegistration)
        {
            if (request.Done) return false;
            request.Done = true;
            if (disposeRegistration) request.Registration.Dispose();

            _pending.Remove(request);
            if (_current == request)
            {
                _current = null;
                _dialog.SetActive(false);
                ShowNext();
            }
            return true;
        }

        void ShowNext()
        {
            while (_current == null && _pending.Count > 0)
            {
                var next = _pending[0];
                if (!DevMode.Enabled && !next.FromPanel)
                {
                    Resolve(next, next.FallbackIndex);
                    continue;
                }
                _pending.RemoveAt(0);
                _current = next;
                Present(next);
            }
        }

        void Present(DialogRequest request)
        {
            _dialogTitle.text = request.Title;
            _dialogDetails.text = Truncate(request.Details);
            DevUi.GetLabel(_copyButton).text = "Copy";

            for (int i = 0; i < request.Buttons.Length; i++)
            {
                if (i == _dialogButtons.Count)
                    _dialogButtons.Add(DevUi.CreateButton($"Button{i}", _dialogButtonRow, "", 24, null));

                var button = _dialogButtons[i];
                int index = i;
                button.onClick.RemoveAllListeners();
                button.onClick.AddListener(() => Resolve(request, index));
                DevUi.GetLabel(button).text = request.Buttons[i];
                button.gameObject.SetActive(true);
            }
            for (int i = request.Buttons.Length; i < _dialogButtons.Count; i++)
                _dialogButtons[i].gameObject.SetActive(false);

            _dialogScroll.velocity = Vector2.zero;
            _dialogScroll.content.anchoredPosition = Vector2.zero; // 滚回顶部
            _dialog.SetActive(true);
        }

        void CopyCurrentDialog()
        {
            if (_current == null) return;
            GUIUtility.systemCopyBuffer = $"{_current.Title}\n\n{_current.Details}";
            DevUi.GetLabel(_copyButton).text = "Copied";
        }

        static string Truncate(string details)
        {
            // 旧版 Text 顶点数有上限，太长的文字会显示不出来；完整内容在日志里，Copy 也复制完整内容。
            if (details.Length <= MaxDetailsLength) return details;
            return details.Substring(0, MaxDetailsLength)
                + $"\n\n... ({details.Length - MaxDetailsLength} more characters, see the log or use Copy)";
        }

        // ---- 状态刷新 ----

        void OnDevModeChanged(bool on)
        {
            RefreshBadge();
            _devToggle.SetIsOnWithoutNotify(on);
            if (on) return;

            // 关掉开发者模式 = 回到普通模式：正在显示和排队的业务对话框都按 fallback 处理；面板对话框留着。
            if (_current != null && !_current.FromPanel) Resolve(_current, _current.FallbackIndex);
            foreach (var request in _pending.FindAll(r => !r.FromPanel))
                Resolve(request, request.FallbackIndex);
            ShowNext();
        }

        void RefreshBadge() => _badge.SetActive(DevMode.Enabled);

        void RefreshStatus()
        {
            _status.text = _statusText ?? "";
            _status.gameObject.SetActive(_statusText != null);
        }

        void ApplySafeArea()
        {
            var safe = Screen.safeArea;
            var screen = new Vector2Int(Screen.width, Screen.height);
            if (safe == _appliedSafeArea && screen == _appliedScreenSize) return;
            _appliedSafeArea = safe;
            _appliedScreenSize = screen;
            if (screen.x <= 0 || screen.y <= 0) return;

            var min = new Vector2(safe.xMin / screen.x, safe.yMin / screen.y);
            var max = new Vector2(safe.xMax / screen.x, safe.yMax / screen.y);
            foreach (var rt in _safeRects)
            {
                rt.anchorMin = min;
                rt.anchorMax = max;
            }
        }

        // ---- 搭建界面 ----

        void BuildUi()
        {
            gameObject.layer = 5;
            var canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280, 720);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            // 顺序即层级：后建的在上面。性能显示最先建，排在 DEV 标记、面板、对话框下面。
            PerfHud.Create(CreateSafeRect(transform));
            BuildBadge();
            BuildPanel();
            BuildDialog();
            ApplySafeArea();
        }

        RectTransform CreateSafeRect(Transform parent)
        {
            var rt = DevUi.Stretch(DevUi.CreateRect("SafeArea", parent));
            _safeRects.Add(rt);
            return rt;
        }

        void BuildBadge()
        {
            var layer = CreateSafeRect(transform);
            var button = DevUi.CreateButton("DevBadge", layer, "DEV", 22, OpenPanel);
            var accent = DevUi.AccentColor;
            ((Image)button.targetGraphic).color = new Color(accent.r, accent.g, accent.b, 0.8f);
            DevUi.GetLabel(button).color = Color.black;
            DevUi.Place((RectTransform)button.transform, Vector2.one, Vector2.one, new Vector2(-100, -54), new Vector2(-12, -12));
            _badge = button.gameObject;

            _status = DevUi.CreateText("Status", layer, "", 18, TextAnchor.UpperRight);
            _status.color = DevUi.AccentColor;
            _status.raycastTarget = false;
            DevUi.Place(_status.rectTransform, Vector2.one, Vector2.one, new Vector2(-640, -110), new Vector2(-12, -60));
            RefreshStatus();
        }

        void BuildDialog()
        {
            var dim = DevUi.CreateImage("DevDialog", transform, DevUi.DimColor);
            DevUi.Stretch(dim.rectTransform);
            _dialog = dim.gameObject;

            var box = DevUi.CreateImage("Box", CreateSafeRect(dim.transform), DevUi.PanelColor).rectTransform;
            DevUi.Place(box, new Vector2(0.04f, 0.05f), new Vector2(0.96f, 0.95f), Vector2.zero, Vector2.zero);

            _dialogTitle = DevUi.CreateText("Title", box, "", 28, TextAnchor.MiddleLeft);
            _dialogTitle.fontStyle = FontStyle.Bold;
            _dialogTitle.color = DevUi.AccentColor;
            // 标题常带 key 或场景名，竖屏下一行放不下：自动缩小字号，保证整句显示。
            _dialogTitle.resizeTextForBestFit = true;
            _dialogTitle.resizeTextMinSize = 14;
            _dialogTitle.resizeTextMaxSize = 28;
            DevUi.Place(_dialogTitle.rectTransform, new Vector2(0, 1), Vector2.one, new Vector2(24, -68), new Vector2(-164, -16));

            _copyButton = DevUi.CreateButton("Copy", box, "Copy", 20, CopyCurrentDialog);
            DevUi.Place((RectTransform)_copyButton.transform, Vector2.one, Vector2.one, new Vector2(-144, -62), new Vector2(-24, -20));
#if UNITY_WEBGL && !UNITY_EDITOR
            _copyButton.gameObject.SetActive(false); // 浏览器剪贴板要写 jslib，暂不支持
#endif

            // 可滚动的详情区。
            var area = DevUi.CreateImage("Details", box, DevUi.AreaColor);
            DevUi.Place(area.rectTransform, Vector2.zero, Vector2.one, new Vector2(24, 100), new Vector2(-24, -80));
            area.gameObject.AddComponent<RectMask2D>();

            _dialogDetails = DevUi.CreateText("Text", area.transform, "", 20, TextAnchor.UpperLeft);
            _dialogDetails.verticalOverflow = VerticalWrapMode.Overflow;
            var content = _dialogDetails.rectTransform;
            content.pivot = new Vector2(0.5f, 1f);
            DevUi.Place(content, new Vector2(0, 1), Vector2.one, new Vector2(12, 0), new Vector2(-12, 0));
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            _dialogScroll = area.gameObject.AddComponent<ScrollRect>();
            _dialogScroll.viewport = area.rectTransform;
            _dialogScroll.content = content;
            _dialogScroll.horizontal = false;
            _dialogScroll.movementType = ScrollRect.MovementType.Clamped;
            _dialogScroll.scrollSensitivity = 30f;

            _dialogButtonRow = DevUi.CreateRect("Buttons", box);
            DevUi.Place(_dialogButtonRow, Vector2.zero, new Vector2(1, 0), new Vector2(24, 20), new Vector2(-24, 84));
            var row = _dialogButtonRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 16;
            row.childControlWidth = true;
            row.childControlHeight = true;
            row.childForceExpandWidth = true;
            row.childForceExpandHeight = true;

            _dialog.SetActive(false);
        }
    }
}
