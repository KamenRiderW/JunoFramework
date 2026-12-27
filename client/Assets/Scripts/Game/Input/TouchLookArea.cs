using UnityEngine;
using UnityEngine.EventSystems;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 触屏的转镜头区域：铺满屏幕、在触屏控件最下面，从这里开始的拖动都用来转镜头。
    /// 见 docs/modules/input-camera-rendering-quality.md。挂在一张透明、接收射线的 Image 上，**铺满整个屏幕**、放在触屏控件的最下面，
    /// 把手指拖动的像素交给 GameInput.AddTouchLook（下一帧算进 GameInput.Look，按配置的"触屏每毫米多少度"换算）。
    /// 规则只有一条：从摇杆、按钮、别的界面上开始的触摸归它们，其余的都转镜头；几根手指同时拖就都算上（左手推摇杆、右手转镜头可以同时）。
    /// 不用拖动阈值：手指一动就开始转（不然每次滑动开头那一段都丢了，界面的拖动阈值按 SystemSettings 是 2 毫米）。
    /// **按下以后每帧自己读这根手指**（HeldPointer）：界面输入模块看到鼠标、笔的输入时会把触摸的指针去掉，
    /// 只靠拖动事件的话这次拖动就停了。每根按在这里的手指记下（最多 MaxFingers 根），每帧按位置的变化转、抬起就去掉；拿不到设备时照旧靠拖动事件。
    /// 只认左键（触摸都是左键）。
    /// </summary>
    public sealed class TouchLookArea : MonoBehaviour, IPointerDownHandler, IInitializePotentialDragHandler, IDragHandler
    {
        /// <summary>同时记几根手指（Input System 的触屏最多 10 个触摸）。</summary>
        const int MaxFingers = 10;

        struct Finger
        {
            public int PointerId;
            public HeldPointer Held;
            public Vector2 Last;
        }

        readonly Finger[] _fingers = new Finger[MaxFingers];
        int _count;

        /// <summary>到现在一共交给 GameInput 多少像素（测试看）。</summary>
        public Vector2 TotalDelta { get; private set; }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            var held = HeldPointer.From(eventData);
            if (!held.IsTracked) return;
            var finger = new Finger { PointerId = eventData.pointerId, Held = held, Last = eventData.position };
            int index = IndexOf(eventData.pointerId); // 同一个指针又按下：之前那次已经结束了，换成这次
            if (index >= 0) _fingers[index] = finger;
            else if (_count < MaxFingers) _fingers[_count++] = finger;
        }

        public void OnInitializePotentialDrag(PointerEventData eventData) => eventData.useDragThreshold = false;

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left || IndexOf(eventData.pointerId) >= 0) return; // 记下的手指由 Update 读
            Add(eventData.delta);
        }

        void Update()
        {
            for (int i = _count - 1; i >= 0; i--)
            {
                if (_fingers[i].Held.TryRead(out var position))
                {
                    Add(position - _fingers[i].Last);
                    _fingers[i].Last = position;
                }
                else
                {
                    _fingers[i] = _fingers[--_count];
                }
            }
        }

        /// <summary>藏起来时手指都不算了（再显示时还按着的手指照旧靠拖动事件）。</summary>
        void OnDisable()
        {
            System.Array.Clear(_fingers, 0, _count);
            _count = 0;
        }

        int IndexOf(int pointerId)
        {
            for (int i = 0; i < _count; i++)
                if (_fingers[i].PointerId == pointerId) return i;
            return -1;
        }

        void Add(Vector2 delta)
        {
            if (delta == Vector2.zero) return;
            TotalDelta += delta;
            GameInput.AddTouchLook(delta);
        }
    }
}
