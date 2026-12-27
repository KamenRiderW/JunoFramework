using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Native;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.EnhancedTouch;
using EnhancedTouch = UnityEngine.InputSystem.EnhancedTouch.Touch;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace JunoFramework.Game.Input
{
    /// <summary>触屏控件显示不显示。以后放进设置界面，现在只有开发者面板能改。</summary>
    public enum TouchControlsMode
    {
        /// <summary>只在触屏设备上显示（手机、平板、手机浏览器）。</summary>
        Auto,
        On,
        Off,
    }

    /// <summary>
    /// 输入的统一入口：玩法动作、返回键、指针都从这里读，Loading、弹窗、暂停时统一挡住玩法输入。
    /// **业务代码、开发者功能、测试都不直接读 UnityEngine.Input 和 Input System 的设备（Keyboard.current 这些），只用这里**
    /// （代码规矩第 11 条；测试里模拟设备输入的除外）。两部分：
    /// - **玩法动作**：按键绑定在输入动作资源里（GameInputConfig，key Input/GameInput，Common 分组，能热更），第一次进场景前由 SceneLoader 加载。
    ///   常用的有现成的属性（Move、Look、JumpPressed……），其余按名字取（WasPressed / IsHeld / WasReleased / ReadFloat / ReadVector2）。
    ///   名字写成常量、放进标了 [InputActionNames] 的类（出包前查都在资源里）；资源里没有的名字打一次 [Input] 错误、读到 0。
    ///   鼠标触发的按键（比如左键攻击）按在界面上时不算。资源还没加载时全部读到 0。对外只给普通的值，不给 Input System 的类型。
    /// - **框架用的**（返回键、指针按下、开发者功能的按键）：用代码建的动作读，不依赖资源（启动早期也能用），不受"挡住"影响。
    ///   不用 Keyboard.current / Mouse.current 的 wasPressedThisFrame：安卓上有好几个"键盘"设备，current 不一定是按的那个；
    ///   手机上按下和松开常在同一帧里，按"这一帧和上一帧比"会漏掉（动作逐个事件处理，不漏）。
    ///   **安卓的返回键从原生拿**（NativeBackKey，框架自己的安卓库）：Unity 2022.3 的安卓播放器不一定把返回键送进新输入系统（测试机上收不到，
    ///   有的手机上会以键盘 Esc 的身份进来），Active Input Handling 只用新的。所以安卓包上 Esc 不算返回键，返回键只认原生转发层；
    ///  转发层只在编译开关 JUNOFRAMEWORK_ANDROID_BACK_KEY 开着时编进包，**默认关**：安卓包上游戏收不到返回键。
    /// **挡住玩法输入**：Block(原因, 生命周期) 按"谁、为什么、到什么时候"申请，和 GameTime.Pause 一样必须绑定生命周期。Loading 显示时、
    /// 打开挡住玩法的界面时（UiPanel.BlocksGameplayInput）、玩法暂停和结算时、切到后台时、开发者面板挡着时自动挡住。挡住时玩法动作关掉
    /// （按着的键松开，放开以后要重新按），触屏控件隐藏；配置里的"不受挡的动作"（暂停键）照常。开发者面板 "Input" 显示 Describe()。
    /// **正在打字**（输入框有焦点，IsTyping）时也算挡住，而且更严：不受挡的动作也关掉，返回键、KeyPressed 都不算（Esc 只结束编辑）。
    /// **单指触控**：输入配置关了多指、或者有 RequireSingleTouch 的申请时，第一根手指按着期间后来按下的手指整段丢掉（SingleTouchFilter）。
    /// 在第一个场景加载之前就生效（BeforeSceneLoad），常驻物体 [GameInput] 上是运行器。仅限主线程。
    /// </summary>
    public static class GameInput
    {
        /// <summary>拿不到屏幕 DPI 时按这个换算触屏拖动的距离。</summary>
        const float FallbackDpi = 160f;

        sealed class Request : IDisposable
        {
            public readonly string Reason;
            public readonly float Since;
            public readonly List<Request> Owner; // Blocks 或 SingleTouchRequests
            public CancellationTokenRegistration Registration;
            public volatile bool Released; // 别的线程上撤销时写，主线程每帧开头清掉（ApplyBlocked）

            public Request(string reason, List<Request> owner)
            {
                Reason = reason;
                Since = Time.realtimeSinceStartup;
                Owner = owner;
            }

            public void Dispose() => Release(this);
        }

        static readonly List<Request> Blocks = new List<Request>();
        static readonly List<Request> SingleTouchRequests = new List<Request>();
        static readonly Dictionary<string, InputAction> Actions = new Dictionary<string, InputAction>(StringComparer.Ordinal);
        static readonly HashSet<InputAction> Unblocked = new HashSet<InputAction>();
        static readonly HashSet<string> ReportedNames = new HashSet<string>(StringComparer.Ordinal);
        static readonly Predicate<Request> IsReleased = r => r.Released;

        /// <summary>按键动作最近一次是谁按下的（动作的回调里记）。同一次输入更新里按下又松开时 activeControl 已经清掉了，只能靠这份记录。</summary>
        struct PressSource
        {
            public InputDevice Device;
            public Vector2 Position; // 指针触发时按下的位置（屏幕坐标）
        }

        static readonly Dictionary<InputAction, PressSource> PressSources = new Dictionary<InputAction, PressSource>();
        static readonly Action<InputAction.CallbackContext> OnActionTriggeredHandler = OnActionTriggered;

        static GameInputConfig _config;
        static InputActionAsset _asset; // 配置里那份资源的副本：开关动作只动副本，不碰资源文件
        static InputActionMap _map;
        static AssetScope _scope;
        static bool _loading;
        static int _mainThread;
        static bool _blockedApplied, _typingApplied;
        static Request _backgroundBlock;
        static int _frame = -1;
        static int _nativeBackFrame = -1; // 原生的返回键在哪一帧按的（Tick 时取）
        static Vector2 _move, _look, _touchLookPending, _touchLookFrame;
        static InputDevice _lastDevice;
        static bool _initialized;

        // 正在打字（每帧开头看选中的是不是有焦点的输入框）
        const int NoFrame = -100;
        static bool _typing;
        static int _typingFrame = NoFrame; // 最近一次看到在打字是哪一帧
        static GameObject _selected;
        static TMP_InputField _selectedTmpField;
        static UnityEngine.UI.InputField _selectedField;

        // "这个位置在不在界面上"：自己按位置做一次界面的射线检测（不等 EventSystem 这一帧处理过），同一帧、同一位置只做一次
        static readonly List<RaycastResult> RaycastHits = new List<RaycastResult>();
        static PointerEventData _raycastData;
        static EventSystem _raycastOwner;
        static int _overUiFrame = -1;
        static Vector2 _overUiPosition;
        static bool _overUiResult;

        // 框架用的动作（Initialize 里建、一直开着，不受挡）
        static InputAction _escapeAction;
        static InputAction _mouseAction;
        static readonly Dictionary<Key, InputAction> KeyActions = new Dictionary<Key, InputAction>();
        static Vector2 _mouseDownPosition;

        // ---- 配置 ----

        /// <summary>玩法动作能用了（配置加载好了）。之前玩法动作全部读到 0。</summary>
        public static bool IsReady => _map != null;

        /// <summary>现在用的配置（没加载时为 null）。</summary>
        public static GameInputConfig Config => _config;

        /// <summary>
        /// 换成这份配置（EnsureConfigAsync 加载好以后调）。null = 不用配置（玩法动作全部读到 0）。
        /// 配置里找不到玩法那一组时打 [Input] 错误、当作没有配置。
        /// </summary>
        internal static void Configure(GameInputConfig config)
        {
            DisposeActions();
            _config = config;
            if (config == null) return;
            if (config.Actions == null)
            {
                GameLog.Error($"[Input] Game input config '{config.name}' has no input action asset; gameplay actions read as zero.");
                return;
            }
            _asset = UnityEngine.Object.Instantiate(config.Actions);
            _asset.name = config.Actions.name;
            _map = _asset.FindActionMap(config.GameplayMap);
            if (_map == null)
            {
                GameLog.Error($"[Input] Input actions '{config.Actions.name}' have no action map '{config.GameplayMap}'; gameplay actions read as zero.");
                DisposeActions();
                _config = config;
                return;
            }
            foreach (var action in _map.actions) Actions[action.name] = action;
            foreach (string name in config.UnblockedActions ?? Array.Empty<string>())
            {
                if (Actions.TryGetValue(name, out var action)) Unblocked.Add(action);
                else GameLog.Error($"[Input] Unblocked action '{name}' is not in action map '{config.GameplayMap}' of '{config.Actions.name}'.");
            }
            _map.actionTriggered += OnActionTriggeredHandler;
            _blockedApplied = IsBlocked;
            _typingApplied = _typing;
            foreach (var action in _map.actions)
                if (ShouldEnable(action, _blockedApplied, _typingApplied)) action.Enable();
            _frame = -1;
            GameLog.Info($"[Input] Gameplay actions ready: {string.Join(", ", Actions.Keys)} ({config.name}).");
        }

        /// <summary>第一次进场景前加载配置（SceneLoader 调；Common 随第一个场景下载好了）、常驻。已经有了什么都不做；失败打 [Input] 错误，下次切场景再试。</summary>
        internal static async UniTask EnsureConfigAsync(IAssetManager assets, string key)
        {
            if (_config != null || _loading || assets == null) return;
            _loading = true;
            try
            {
                _scope ??= assets.CreateScope("Input");
                var config = await _scope.LoadAsync<GameInputConfig>(key, _scope.Token);
                if (config != null && _config == null) Configure(config);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                GameLog.Error($"[Input] Loading the game input config '{key}' failed; gameplay actions read as zero until the next scene switch: {e.Message}");
            }
            finally
            {
                _loading = false;
            }
        }

        // ---- 玩法动作 ----

        /// <summary>移动：x 左右、y 前后，长度不超过 1。挡住时为 0。</summary>
        public static Vector2 Move
        {
            get
            {
                EnsureFrame();
                return _move;
            }
        }

        /// <summary>
        /// 转镜头：这一帧往右（x）、往上（y）转多少度。鼠标移动、手柄右摇杆、触屏拖动（触屏控件里摇杆、按钮以外的地方）按配置里的灵敏度换算好了，
        /// 直接加到角度上（不用再乘 deltaTime）。挡住时为 0。
        /// </summary>
        public static Vector2 Look
        {
            get
            {
                EnsureFrame();
                return _look;
            }
        }

        public static bool JumpPressed => WasPressed(GameInputActions.Jump);
        public static bool JumpHeld => IsHeld(GameInputActions.Jump);
        public static bool AttackPressed => WasPressed(GameInputActions.Attack);
        public static bool InteractPressed => WasPressed(GameInputActions.Interact);

        /// <summary>暂停键这一帧按下了（不受挡；返回键是 BackPressed）。</summary>
        public static bool PausePressed => WasPressed(GameInputActions.Pause);

        /// <summary>配置里有没有这个动作。</summary>
        public static bool HasAction(string action) => action != null && Actions.ContainsKey(action);

        /// <summary>这一帧按下了（挡住时、鼠标按在界面上时为 false）。</summary>
        public static bool WasPressed(string action)
        {
            var a = Find(action);
            return a != null && a.enabled && a.WasPressedThisFrame() && !FromPointerOverUi(a);
        }

        /// <summary>按着（挡住时为 false）。</summary>
        public static bool IsHeld(string action)
        {
            var a = Find(action);
            return a != null && a.enabled && a.IsPressed();
        }

        /// <summary>这一帧松开了（挡住时为 false）。</summary>
        public static bool WasReleased(string action)
        {
            var a = Find(action);
            return a != null && a.enabled && a.WasReleasedThisFrame();
        }

        /// <summary>一维的值（扳机、单轴）。挡住时为 0；动作不是一维的打一次 [Input] 错误、返回 0。</summary>
        public static float ReadFloat(string action)
        {
            var a = Find(action);
            if (a == null || !a.enabled) return 0f;
            try
            {
                return a.ReadValue<float>();
            }
            catch (InvalidOperationException e)
            {
                ReportOnce(action, $"[Input] Action '{action}' is not a float action: {e.Message}");
                return 0f;
            }
        }

        /// <summary>二维的值。挡住时为 0；动作不是二维的打一次 [Input] 错误、返回 0。</summary>
        public static Vector2 ReadVector2(string action)
        {
            var a = Find(action);
            if (a == null || !a.enabled) return Vector2.zero;
            try
            {
                return a.ReadValue<Vector2>();
            }
            catch (InvalidOperationException e)
            {
                ReportOnce(action, $"[Input] Action '{action}' is not a Vector2 action: {e.Message}");
                return Vector2.zero;
            }
        }

        /// <summary>最近用过的玩法输入设备的名字（开发者面板、测试看），没有时为 null。</summary>
        public static string LastDeviceName => _lastDevice != null ? _lastDevice.displayName : null;

        // ---- 挡住玩法输入 ----

        /// <summary>玩法输入被挡住了（有申请，或者开发者面板正挡着画面，或者正在打字）。</summary>
        public static bool IsBlocked => Blocks.Count > 0 || DevHooks.IsCoveringScreen || _typing;

        /// <summary>
        /// 被申请或开发者面板挡住了（不算正在打字）。常驻的 EventSystem 按它开关界面的键盘、手柄导航和确认：玩法在跑时不收，
        /// 开着窗口、Loading 这些挡住玩法的时候才收（PersistentEventSystem）。打字不算：不然一点进 HUD 上的输入框就会清掉选中、结束打字。
        /// </summary>
        internal static bool IsBlockedExceptTyping => Blocks.Count > 0 || DevHooks.IsCoveringScreen;

        /// <summary>现在的申请数（不算开发者面板、打字）。</summary>
        public static int BlockCount => Blocks.Count;

        /// <summary>
        /// 正在打字：EventSystem 选中的是有焦点的输入框（TMP_InputField 或 UGUI 的 InputField，每帧开头看一次）。这时玩法动作全部关掉
        /// （包括不受挡的暂停键），返回键（BackPressed）和 KeyPressed 都不算：Esc 只结束编辑，打字不会触发暂停、开发者面板这些按键。
        /// 焦点刚结束的下一帧返回键、KeyPressed 也还不算（Input System 和输入框收到同一下 Esc 不一定在同一帧）。
        /// </summary>
        public static bool IsTyping => _typing;

        /// <summary>
        /// 申请挡住玩法输入。lifetime 必须能取消（绑定生命周期），结束时自动撤销；已经结束的 lifetime 不生效。返回的凭证 Dispose 即撤销（重复 Dispose 没影响）。
        /// reason 显示在开发者面板上，写清楚是谁、为什么。挡住的那一刻按着的键都松开。
        /// </summary>
        public static IDisposable Block(string reason, CancellationToken lifetime)
        {
            if (!lifetime.CanBeCanceled)
                throw new ArgumentException("GameInput.Block must be bound to a lifetime (destroyCancellationToken, AssetScope.Token, ...).", nameof(lifetime));
            var request = new Request(string.IsNullOrEmpty(reason) ? "(no reason)" : reason, Blocks);
            if (lifetime.IsCancellationRequested)
            {
                request.Released = true;
                return request;
            }
            Blocks.Add(request);
            request.Registration = lifetime.Register(() => Release(request));
            ApplyBlocked();
            return request;
        }

        // ---- 单指触控----

        /// <summary>
        /// 现在是单指触控：第一根手指按着时，后来按下的手指从按下到抬起整段丢掉（SingleTouchFilter），界面、触屏控件、玩法都只看到一根。
        /// 输入配置关了多指（GameInputConfig.MultiTouch），或者有 RequireSingleTouch 的申请时是单指；配置加载之前、没有申请时是多指。
        /// 开发包里开发者面板能临时强制开、关（DevSetSingleTouch）。
        /// </summary>
        public static bool IsSingleTouch
        {
            get
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (_devSingleTouch.HasValue) return _devSingleTouch.Value;
#endif
                if (_config != null && !_config.MultiTouch) return true;
                foreach (var request in SingleTouchRequests)
                    if (!request.Released) return true;
                return false;
            }
        }

        /// <summary>
        /// 临时要求单指触控（比如菜单单指、玩法多指）：lifetime 必须能取消（绑定生命周期），结束时自动撤销；返回的凭证 Dispose 即撤销。
        /// reason 显示在开发者面板上。切到单指的那一刻已经按着的手指不受影响。
        /// </summary>
        public static IDisposable RequireSingleTouch(string reason, CancellationToken lifetime)
        {
            if (!lifetime.CanBeCanceled)
                throw new ArgumentException("GameInput.RequireSingleTouch must be bound to a lifetime (destroyCancellationToken, AssetScope.Token, ...).", nameof(lifetime));
            var request = new Request(string.IsNullOrEmpty(reason) ? "(no reason)" : reason, SingleTouchRequests);
            if (lifetime.IsCancellationRequested)
            {
                request.Released = true;
                return request;
            }
            SingleTouchRequests.Add(request);
            request.Registration = lifetime.Register(() => Release(request));
            return request;
        }

        /// <summary>到现在为止单指触控丢掉了几根手指（开发者面板、测试看）。</summary>
        public static int DroppedTouches => SingleTouchFilter.DroppedTouches;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static bool? _devSingleTouch;

        /// <summary>开发者面板、测试用：强制单指（true）、强制多指（false）、按配置和申请（null）。不保存。</summary>
        public static bool? DevSingleTouch => _devSingleTouch;

        public static void DevSetSingleTouch(bool? single) => _devSingleTouch = single;
#endif

        /// <summary>切到后台 / 失去焦点时自动挡住（只在包里；Editor 经常失焦，不挡）。测试会临时关掉（DevSetBlockInBackground），免得窗口失焦打断测试。</summary>
        public static bool BlockInBackground => _blockInBackground;

        static bool _blockInBackground = true;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：临时关掉 / 打开"切到后台时挡住"（自动化跑的时候窗口常常不在前台）。测完改回原来的值。</summary>
        public static void DevSetBlockInBackground(bool block) => _blockInBackground = block;
#endif

        // ---- 触屏 ----

        /// <summary>触屏控件显示不显示（以后在设置界面里改；现在只有开发者面板）。</summary>
        public static TouchControlsMode TouchControlsMode { get; set; } = TouchControlsMode.Auto;

        /// <summary>这是不是触屏设备：原生手机、平板，手机浏览器里的 WebGL。电脑（带触屏的也算电脑）不是。</summary>
        public static bool IsTouchDevice => Application.isMobilePlatform;

        /// <summary>触屏控件该不该显示（不管挡没挡住；挡住时触屏控件自己隐藏）。</summary>
        public static bool WantsTouchControls =>
            TouchControlsMode == TouchControlsMode.On || (TouchControlsMode == TouchControlsMode.Auto && IsTouchDevice);

        /// <summary>触屏控件的转镜头区域拖动了多少像素（TouchLookArea 调；下一帧算进 Look）。挡住时丢掉。</summary>
        public static void AddTouchLook(Vector2 screenPixels)
        {
            if (!IsBlocked) _touchLookPending += screenPixels;
        }

        // ---- 框架用的（直接读设备，不受挡、不依赖资源）----

        /// <summary>
        /// 返回键这一帧按下了。不受挡（UiManager 自己判断 Loading、开发者面板）。
        /// - Editor、Windows、WebGL：键盘的 Esc（读新输入系统，模拟输入的测试走这条）。
        /// - 安卓包：只认原生转发层（NativeBackKey：返回键、返回手势、外接键盘的 Esc；原生的通知排进主线程，按下后一般下一帧算）。
        ///   Esc 不算：有的手机上 Unity 会把返回键当成 Esc 送进新输入系统，分不出来。转发层只在编译开关开着时有，默认关时安卓上没有返回键。
        /// 同一帧里两边都报也只算一次。正在打字时（和焦点刚结束的下一帧）不算：Esc 只结束编辑（IsTyping）。
        /// </summary>
        public static bool BackPressed =>
            !TypingRecently && (_nativeBackFrame == Time.frameCount || (_escapeAction != null && _escapeAction.WasPressedThisFrame()));

        /// <summary>
        /// 键盘上这个键这一帧按下了（任何一个键盘设备）。给框架和开发者功能用（比如开发者面板的 ` 键）；玩法用动作，不要用它。
        /// 每个键第一次问的时候才开始监听，那一帧总是 false；还没有键盘时不监听（控件名要从键盘上取），下次再问。正在打字时不算（IsTyping）。
        /// </summary>
        public static bool KeyPressed(Key key)
        {
            if (key == Key.None) return false;
            if (KeyActions.TryGetValue(key, out var action)) return action.WasPressedThisFrame() && !TypingRecently;
            var keyboard = Keyboard.current;
            if (keyboard == null) return false;
            action = new InputAction($"Key {key}", InputActionType.Button, "<Keyboard>/" + keyboard[key].name);
            action.Enable();
            KeyActions[key] = action;
            return false;
        }

        /// <summary>
        /// 这一帧有没有按下指针（触屏优先：有手指在屏幕上时不看鼠标，免得手机浏览器上一下算两下）。position 是屏幕坐标（左下角为原点），
        /// overUi = 按在界面上（按位置做一次界面的射线检测，和调用方、EventSystem 谁先跑无关）。几根手指同时按下时，先给不在界面上的那根；
        /// 都在界面上时给第一根（overUi 为 true）。给框架和开发者功能用（开发者的隐藏操作、打靶这类直接点场景的演示）。
        /// </summary>
        public static bool TryGetPointerDown(out Vector2 position, out bool overUi)
        {
            position = default;
            overUi = false;
            var touches = EnhancedTouch.activeTouches;
            if (touches.Count > 0)
            {
                bool found = false;
                for (int i = 0; i < touches.Count; i++)
                {
                    var touch = touches[i];
                    if (touch.phase != InputTouchPhase.Began) continue;
                    var at = touch.screenPosition;
                    bool over = IsOverUiAt(at);
                    if (!found || (overUi && !over))
                    {
                        position = at;
                        overUi = over;
                        found = true;
                    }
                    if (!over) break;
                }
                return found;
            }
            if (_mouseAction == null || !_mouseAction.WasPressedThisFrame()) return false;
            position = _mouseDownPosition;
            overUi = IsOverUiAt(position);
            return true;
        }

        // ---- 说明 ----

        /// <summary>开发者面板显示的说明：配置、挡住的原因、设备、各动作的值。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine(IsReady ? $"Gameplay actions: {_config.name} / {_asset.name} / {_map.name} ({Actions.Count} actions)" : $"Gameplay actions: not loaded{(_config != null ? $" (config '{_config.name}' unusable)" : "")}");
            sb.AppendLine($"Blocked: {(IsBlocked ? "yes" : "no")} ({Blocks.Count} request(s){(DevHooks.IsCoveringScreen ? " + developer panel" : "")}" +
                          $"{(_typing ? $" + typing in '{(_selected != null ? _selected.name : "?")}'" : "")})");
            float now = Time.realtimeSinceStartup;
            foreach (var r in Blocks) sb.AppendLine($"  - {r.Reason} ({now - r.Since:F1} s ago)");
            sb.AppendLine($"Last device: {LastDeviceName ?? "(none)"}; touch device: {IsTouchDevice}; touch controls: {TouchControlsMode} ({(WantsTouchControls ? "shown" : "hidden")} when not blocked)");
            sb.AppendLine($"Touch: {(IsSingleTouch ? "single" : "multi")} (config multi-touch {(_config == null ? "not loaded" : _config.MultiTouch ? "on" : "off")}, " +
                          $"{SingleTouchRequests.Count} request(s){DevSingleTouchText}); extra fingers ignored so far: {DroppedTouches} ({SingleTouchFilter.DroppingNow} down now)");
            foreach (var r in SingleTouchRequests) sb.AppendLine($"  - single touch: {r.Reason} ({now - r.Since:F1} s ago)");
            sb.AppendLine(NativeBackKey.IsUsed ? $"Back key: Android back from native code only ({NativeBackKey.Mode}; last from {(NativeBackKey.LastSource is { Length: > 0 } last ? last : "-")})"
                : NativeBackKey.IsCompiledOut ? $"Back key: none on Android ({NativeBackKey.CompileSymbol} off: the native back key handler is not in this build; Esc does not count)"
                : "Back key: Input System Esc");
            sb.AppendLine($"Move {Move:F2}, Look {Look:F2} deg");
            foreach (var pair in Actions)
            {
                var a = pair.Value;
                string value = a.enabled ? (a.type == InputActionType.Button ? (a.IsPressed() ? "held" : "-") : DescribeValue(a)) : "off";
                sb.AppendLine($"  {pair.Key}: {value}{(Unblocked.Contains(a) ? " (unblocked)" : "")}");
            }
            var devices = new List<string>();
            foreach (var device in InputSystem.devices) devices.Add(device.displayName + (device.enabled ? "" : " (disabled)"));
            sb.Append($"Devices: {string.Join(", ", devices)}");
            return sb.ToString();
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static string DevSingleTouchText => _devSingleTouch.HasValue ? $", developer override {(_devSingleTouch.Value ? "single" : "multi")}" : "";
#else
        const string DevSingleTouchText = "";
#endif

        static string DescribeValue(InputAction a)
        {
            try
            {
                return a.ReadValueAsObject()?.ToString() ?? "-";
            }
            catch (Exception)
            {
                return "?";
            }
        }

        // ---- 内部 ----

        static InputAction Find(string action)
        {
            if (_map == null || action == null) return null;
            if (Actions.TryGetValue(action, out var a)) return a;
            ReportOnce(action, $"[Input] Unknown gameplay action '{action}' (not in action map '{_map.name}' of '{_asset.name}'); it reads as zero.");
            return null;
        }

        static void ReportOnce(string name, string message)
        {
            if (ReportedNames.Add(name)) GameLog.Error(message);
        }

        /// <summary>
        /// 这一下按键是鼠标这类指针触发的、而且按下的位置在界面上（点界面上的按钮不算攻击）。只在 WasPressedThisFrame 为 true 时调：
        /// 那时最近的一条按下记录就是这一下。不用 activeControl：同一次输入更新里按下又松开时它已经是 null 了。
        /// </summary>
        static bool FromPointerOverUi(InputAction action) =>
            PressSources.TryGetValue(action, out var source) && source.Device is Pointer && IsOverUiAt(source.Position);

        /// <summary>
        /// 屏幕上这一点在不在界面上：按位置做一次界面的射线检测（所有 Raycaster，和 EventSystem 判断"指针在不在界面上"用的同一套），
        /// 不依赖 EventSystem 这一帧处理过没有（新的触摸、同一帧里移过去再按的指针，EventSystem 要等它自己的 Update 才知道）。
        /// 同一帧里同一个位置只做一次。
        /// </summary>
        static bool IsOverUiAt(Vector2 screenPosition)
        {
            int frame = Time.frameCount;
            if (_overUiFrame == frame && _overUiPosition == screenPosition) return _overUiResult;
            bool over = false;
            var eventSystem = EventSystem.current;
            if (eventSystem != null)
            {
                if (_raycastData == null || _raycastOwner != eventSystem)
                {
                    _raycastData = new PointerEventData(eventSystem);
                    _raycastOwner = eventSystem;
                }
                _raycastData.position = screenPosition;
                RaycastHits.Clear();
                eventSystem.RaycastAll(_raycastData, RaycastHits);
                over = RaycastHits.Count > 0;
                RaycastHits.Clear();
            }
            _overUiFrame = frame;
            _overUiPosition = screenPosition;
            _overUiResult = over;
            return over;
        }

        /// <summary>玩法动作的回调（按下、改变；Input System 处理事件时调）：记下最近用的设备；按键动作还记下是谁、在哪按下的。</summary>
        static void OnActionTriggered(InputAction.CallbackContext context)
        {
            if (context.phase != InputActionPhase.Started && context.phase != InputActionPhase.Performed) return;
            var control = context.control;
            if (control == null) return;
            var device = control.device;
            _lastDevice = device;
            var action = context.action;
            if (action == null || action.type != InputActionType.Button || context.phase != InputActionPhase.Started) return;
            PressSources[action] = new PressSource
            {
                Device = device,
                Position = device is Pointer pointer ? pointer.position.ReadValue() : default,
            };
        }

        /// <summary>挡住时关掉；正在打字时连不受挡的也关掉。</summary>
        static bool ShouldEnable(InputAction action, bool blocked, bool typing) => !blocked || (!typing && Unblocked.Contains(action));

        static bool TypingRecently => Time.frameCount - _typingFrame <= 1;

        /// <summary>EventSystem 选中的是不是有焦点的输入框。选中的物体变了才重新找组件。</summary>
        static bool DetectTyping()
        {
            var eventSystem = EventSystem.current;
            var selected = eventSystem != null ? eventSystem.currentSelectedGameObject : null;
            if (selected != _selected)
            {
                _selected = selected;
                _selectedTmpField = null;
                _selectedField = null;
                if (selected != null && !selected.TryGetComponent(out _selectedTmpField)) selected.TryGetComponent(out _selectedField);
            }
            return (_selectedTmpField != null && _selectedTmpField.isFocused) || (_selectedField != null && _selectedField.isFocused);
        }

        /// <summary>每帧第一次读时算这一帧的移动、转镜头（运行器每帧开头也调，触屏拖动的累计每帧都结一次）。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：GameInputRunner.Update 每帧调 Tick，Tick 再调这里；Move/Look 属性每帧被玩法和相机读取时也会先走这里，是一帧输入的唯一结算点。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；没有逐方法基线（输入值是结构体，方法体里没有显式分配；还没加“不分配”冒烟）。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（ReadQuiet 读 Input System、配置属性自己的分配另算）。
        /// 复查条件：输入结算路径或 Input System 读法改动时，或 Profiler 出现输入相关的每帧分配时，先量并考虑加冒烟检查。
        /// </remarks>
        [AllocCritical]
        static void EnsureFrame()
        {
            if (_frame == Time.frameCount) return;
            _frame = Time.frameCount;
            _touchLookFrame = IsBlocked ? Vector2.zero : _touchLookPending;
            _touchLookPending = Vector2.zero;

            _move = Vector2.ClampMagnitude(ReadQuiet(GameInputActions.Move, out _), 1f);
            var look = Vector2.zero;
            var raw = ReadQuiet(GameInputActions.Look, out var device);
            if (raw != Vector2.zero && _config != null)
                look = device is Pointer ? Vector2.Scale(raw, _config.MouseDegreesPerPixel) : Vector2.Scale(raw, _config.StickDegreesPerSecond) * Time.unscaledDeltaTime;
            if (_touchLookFrame != Vector2.zero && _config != null)
            {
                float dpi = Screen.dpi > 0f ? Screen.dpi : FallbackDpi;
                look += Vector2.Scale(_touchLookFrame * (25.4f / dpi), _config.TouchDegreesPerMillimeter);
            }
            if (_config != null && _config.InvertLookY) look.y = -look.y;
            _look = look;
        }

        /// <summary>读框架预先放好的二维动作：资源里没有就当 0（不报错，有的玩法用不到）。</summary>
        static Vector2 ReadQuiet(string name, out InputDevice device)
        {
            device = null;
            if (_map == null || !Actions.TryGetValue(name, out var a) || !a.enabled) return Vector2.zero;
            device = a.activeControl?.device;
            try
            {
                return a.ReadValue<Vector2>();
            }
            catch (InvalidOperationException e)
            {
                ReportOnce(name, $"[Input] Action '{name}' is not a Vector2 action: {e.Message}");
                return Vector2.zero;
            }
        }

        static void Release(Request request)
        {
            if (request.Released) return;
            request.Released = true;
            request.Registration.Dispose();
            // 别的线程上结束的生命周期：列表只在主线程上动，下一帧开头（Tick）清掉（Released 已经标上了）
            if (Thread.CurrentThread.ManagedThreadId == _mainThread)
            {
                request.Owner.Remove(request);
                if (request.Owner == Blocks) ApplyBlocked();
            }
        }

        /// <summary>
        /// 按现在挡没挡住、在不在打字开关玩法动作：挡住时关掉（按着的键随之松开），不受挡的照常；打字时不受挡的也关掉；放开时重新打开。
        /// </summary>
        static void ApplyBlocked()
        {
            Blocks.RemoveAll(IsReleased);
            bool blocked = IsBlocked;
            bool typing = _typing;
            if (blocked == _blockedApplied && typing == _typingApplied) return;
            _blockedApplied = blocked;
            _typingApplied = typing;
            if (blocked) _touchLookPending = Vector2.zero;
            if (_map == null) return;
            foreach (var action in _map.actions)
            {
                bool enable = ShouldEnable(action, blocked, typing);
                if (enable && !action.enabled) action.Enable();
                else if (!enable && action.enabled) action.Disable();
            }
            _frame = -1; // 这一帧已经算过的移动、转镜头作废
        }

        /// <summary>每帧开头（运行器调）：原生的返回键、在不在打字、别的线程上撤销的申请、开发者面板挡没挡着，算这一帧的值。</summary>
        internal static void Tick()
        {
            if (NativeBackKey.TakePresses() > 0) _nativeBackFrame = Time.frameCount;
            _typing = DetectTyping();
            if (_typing) _typingFrame = Time.frameCount;
            SingleTouchRequests.RemoveAll(IsReleased);
            ApplyBlocked();
            EnsureFrame();
        }

        /// <summary>切到后台 / 回来（运行器在包里调）。</summary>
        internal static void SetBackground(bool background, CancellationToken lifetime)
        {
            if (background && _blockInBackground)
            {
                if (_backgroundBlock == null) _backgroundBlock = (Request)Block("app in background / lost focus", lifetime);
            }
            else if (_backgroundBlock != null)
            {
                _backgroundBlock.Dispose();
                _backgroundBlock = null;
            }
        }

        static void DisposeActions()
        {
            if (_map != null) _map.actionTriggered -= OnActionTriggeredHandler;
            if (_asset != null)
            {
                _asset.Disable();
                if (Application.isPlaying) UnityEngine.Object.Destroy(_asset);
                else UnityEngine.Object.DestroyImmediate(_asset);
            }
            _asset = null;
            _map = null;
            _config = null;
            Actions.Clear();
            Unblocked.Clear();
            ReportedNames.Clear();
            PressSources.Clear();
            _frame = -1;
            _lastDevice = null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            DisposeActions();
            _scope = null;
            _loading = false;
            Blocks.Clear();
            SingleTouchRequests.Clear();
            SingleTouchFilter.Reset();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _devSingleTouch = null;
#endif
            _backgroundBlock = null;
            _blockedApplied = _typingApplied = false;
            _typing = false;
            _typingFrame = NoFrame;
            _selected = null;
            _selectedTmpField = null;
            _selectedField = null;
            _raycastData = null;
            _raycastOwner = null;
            _overUiFrame = -1;
            _touchLookPending = _touchLookFrame = _move = _look = Vector2.zero;
            _nativeBackFrame = -1;
            _blockInBackground = true;
            TouchControlsMode = TouchControlsMode.Auto;
            DisposeFrameworkActions();
            _initialized = false;
        }

        /// <summary>框架用的动作：返回键（Esc，安卓包上不建）、鼠标左键（按下时记下是哪个鼠标、在哪）。开发者按键的动作第一次用到时再建。</summary>
        static void CreateFrameworkActions()
        {
#if !(UNITY_ANDROID && !UNITY_EDITOR)
            // 安卓包上返回键只认原生转发层（BackPressed）：有的手机上 Unity 会把返回键当成 Esc 送进新输入系统
            _escapeAction = new InputAction("Back", InputActionType.Button, "<Keyboard>/escape");
            _escapeAction.Enable();
#endif
            _mouseAction = new InputAction("Pointer", InputActionType.Button, "<Mouse>/leftButton");
            _mouseAction.performed += context =>
            {
                if (context.control.device is Mouse mouse) _mouseDownPosition = mouse.position.ReadValue();
            };
            _mouseAction.Enable();
        }

        static void DisposeFrameworkActions()
        {
            _escapeAction?.Dispose();
            _escapeAction = null;
            _mouseAction?.Dispose();
            _mouseAction = null;
            foreach (var action in KeyActions.Values) action.Dispose();
            KeyActions.Clear();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            if (!EnhancedTouchSupport.enabled) EnhancedTouchSupport.Enable(); // 触屏：同一帧里开始又结束的触摸也报得出来
            TouchControlsDevice.Register(); // 触屏控件的设备布局：动作资源里绑了它，要在动作资源加载、启用之前登记
            SingleTouchFilter.Install(); // 单指触控：多指时什么都不丢
            CreateFrameworkActions();
            NativeBackKey.Install();
            var go = new GameObject("[GameInput]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<GameInputRunner>();
        }
    }
}
