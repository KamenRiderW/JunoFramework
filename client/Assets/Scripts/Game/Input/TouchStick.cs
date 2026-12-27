using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.OnScreen;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 触屏的固定位置摇杆：底盘不动，从摇杆上开始的触摸才控制它，推的方向交给玩法的移动。
    /// 见 docs/modules/input-camera-rendering-quality.md。**固定位置**，底盘待在预制体摆好的地方不动。只有从摇杆上开始的触摸控制它
    /// （以底盘中心为圆心、底盘半径 × HitScale 的圆，默认 1.25 倍：手指按偏一点也算；圆外的触摸落到下面的转镜头区域）。按住以后手指拖出底盘
    /// 也继续控制，摇杆头跟着手指、离底盘中心最多 Radius（界面单位），把（偏移 / Radius）写进触屏控件设备的摇杆（默认 &lt;TouchControls&gt;/stick
    /// → 玩法动作 Move）。松手、隐藏时摇杆头回中心、值回到零。同时只认一根手指（按着的时候第二根手指按在摇杆上不算它的，落到转镜头区域）。
    /// 位置、大小以后由玩家在设置界面里改（游戏层待做）。不用 Input System 自带的 OnScreenStick：它按整张画布的坐标摆自己（放进安全区节点、
    /// 贴着角落时位置会错）。挂在一块接收射线的透明区域上（这块区域比圆大也没关系，圆外的点由 IsRaycastLocationValid 放过去）。
    /// 不用拖动阈值：手指一动摇杆头就跟上（不然要拖过界面的拖动阈值才开始跟）。
    /// **按下以后每帧自己读这根手指**（HeldPointer）：界面输入模块看到鼠标、笔的输入时会把触摸的指针去掉、不发抬起，
    /// 只靠界面事件的话摇杆会一直按着（角色一直走）。界面事件只用来判断"从摇杆上开始"；拿不到设备时照旧靠拖动、抬起事件。只认左键（触摸都是左键）。
    /// </summary>
    public sealed class TouchStick : OnScreenControl, IPointerDownHandler, IInitializePotentialDragHandler, IDragHandler, IPointerUpHandler, ICanvasRaycastFilter
    {
        const int NoPointer = int.MinValue;

        [InputControl(layout = "Vector2")]
        [SerializeField] string _controlPath = "<" + TouchControlsDevice.LayoutName + ">/stick";

        [Tooltip("底盘（这块区域的子节点，固定不动）：触摸范围和摇杆头都以它的中心为准。")]
        [SerializeField] RectTransform _base;

        [Tooltip("摇杆头（底盘的子节点，锚点在底盘中心）：跟着手指，离中心最多 Radius。")]
        [SerializeField] RectTransform _knob;

        [Tooltip("摇杆头离底盘中心最远多少（界面单位）：拖到这么远就是满值。")]
        [SerializeField] float _radius = 100f;

        [Tooltip("触摸范围：底盘半径的几倍（圆的）。比看得到的底盘稍大，手指按偏一点也算按到摇杆；圆外的触摸转镜头。")]
        [Min(0.1f)] [SerializeField] float _hitScale = 1.25f;

        int _pointerId = NoPointer;
        HeldPointer _held;

        protected override string controlPathInternal
        {
            get => _controlPath;
            set => _controlPath = value;
        }

        /// <summary>有手指按着摇杆。</summary>
        public bool IsHeld => _pointerId != NoPointer;

        /// <summary>摇杆现在的值（-1 … 1，测试、开发者面板看）。</summary>
        public Vector2 Value { get; private set; }

        public float Radius => _radius;

        /// <summary>底盘（固定不动；测试看它的位置）。</summary>
        public RectTransform Base => _base != null ? _base : (RectTransform)transform;

        /// <summary>触摸范围的半径（界面单位，底盘半径 × HitScale）。</summary>
        public float HitRadius => Mathf.Min(Base.rect.width, Base.rect.height) * 0.5f * _hitScale;

        /// <summary>界面的射线检测问"这一点算不算我的"：没按着时，在触摸范围的圆里才算；按着时都不算（第二根手指落到转镜头区域）。</summary>
        public bool IsRaycastLocationValid(Vector2 screenPoint, Camera eventCamera)
        {
            if (_pointerId != NoPointer) return false;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(Base, screenPoint, eventCamera, out var local)) return false;
            return (local - Base.rect.center).sqrMagnitude <= HitRadius * HitRadius;
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_pointerId != NoPointer || eventData.button != PointerEventData.InputButton.Left) return;
            _pointerId = eventData.pointerId;
            _held = HeldPointer.From(eventData);
            MoveTo(eventData.position);
        }

        public void OnInitializePotentialDrag(PointerEventData eventData) => eventData.useDragThreshold = false;

        /// <summary>拖动归摇杆（不往上传）；拿得到设备时由 Update 跟手指，这里只在拿不到时用。</summary>
        public void OnDrag(PointerEventData eventData)
        {
            if (eventData.pointerId == _pointerId && eventData.button == PointerEventData.InputButton.Left && !_held.IsTracked) MoveTo(eventData.position);
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (eventData.pointerId == _pointerId && eventData.button == PointerEventData.InputButton.Left) Release();
        }

        void Update()
        {
            if (_pointerId == NoPointer || !_held.IsTracked) return;
            if (_held.TryRead(out var position)) MoveTo(position);
            else Release();
        }

        protected override void OnDisable()
        {
            Release();
            base.OnDisable();
        }

        void MoveTo(Vector2 screenPosition)
        {
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(Base, screenPosition, _held.Camera, out var local)) return;
            var offset = Vector2.ClampMagnitude(local - Base.rect.center, _radius);
            if (_knob != null) _knob.anchoredPosition = offset;
            Send(_radius > 0f ? offset / _radius : Vector2.zero);
        }

        void Release()
        {
            _pointerId = NoPointer;
            _held = default;
            if (_knob != null) _knob.anchoredPosition = Vector2.zero;
            Send(Vector2.zero);
        }

        /// <summary>值变了才发（每帧跟手指时手指没动就不发）。</summary>
        void Send(Vector2 value)
        {
            if (value == Value) return;
            Value = value;
            if (control != null) SendValueToControl(value);
        }
    }
}
