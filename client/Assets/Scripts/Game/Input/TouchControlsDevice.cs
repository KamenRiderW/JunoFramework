using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;

namespace JunoFramework.Game.Input
{
    /// <summary>触屏控件这个设备的状态：一个摇杆（二维）、8 个按键（一个字节的 8 位）。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 12)]
    public struct TouchControlsState : IInputStateTypeInfo
    {
        public static FourCC Format => new FourCC('P', 'W', 'T', 'C');
        public FourCC format => Format;

        [InputControl(name = "stick", layout = "Stick", displayName = "Stick")]
        [FieldOffset(0)] public Vector2 stick;

        [InputControl(name = "button1", layout = "Button", bit = 0, displayName = "Button 1")]
        [InputControl(name = "button2", layout = "Button", bit = 1, displayName = "Button 2")]
        [InputControl(name = "button3", layout = "Button", bit = 2, displayName = "Button 3")]
        [InputControl(name = "button4", layout = "Button", bit = 3, displayName = "Button 4")]
        [InputControl(name = "button5", layout = "Button", bit = 4, displayName = "Button 5")]
        [InputControl(name = "button6", layout = "Button", bit = 5, displayName = "Button 6")]
        [InputControl(name = "button7", layout = "Button", bit = 6, displayName = "Button 7")]
        [InputControl(name = "button8", layout = "Button", bit = 7, displayName = "Button 8")]
        [FieldOffset(8)] public byte buttons;
    }

    /// <summary>
    /// 触屏控件的虚拟设备：摇杆、按钮的值写到它上面，玩法动作资源像绑手柄一样绑它。
    /// 见 docs/modules/input-camera-rendering-quality.md。触屏控件（TouchStick、TouchButton）把值写到它上面（控件路径
    /// &lt;TouchControls&gt;/stick、/button1 … /button8），玩法动作资源里照着绑（现在 Move ← stick，Jump、Attack、Interact ← button1、2、3；
    /// 玩法加新的触屏按钮就绑 button4 以后的，只改动作资源和预制体）。
    /// **不用 Input System 的虚拟手柄**（&lt;Gamepad&gt;/…）：界面的输入模块也听手柄——左摇杆在按钮之间切换选中、South 键是"确认"，
    /// 手指点过的界面按钮会保持选中，推触屏摇杆、按触屏的"跳"就会去动那个按钮。这个设备界面的输入模块不认。
    /// 设备在触屏控件第一次显示时由 Input System 建（OnScreenControl），都隐藏时去掉。布局在第一个场景加载前登记（GameInput 调），编辑器里也登记。
    /// </summary>
    [InputControlLayout(stateType = typeof(TouchControlsState), displayName = "Touch Controls")]
    public sealed class TouchControlsDevice : InputDevice
    {
        public const string LayoutName = "TouchControls";

        /// <summary>按键个数（button1 … button8）。</summary>
        public const int ButtonCount = 8;

        public StickControl stick { get; private set; }

        protected override void FinishSetup()
        {
            stick = GetChildControl<StickControl>("stick");
            base.FinishSetup();
        }

        /// <summary>登记布局（重复登记没影响）。</summary>
        internal static void Register() => InputSystem.RegisterLayout<TouchControlsDevice>(LayoutName);

#if UNITY_EDITOR
        // 编辑器里也登记：动作资源的编辑器、绑定的路径选择器认得它
        [UnityEditor.InitializeOnLoadMethod]
        static void RegisterInEditor() => Register();
#endif
    }
}
