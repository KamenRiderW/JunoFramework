using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// 全局唯一的 EventSystem：一直在、换场景不销毁，拖动阈值按屏幕 DPI 算，键盘手柄的导航只在玩法输入被挡住时收。
    /// 由 Bootstrap 创建（在 SystemSettings 应用之后）。
    /// 约定：业务场景不自带 EventSystem；如果带了，场景加载后会被移除并打警告（同时存在两个会互相干扰）。
    /// 拖动阈值：按屏幕 DPI 把 SystemSettings 里的毫米数换成像素。Unity 默认的 10 像素在高分屏手机上不到 1 毫米，
    /// 手指一点就容易被当成拖动，滚动列表里格子的点击会被取消。
    /// **键盘、手柄的导航和确认只在玩法输入被挡住时收**（GameInput.IsBlockedExceptTyping：开着窗口、弹窗、Loading、暂停……），窗口正在打开时不收：
    /// 玩法在跑时不收（sendNavigationEvents = false），不然手指点过的 HUD 按钮保持选中，手柄按 South 跳会把它再点一次、WASD 会挪选中框。
    /// 打开时清掉选中（玩法时点过的 HUD 按钮不带进窗口里；正在打字的输入框不清）。鼠标、触屏的点击和输入框打字不受影响。
    /// </summary>
    public sealed class PersistentEventSystem : MonoBehaviour
    {
        static PersistentEventSystem _instance;

        public static EventSystem Ensure()
        {
            if (_instance != null) return _instance.GetComponent<EventSystem>();

            var go = new GameObject("EventSystem");
            go.SetActive(false); // 先给输入模块配好动作再激活：OnEnable 时就用自己的那份
            DontDestroyOnLoad(go);
            var eventSystem = go.AddComponent<EventSystem>();
            eventSystem.sendNavigationEvents = false; // 之后每帧按挡没挡住开关（SyncNavigation）
            // Input System 的界面输入模块：鼠标、触屏、键盘和手柄的导航，用 Input System 自带的默认界面动作，
            // 不依赖 Addressables（启动早期、初始化失败时也要能点）。**动作用自己的一份**（DefaultInputActions 的新实例）：不配动作时
            // 模块用的是一份所有模块共用的默认动作，哪个模块被关掉、删掉都会把那份销毁——场景里多带的 EventSystem 被 RemoveDuplicates
            // 删掉时，常驻的这个就再也收不到鼠标、触屏、键盘了（冒烟测试查出来的）。
            var module = go.AddComponent<InputSystemUIInputModule>();
            _instance = go.AddComponent<PersistentEventSystem>();
            _instance._eventSystem = eventSystem;
            _instance._actions = new DefaultInputActions();
            AssignActions(module, _instance._actions);
            go.SetActive(true);
            float millimeters = SystemSettings.Current.DragThresholdMillimeters;
            eventSystem.pixelDragThreshold = DragThresholdPixels(millimeters, Screen.dpi, eventSystem.pixelDragThreshold);
            GameLog.Info($"[UI] Drag threshold {eventSystem.pixelDragThreshold} px ({millimeters} mm at {Screen.dpi} dpi).");
            RemoveDuplicates();
            return eventSystem;
        }

        DefaultInputActions _actions;
        EventSystem _eventSystem;

        /// <summary>界面的键盘、手柄导航和确认现在收不收（玩法输入被挡住时才收；测试看）。</summary>
        public static bool NavigationEnabled => _instance != null && _instance._eventSystem != null && _instance._eventSystem.sendNavigationEvents;

        void Update() => SyncNavigation();

        /// <summary>按玩法输入挡没挡住（不算打字）开关导航和确认；打开时清掉选中（正在打字的输入框除外）。</summary>
        void SyncNavigation()
        {
            if (_eventSystem == null) return;
            // 窗口正在打开时（过渡挡板挡着）也不收：手柄的确认会再点一次还选中着的按钮
            bool navigate = GameInput.IsBlockedExceptTyping && !(UiManager.Instance != null && UiManager.Instance.IsOpeningWindow);
            if (_eventSystem.sendNavigationEvents == navigate) return;
            _eventSystem.sendNavigationEvents = navigate;
            if (navigate && !GameInput.IsTyping && _eventSystem.currentSelectedGameObject != null) _eventSystem.SetSelectedGameObject(null);
        }

        /// <summary>给界面输入模块配上这份动作（和 Input System 自己的 AssignDefaultActions 配的一样，只是不用共用的那份）。</summary>
        static void AssignActions(InputSystemUIInputModule module, DefaultInputActions actions)
        {
            module.actionsAsset = actions.asset;
            module.cancel = InputActionReference.Create(actions.UI.Cancel);
            module.submit = InputActionReference.Create(actions.UI.Submit);
            module.move = InputActionReference.Create(actions.UI.Navigate);
            module.leftClick = InputActionReference.Create(actions.UI.Click);
            module.rightClick = InputActionReference.Create(actions.UI.RightClick);
            module.middleClick = InputActionReference.Create(actions.UI.MiddleClick);
            module.point = InputActionReference.Create(actions.UI.Point);
            module.scrollWheel = InputActionReference.Create(actions.UI.ScrollWheel);
            module.trackedDeviceOrientation = InputActionReference.Create(actions.UI.TrackedDeviceOrientation);
            module.trackedDevicePosition = InputActionReference.Create(actions.UI.TrackedDevicePosition);
        }

        /// <summary>常驻的界面输入模块的动作都在、开着（指针、点击；测试看）。</summary>
        public static bool InputModuleReady
        {
            get
            {
                var module = _instance != null ? _instance.GetComponent<InputSystemUIInputModule>() : null;
                return module != null && module.isActiveAndEnabled && module.actionsAsset != null
                       && module.point != null && module.point.action != null && module.point.action.enabled
                       && module.leftClick != null && module.leftClick.action != null && module.leftClick.action.enabled;
            }
        }

        /// <summary>拖动阈值：millimeters 毫米在 dpi 下是多少像素（至少 1）；拿不到 DPI（0）或没配时用 fallback。</summary>
        public static int DragThresholdPixels(float millimeters, float dpi, int fallback) =>
            dpi > 0f && millimeters > 0f ? Mathf.Max(1, Mathf.RoundToInt(millimeters * dpi / 25.4f)) : fallback;

        /// <summary>移除常驻那个之外的 EventSystem，返回移除的数量。场景加载后自动调用。</summary>
        public static int RemoveDuplicates()
        {
            int removed = 0;
            foreach (var eventSystem in FindObjectsOfType<EventSystem>(true))
            {
                if (_instance != null && eventSystem.gameObject == _instance.gameObject) continue;

                GameLog.Warn($"[UI] Removed extra EventSystem '{eventSystem.name}' (scene '{eventSystem.gameObject.scene.name}'). " +
                                 "Bootstrap creates a persistent one; scenes should not include their own.", eventSystem);
                // 只移除组件，不删物体：物体上可能还挂着别的东西。
                foreach (var module in eventSystem.GetComponents<BaseInputModule>())
                    DestroyImmediate(module);
                DestroyImmediate(eventSystem);
                removed++;
            }
            return removed;
        }

        void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;

        void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;

        void OnDestroy()
        {
            if (_instance == this) _instance = null;
            _actions?.Dispose();
            _actions = null;
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => RemoveDuplicates();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => _instance = null;
    }
}
