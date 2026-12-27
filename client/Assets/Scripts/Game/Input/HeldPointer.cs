using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 触屏控件按下以后记住是哪根手指，之后每帧自己读它，免得界面输入模块丢了抬起、控件一直按着。
    /// 见 docs/modules/input-camera-rendering-quality.md 第 5 节。摇杆、按钮、转镜头区域共用。
    /// 为什么不只靠界面事件：Input System 的界面输入模块（默认的指针方式）某一帧里先看到鼠标或笔有输入时，会把所有触摸的指针去掉，
    /// 只发离开、不发抬起和结束拖动；只靠抬起松开的控件就一直按着。所以界面事件只用来判断"从哪开始"，之后按记下的设备和手指读输入系统：
    /// 触屏按触摸编号和这次触摸的开始时间找（编号会被之后的触摸复用），鼠标看左键，笔看笔尖。设备没了、手指抬起、编号被新的触摸用了都算抬起。
    /// 拿不到设备（不是 Input System 的界面事件）时 IsTracked 为 false，调用方照旧靠拖动、抬起事件。
    /// </summary>
    public struct HeldPointer
    {
        Pointer _device;
        int _touchId;
        double _startTime;

        /// <summary>按下时的相机（换算屏幕坐标用）。按下时记下：指针被去掉时，界面事件里的相机跟着清掉。</summary>
        public Camera Camera { get; private set; }

        /// <summary>拿到了按下它的设备：之后每帧用 TryRead 读。</summary>
        public bool IsTracked => _device != null;

        /// <summary>在 OnPointerDown 里调：记下这次按下的设备、手指和相机。</summary>
        public static HeldPointer From(PointerEventData eventData)
        {
            var held = new HeldPointer { Camera = eventData.pressEventCamera };
            if (!(eventData is ExtendedPointerEventData extended) || !(extended.device is Pointer device)) return held;
            if (device is Touchscreen touchscreen)
            {
                var touches = touchscreen.touches;
                for (int i = 0; i < touches.Count; i++)
                {
                    if (touches[i].touchId.ReadValue() != extended.touchId) continue;
                    held._device = device;
                    held._touchId = extended.touchId;
                    held._startTime = touches[i].startTime.ReadValue();
                    break;
                }
            }
            else
            {
                held._device = device;
            }
            return held;
        }

        /// <summary>这根手指（鼠标左键、笔尖）还按着时返回 true、给出现在的屏幕位置；抬起了、设备没了、编号被新的触摸用了返回 false。</summary>
        public bool TryRead(out Vector2 position)
        {
            position = default;
            if (_device == null || !_device.added) return false;
            if (_device is Touchscreen touchscreen)
            {
                var touches = touchscreen.touches;
                for (int i = 0; i < touches.Count; i++)
                {
                    var touch = touches[i];
                    // 开始时间按原值比：按下时读的就是这个槽里存的值，同一次触摸一直不变
                    if (touch.touchId.ReadValue() != _touchId || touch.startTime.ReadValue() != _startTime) continue;
                    if (!touch.isInProgress) return false;
                    position = touch.position.ReadValue();
                    return true;
                }
                return false;
            }
            if (!_device.press.isPressed) return false;
            position = _device.position.ReadValue();
            return true;
        }
    }
}
