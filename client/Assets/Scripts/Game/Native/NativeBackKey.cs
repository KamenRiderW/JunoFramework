using System;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// 安卓的返回键：从框架自己的安卓库拿到按键交给 GameInput，默认关着、不编进安装包。
    /// 随包代码；见 docs/modules/input-camera-rendering-quality.md 的「输入」。Unity 2022.3 的安卓播放器不一定把返回键送进新输入系统
    /// （Active Input Handling 只用新的；这台测试机上收不到，三星这类手机上可能以键盘 Esc 的身份进来），所以由框架自己的安卓库
    /// （Assets/Plugins/Android/JunoFrameworkPlatform.androidlib 的 JunoFrameworkBackKey，不是 SDK）从系统拿：所有版本都拦窗口的返回按键事件（含 Esc），
    /// 安卓 13 起再登记一个比 Unity 自己的优先级高的返回回调（系统开着返回回调时返回键只走回调，没开时只走按键事件：厂商可能把它关掉）；
    /// 按一下发一条通知 app.back。GameInput 在第一个场景加载前 Install，每帧开头 TakePresses，算进 GameInput.BackPressed。
    /// **编译开关**：转发层只在编译符号 JUNOFRAMEWORK_ANDROID_BACK_KEY 开着时编进安卓包（Player Settings 安卓页的
    /// Scripting Define Symbols；Java 库由编辑器的 AndroidBackKeyBuild 在出包时按同一个符号决定进不进包），**默认关**：游戏收不到安卓的返回键，
    /// 返回键留给 Unity 自己处理（防止误触退出、触发 SDK 的返回）。关着时这里只剩不干活的几样（IsUsed = false、Mode = not_compiled），
    /// 调用的地方不用写 #if。不是安卓包时什么都不做（Esc 由 GameInput 自己读）。装不上时打 [Input] 错误（返回键就不灵了，游戏照常）。仅限主线程。
    /// </summary>
    public static class NativeBackKey
    {
        /// <summary>编译开关：开着时安卓包里有返回键的转发层。</summary>
        public const string CompileSymbol = "JUNOFRAMEWORK_ANDROID_BACK_KEY";

        /// <summary>Mode 的取值（前三个和 Java 的 JunoFrameworkBackKey 一致）；装成了的是用 "+" 连起来的几条路（SourceKeyEvent、SourceCallback）。</summary>
        public const string ModeNone = "none";
        public const string ModeInstalling = "installing";
        public const string ModeFailed = "failed";

        /// <summary>安卓包、编译开关关着：转发层没编进包，游戏收不到安卓的返回键。</summary>
        public const string ModeNotCompiled = "not_compiled";

        /// <summary>两条路的名字：按键事件（所有版本）、返回回调（安卓 13 起）。Mode 里的部分，也是 LastSource 的取值。</summary>
        public const string SourceKeyEvent = "key_event";
        public const string SourceCallback = "callback";

        /// <summary>这个平台上返回键从原生拿（安卓包，而且编译开关开着）。</summary>
        public static bool IsUsed =>
#if UNITY_ANDROID && !UNITY_EDITOR && JUNOFRAMEWORK_ANDROID_BACK_KEY
            true;
#else
            false;
#endif

        /// <summary>安卓包上转发层没编进包（编译开关关着）。</summary>
        public static bool IsCompiledOut =>
#if UNITY_ANDROID && !UNITY_EDITOR && !JUNOFRAMEWORK_ANDROID_BACK_KEY
            true;
#else
            false;
#endif

        /// <summary>
        /// 原生那边装成了哪种：装上的几条路（"key_event"，安卓 13 起 "key_event+callback"）、installing（还在装）、failed（装不上）、
        /// not_compiled（安卓包、编译开关关着）、none（不是安卓包）。开发者面板和测试看。
        /// </summary>
        public static string Mode => IsUsed ? CallJava("mode") ?? ModeFailed : IsCompiledOut ? ModeNotCompiled : ModeNone;

        /// <summary>最近一次返回键是从哪条路来的（key_event / callback；测试钩子是 test；还没按过、没有转发层时是空的）。看这台手机的系统走哪条。</summary>
        public static string LastSource => IsUsed ? CallJava("lastSource") ?? "" : "";

// 干活的部分：编进开着开关的安卓包；Editor 里也编（不跑：IsUsed 是 false），改了能马上看到编译错误
#if UNITY_EDITOR || (UNITY_ANDROID && JUNOFRAMEWORK_ANDROID_BACK_KEY)
        const string JavaClass = "com.junoframework.platform.JunoFrameworkBackKey";

        static int _pending;
        static bool _installed;

        /// <summary>装上（GameInput 在第一个场景加载前调；重复调没影响）。原生那边在安卓的 UI 线程上装，装不上时发通知回来、在这里打错误。</summary>
        public static void Install()
        {
            if (!IsUsed || _installed) return;
            _installed = true;
            NativeBridge.Ensure();
            NativeBridge.Subscribe(NativeProtocol.AppBack, OnNotification);
            if (CallJava("install") == null)
                GameLog.Error("[Input] The Android back key handler could not be installed (calling Java failed, see above); the back key will not work.");
        }

        /// <summary>上次取到现在，返回键按了几下（GameInput 每帧开头取）。</summary>
        internal static int TakePresses()
        {
            int presses = _pending;
            _pending = 0;
            return presses;
        }

        static void OnNotification(NativeMessage message)
        {
            if (message.result == NativeProtocol.BackPressed)
            {
                _pending++;
                GameLog.Info("[Input] Android back key pressed.");
            }
            else if (message.result == NativeProtocol.Failed)
                GameLog.Error($"[Input] The Android back key handler could not be installed; the back key will not work: {message.error}");
            else GameLog.Warn($"[Native] Unexpected back key notification {message}.");
        }

        static string CallJava(string method)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var type = new AndroidJavaClass(JavaClass)) return type.CallStatic<string>(method) ?? "";
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] {JavaClass}.{method} failed: {e.Message}");
                return null;
            }
#else
            return null;
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _pending = 0;
            _installed = false;
        }
#else
        // 安卓包、编译开关关着（Windows、WebGL 包也走这里）：没有转发层，什么都不做
        /// <summary>没有转发层：什么都不做。</summary>
        public static void Install()
        {
        }

        internal static int TakePresses() => 0;

        static string CallJava(string method) => null;
#endif

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// 测试用：让原生那边当作按了一下返回键（走一遍发通知、GameInput 收到的路；通知是排进主线程的，一般下一帧才到）。
        /// 没有转发层（不是安卓包、编译开关关着）、调不了 Java 时返回 false。
        /// </summary>
        public static bool DevPress()
        {
#if UNITY_ANDROID && !UNITY_EDITOR && JUNOFRAMEWORK_ANDROID_BACK_KEY
            try
            {
                using (var type = new AndroidJavaClass(JavaClass)) type.CallStatic("devPress");
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] {JavaClass}.devPress failed: {e.Message}");
            }
#endif
            return false;
        }
#endif
    }
}
