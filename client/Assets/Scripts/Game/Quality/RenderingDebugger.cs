#if UNITY_EDITOR || DEVELOPMENT_BUILD
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
#endif

namespace JunoFramework.Game.Quality
{
    /// <summary>
    /// URP 渲染调试界面的开关：关掉它容易误开的快捷方式，改从开发者面板打开，换场景时关掉。
    /// URP 的渲染调试界面（Rendering Debugger）的唯一入口。见 docs/modules/input-camera-rendering-quality.md。只在 Editor 和开发包里有：
    /// URP 在正式包里本来就不建它，这里在正式包里是空的。
    /// URP 默认开着它的三个快捷方式——三根手指其中一根点两下、键盘左 Ctrl + Backspace、手柄 R3 + L3——玩的时候三指操作会误开，
    /// 输入框里按 Ctrl + Backspace 删一个词也会切它。这里启动时（BeforeSceneLoad，早于 URP 在 AfterSceneLoad 建常驻的 [Debug Updater]）
    /// 把它们关掉：DebugManager.enableRuntimeUI = false，三个一起（URP 14 没有只关手势的接口，手势靠的 EnhancedTouch GameInput 也要开）。
    /// 开发者面板 Screen &amp; Graphics 组的 "Rendering Debugger" 打开它（DevOpen：先开开关再显示，打开期间它自己的快捷方式、键盘手柄翻页、转屏重排都在）。
    /// 回到关着（DevClose）的几种情况：用它自己的快捷方式关掉；切场景（调试画布建在当时的场景里，跟着场景销毁、不发事件，开关却还开着）；
    /// 打开开发者面板（调试画布的排序比面板高，会盖住面板；DevOverlay.OpenPanel 调 DevClose）。
    /// 代码规矩第 12 条：Game/Quality/ 以外不写 DebugManager 的 enableRuntimeUI、displayRuntimeUI（测试也走这里）。
    /// </summary>
    public static class RenderingDebugger
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>调试界面开着。</summary>
        public static bool IsOpen => DebugManager.instance.displayRuntimeUI;

        /// <summary>它自己的快捷方式开着（[Debug Updater] 在）：打开期间，和测试的正面对照时。</summary>
        public static bool ShortcutsEnabled => DebugManager.instance.enableRuntimeUI;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            var manager = DebugManager.instance;
            manager.enableRuntimeUI = false;
            // 先退订再订：关了域重载时 DebugManager 跨 Play 留着，不会订两次
            manager.onDisplayRuntimeUIChanged -= OnDisplayChanged;
            manager.onDisplayRuntimeUIChanged += OnDisplayChanged;
            SceneManager.activeSceneChanged -= OnActiveSceneChanged;
            SceneManager.activeSceneChanged += OnActiveSceneChanged;
        }

        /// <summary>打开调试界面（开发者面板的按钮）。已经开着就不动：displayRuntimeUI 每设一次 true 都新建一份调试画布。</summary>
        public static void DevOpen()
        {
            var manager = DebugManager.instance;
            if (manager.displayRuntimeUI) return;
            manager.enableRuntimeUI = true; // 建 [Debug Updater]（同步）：它自己的快捷方式、键盘手柄翻页、转屏重排
            manager.displayRuntimeUI = true;
            GameLog.Info("[Quality] Rendering Debugger opened; its own shortcuts work until it closes.");
        }

        /// <summary>关掉调试界面和它的快捷方式，回到默认的关着。已经关着时什么都不做（URP 关的时候会嵌套着再通知一次关掉，第二次直接返回）。</summary>
        public static void DevClose()
        {
            var manager = DebugManager.instance;
            if (!manager.enableRuntimeUI && !manager.displayRuntimeUI) return;
            manager.enableRuntimeUI = false; // URP 顺带关掉界面、销毁 [Debug Updater]
            if (manager.displayRuntimeUI) manager.displayRuntimeUI = false;
            GameLog.Info("[Quality] Rendering Debugger closed; its shortcuts are off.");
        }

        /// <summary>测试的正面对照用：只打开它的快捷方式（建 [Debug Updater]），不显示界面。用完 DevClose。</summary>
        public static void DevEnableShortcutsForTest() => DebugManager.instance.enableRuntimeUI = true;

        static void OnDisplayChanged(bool shown)
        {
            if (!shown) DevClose(); // 用它自己的快捷方式关掉的：快捷方式也关掉
        }

        static void OnActiveSceneChanged(Scene from, Scene to)
        {
            if (DebugManager.instance.enableRuntimeUI) DevClose();
        }
#endif
    }
}
