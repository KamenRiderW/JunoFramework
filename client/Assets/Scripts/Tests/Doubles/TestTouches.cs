using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试里往触屏发假的触摸：照真机的格式发一根手指，冒烟测试的触摸都用它；也能读设备上按着几根手指。
    /// 几种发法：
    /// - Queue：照平台的样子发一根手指（格式 'TOUC'，只到 flags 共 36 字节，安卓真机上量的；开始时间、开始位置由 Touchscreen 自己补）。
    ///   冒烟测试的触摸都用它，和真机走同一条路（单指触控的过滤第一版只认完整的 56 字节，Editor 里全过、真机上不起作用）。
    /// - QueueFull：发完整的 TouchState（56 字节，Input System 自带的写法）。
    /// - QueueSnapshot：发整块触屏的快照（格式是设备自己的 'TSCR'，平台不发，测试工具才发），内容是设备现在的状态。
    /// </summary>
    public static class TestTouches
    {
        /// <summary>平台发的一根手指的数据：TouchState 的前 36 字节（编号、位置、移动量、压力、半径、阶段、点击数、屏幕、标志）。</summary>
        [StructLayout(LayoutKind.Explicit, Size = 36)]
        struct PlatformTouchState : IInputStateTypeInfo
        {
            [FieldOffset(0)] public int touchId;
            [FieldOffset(4)] public Vector2 position;
            [FieldOffset(12)] public Vector2 delta;
            [FieldOffset(20)] public float pressure;
            [FieldOffset(24)] public Vector2 radius;
            [FieldOffset(32)] public byte phase;
            [FieldOffset(33)] public byte tapCount;
            [FieldOffset(34)] public byte displayIndex;
            [FieldOffset(35)] public byte flags;

            public FourCC format => TouchState.Format;
        }

        public static void Queue(Touchscreen screen, int id, InputTouchPhase phase, Vector2 position) =>
            InputSystem.QueueStateEvent(screen, new PlatformTouchState { touchId = id, phase = (byte)phase, position = position, pressure = 1f });

        public static void QueueFull(Touchscreen screen, int id, InputTouchPhase phase, Vector2 position) =>
            InputSystem.QueueStateEvent(screen, new TouchState { touchId = id, phase = phase, position = position, pressure = 1f });

        public static void QueueSnapshot(Touchscreen screen)
        {
            using (StateEvent.From(screen, out var eventPtr))
                InputSystem.QueueEvent(eventPtr);
        }

        /// <summary>这块触屏上现在按着几根手指（读设备的状态）。</summary>
        public static int PressedCount(Touchscreen screen)
        {
            int count = 0;
            foreach (var touch in screen.touches)
                if (touch.press.isPressed) count++;
            return count;
        }

        /// <summary>这根手指现在按着没有、在哪（读设备的状态；没按着时位置是 null）。</summary>
        public static Vector2? PressedAt(Touchscreen screen, int id)
        {
            foreach (var touch in screen.touches)
                if (touch.press.isPressed && touch.touchId.ReadValue() == id) return touch.position.ReadValue();
            return null;
        }
    }
}
