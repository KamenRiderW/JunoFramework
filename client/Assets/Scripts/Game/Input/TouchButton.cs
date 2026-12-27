using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.OnScreen;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 触屏控件的按钮：手指按下就按着、抬起才松开，每帧自己看这根手指，不会卡在按下。
    /// 见 docs/modules/input-camera-rendering-quality.md 第 5 节。按下时把 1 写进触屏控件设备的按键（Control Path 填
    /// &lt;TouchControls&gt;/buttonN，玩法动作资源照着绑），手指抬起时写 0。代替 Input System 自带的 OnScreenButton：它只靠界面的抬起事件松开，
    /// 界面输入模块看到鼠标、笔的输入时会把触摸的指针去掉、不发抬起，按钮就卡在按下（这次不松、下次按一下不算）。这里按下以后每帧自己看
    /// 这根手指还按没按着（HeldPointer）。同时只认一根手指：按着的时候第二根手指按在它上面不算。隐藏时松开、清掉手指（再显示时不会自己又按下）。
    /// 只认左键（触摸都是左键）。手指滑出按钮不松开（和 OnScreenButton 一样，抬起才松）。
    /// </summary>
    public sealed class TouchButton : OnScreenControl, IPointerDownHandler, IPointerUpHandler
    {
        const int NoPointer = int.MinValue;

        [InputControl(layout = "Button")]
        [SerializeField] string _controlPath;

        int _pointerId = NoPointer;
        HeldPointer _held;

        protected override string controlPathInternal
        {
            get => _controlPath;
            set => _controlPath = value;
        }

        /// <summary>有手指按着这个按钮（测试看）。</summary>
        public bool IsHeld => _pointerId != NoPointer;

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_pointerId != NoPointer || eventData.button != PointerEventData.InputButton.Left) return;
            _pointerId = eventData.pointerId;
            _held = HeldPointer.From(eventData);
            SendValueToControl(1f);
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (eventData.pointerId == _pointerId && eventData.button == PointerEventData.InputButton.Left) Release();
        }

        void Update()
        {
            if (_pointerId != NoPointer && _held.IsTracked && !_held.TryRead(out _)) Release();
        }

        protected override void OnDisable()
        {
            Release();
            base.OnDisable();
        }

        void Release()
        {
            if (_pointerId == NoPointer) return;
            _pointerId = NoPointer;
            _held = default;
            SendValueToControl(0f);
        }
    }
}
