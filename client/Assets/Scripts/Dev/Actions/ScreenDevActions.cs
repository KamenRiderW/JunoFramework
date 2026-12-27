using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Screen &amp; Graphics 组里屏幕适配的按钮：看屏幕的状态，模拟刘海和平板，换 Windows 包的窗口大小。
    ///
    /// - "Screen"：显示 GameScreen.Describe()（模式、设备形状、画面区域、安全区、界面缩放、方向、显示设置）。
    /// - "Screen: Notch"（轮换行）：依次模拟几种刘海 / 挖孔（安全区缩进），再按一次回到不模拟。
    /// - "Screen: Device"（轮换行）：依次模拟非手机、手机、按屏幕算（竖屏模式下决定锁横屏还是竖屏、要不要中间竖条）。
    /// - "Display: Next"（轮换行）：Windows 包里换到下一种显示设置（全屏、几档窗口大小）；别的平台也登记，点了什么都不改（平台统一策略）。
    /// 轮换行点了不关面板，现在的值写在那一行。
    /// 启动参数 -simulateNonPhone、-simulateNotch（WebGL 用网址参数 ?simulateNonPhone、?simulateNotch）：一启动就模拟，可以和 -runSmokeTests 一起用，
    /// 在手机上把"非手机"、刘海的情况整套跑一遍。
    /// </summary>
    public static class ScreenDevActions
    {
        public const string ScreenAction = "Screen";
        public const string NotchAction = "Screen: Notch";
        public const string DeviceAction = "Screen: Device";
        public const string DisplayAction = "Display: Next";

        // 模拟的刘海：屏幕宽、高的比例（左、下、右、上）。
        static readonly (string Name, Vector4 Fractions)[] Notches =
        {
            ("top notch + home bar (portrait phone)", new Vector4(0f, 0.025f, 0f, 0.05f)),
            ("left notch + home bar (landscape phone)", new Vector4(0.06f, 0.04f, 0f, 0f)),
            ("notches on both sides (landscape iPhone)", new Vector4(0.06f, 0.05f, 0.06f, 0f)),
        };

        /// <summary>启动参数（WebGL 用网址参数，去掉开头的 -）：一启动就模拟非手机（竖屏模式下锁横屏、显示中间竖条；在手机上测平板那条路径）。</summary>
        public const string NonPhoneArgument = "-simulateNonPhone";

        /// <summary>启动参数：一启动就模拟第一种刘海（按当时的屏幕方向选：竖着的屏幕用顶部刘海，横着的用侧边刘海）。</summary>
        public const string NotchArgument = "-simulateNotch";

        static int _notch = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            _notch = -1;
            var group = DevGroups.ScreenAndGraphics;
            DevOverlay.RegisterAction(group, ScreenAction, "Screen mode, safe area, scale, orientation.", Show);
            DevOverlay.RegisterSetting(group, NotchAction, "Simulate a notch (3 kinds) or none.", () => _notch < 0 ? "none" : Notches[_notch].Name, NextNotch);
            DevOverlay.RegisterSetting(group, DeviceAction, "Simulate non-phone / phone / auto.", DeviceState, NextDevice);
            DevOverlay.RegisterSetting(group, DisplayAction, "Next display setting (Windows player; Unity remembers it).", DisplayState, NextDisplay);
            if (HasArgument(NonPhoneArgument))
            {
                GameScreen.DevSimulateDeviceClass(false);
                Debug.Log($"[Dev] {NonPhoneArgument}: simulating a non-phone device; orientation {GameScreen.Orientation}.");
            }
            if (HasArgument(NotchArgument))
            {
                _notch = Screen.height >= Screen.width ? 0 : 1;
                ApplyNotch();
            }
        }

        static bool HasArgument(string name)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string url = Application.absoluteURL ?? "";
            int q = url.IndexOf('?');
            if (q < 0) return false;
            foreach (var part in url.Substring(q + 1).Split('&', '#'))
                if (part.Split('=')[0] == name.TrimStart('-')) return true;
            return false;
#else
            try
            {
                return System.Array.IndexOf(System.Environment.GetCommandLineArgs(), name) >= 0;
            }
            catch (System.Exception)
            {
                return false;
            }
#endif
        }

        static void Show()
        {
            string text = GameScreen.Describe();
            Debug.Log("[Dev] " + text);
            DevOverlay.ShowPanelDialogAsync(ScreenAction, text, DevHooks.CloseButtons).Forget();
        }

        static string DeviceState()
        {
            var simulated = GameScreen.DevSimulatedDeviceClass;
            string device = simulated == null ? $"by screen shape ({(GameScreen.IsPhone ? "phone" : "non-phone")})" : simulated.Value ? "simulated phone" : "simulated non-phone";
            return $"{device}; orientation {GameScreen.Orientation}";
        }

        static string DisplayState() => GameScreen.SupportsDisplayOptions ? GameScreen.CurrentDisplay.ToString() : DevOverlay.NotAvailable;

        static void NextNotch()
        {
            _notch = _notch + 1 >= Notches.Length ? -1 : _notch + 1;
            if (_notch < 0)
            {
                GameScreen.DevSimulateSafeAreaInsets(null);
                Debug.Log("[Dev] Screen: safe area not simulated.");
                return;
            }
            ApplyNotch();
        }

        static void ApplyNotch()
        {
            var f = Notches[_notch].Fractions;
            float w = Screen.width, h = Screen.height;
            GameScreen.DevSimulateSafeAreaInsets(new Vector4(f.x * w, f.y * h, f.z * w, f.w * h));
            Debug.Log($"[Dev] Screen: simulating {Notches[_notch].Name}; safe area {GameScreen.SafeArea}.");
        }

        static void NextDevice()
        {
            var current = GameScreen.DevSimulatedDeviceClass;
            bool? next = current == null ? false : current == false ? true : (bool?)null;
            GameScreen.DevSimulateDeviceClass(next);
            Debug.Log($"[Dev] Screen: device {DeviceState()}.");
        }

        static void NextDisplay()
        {
            if (!GameScreen.SupportsDisplayOptions)
            {
                Debug.Log($"[Dev] Display: options are only available in the Windows player ({Application.platform}).");
                return;
            }
            var options = GameScreen.DisplayOptions();
            var current = GameScreen.CurrentDisplay;
            int index = options.FindIndex(o => o.FullScreen == current.FullScreen && (o.FullScreen || (o.Width == current.Width && o.Height == current.Height)));
            var next = options[(index + 1) % options.Count];
            GameScreen.SetDisplay(next);
            Debug.Log($"[Dev] Display: {current} -> {next}.");
        }
    }
}
