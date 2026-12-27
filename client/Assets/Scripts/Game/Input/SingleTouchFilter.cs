using System;
using JunoFramework.Core.Diagnostics;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 单指触控：第一根手指按着时，后来按下的手指从按下到抬起整段丢掉，界面和玩法都只看到一根。
    /// 见 docs/modules/input-camera-rendering-quality.md。单指时（GameInput.IsSingleTouch），第一根手指按着期间新按下的手指，
    /// 从按下到抬起整段丢掉——在 InputSystem.onEvent 里把这根手指的触摸事件标成"已处理"，默认策略下设备状态不更新，
    /// 界面输入模块、EnhancedTouch、触屏控件（HeldPointer）、玩法读到的都只有一根。
    /// - "有没有别的手指按着"读触屏设备当前的状态，不自己记"第一根"：失焦时设备复位不经过 onEvent，自己记的会一直留着。
    /// - 切到单指的那一刻已经按着的手指照常（不会半路丢掉抬起）；同一个编号再来一次按下算新的触摸、重新判断。
    /// - 是不是一根手指的事件由格式标记决定（'TOUC'，平台的后端都这样发）：StateEvent.GetState&lt;TouchState&gt; 比对标记，不是就抛异常。
    ///   不用 unsafe 读标记（项目不开 unsafe）。触屏还收一种事件：整块触屏的快照（'TSCR'，平台不发，测试工具才发），
    ///   先按快照的大小（不小于这块触屏的设备状态）跳过，免得它让 GetState 抛异常、每次产生垃圾；快照不过滤。
    ///   不按"一根手指的事件有多长"判断：平台发的比 TouchState 短（安卓实测 36 字节、TouchState 是 56 字节，后面的开始时间、开始位置是
    ///   Touchscreen 自己补的），按长度猜会漏掉手指（docs/modules/ui-system.md）。
    /// - 每个事件不分配内存：固定大小的数组记正在丢的手指编号。仅限主线程（Input System 在主线程处理事件）。
    /// </summary>
    internal static class SingleTouchFilter
    {
        const int MaxDropped = 16;

        static readonly int[] Dropped = new int[MaxDropped];
        static readonly Action<InputEventPtr, InputDevice> Handler = OnEvent;
        static int _droppedCount;
        static bool _installed;
        static bool _overflowReported;

        /// <summary>到现在为止丢掉了几根手指（开发者面板、测试看）。</summary>
        internal static int DroppedTouches { get; private set; }

        /// <summary>正在丢的手指有几根（按着、还没抬起的）。</summary>
        internal static int DroppingNow => _droppedCount;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            InputSystem.onEvent += Handler;
        }

        internal static void Reset()
        {
            if (_installed) InputSystem.onEvent -= Handler;
            _installed = false;
            _droppedCount = 0;
            DroppedTouches = 0;
            _overflowReported = false;
        }

        static void OnEvent(InputEventPtr eventPtr, InputDevice device)
        {
            if (!(device is Touchscreen screen) || !eventPtr.IsA<StateEvent>()) return;
            // 整块触屏的快照不是一根手指，先跳过，免得下面 GetState 对它抛异常：快照装着整个设备的状态（11 个触摸的记录），
            // 事件不小于设备状态的大小；一根手指的事件连头带数据不到 100 字节
            if (eventPtr.sizeInBytes >= (screen.stateBlock.sizeInBits + 7) / 8) return;
            TouchState touch;
            try
            {
                touch = StateEvent.GetState<TouchState>(eventPtr); // 是不是一根手指：由这里的格式标记决定；比 TouchState 短的只拷有的部分
            }
            catch (InvalidOperationException)
            {
                return; // 格式不是 'TOUC'
            }
            int id = touch.touchId;
            if (id == 0) return;
            var phase = touch.phase;

            int slot = IndexOf(id);
            if (slot >= 0)
            {
                if (phase != InputTouchPhase.Began)
                {
                    eventPtr.handled = true; // 正在丢的手指：移动、静止、抬起都丢
                    if (phase == InputTouchPhase.Ended || phase == InputTouchPhase.Canceled) RemoveAt(slot);
                    return;
                }
                RemoveAt(slot); // 同一个编号又按下：新的触摸，下面重新判断
            }

            if (phase != InputTouchPhase.Began || !GameInput.IsSingleTouch || !AnotherTouchPressed(screen, id)) return;
            eventPtr.handled = true;
            DroppedTouches++;
            if (_droppedCount < MaxDropped)
            {
                Dropped[_droppedCount++] = id;
                GameLog.Info($"[Input] Single touch: ignoring touch {id} (another finger is down).");
            }
            else if (!_overflowReported)
            {
                _overflowReported = true;
                GameLog.Warn($"[Input] Single touch: more than {MaxDropped} extra fingers at once; the later ones are only dropped when they press.");
            }
        }

        /// <summary>这块触屏上有没有别的手指正按着（读设备当前的状态：这一次输入更新里前面处理过的触摸已经写进去了）。</summary>
        static bool AnotherTouchPressed(Touchscreen screen, int id)
        {
            var touches = screen.touches;
            for (int i = 0; i < touches.Count; i++)
            {
                var t = touches[i];
                if (t.press.isPressed && t.touchId.ReadValue() != id) return true;
            }
            return false;
        }

        static int IndexOf(int id)
        {
            for (int i = 0; i < _droppedCount; i++)
                if (Dropped[i] == id) return i;
            return -1;
        }

        static void RemoveAt(int slot)
        {
            _droppedCount--;
            Dropped[slot] = Dropped[_droppedCount];
            Dropped[_droppedCount] = 0;
        }
    }
}
