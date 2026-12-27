using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 触屏控件：左下摇杆、右下按钮，其余地方拖动转镜头，玩法场景里有触屏时自动显示。
    /// 见 docs/modules/input-camera-rendering-quality.md。左下摇杆（TouchStick：固定位置，从它上面开始的触摸才控制它）、右下按钮（TouchButton）、
    /// 其余地方拖动转镜头（TouchLookArea：铺满屏幕、在最下面）。摇杆、按钮写进触屏控件设备（TouchControlsDevice，&lt;TouchControls&gt;/…），玩法动作资源照着绑。
    /// 预制体 key UI/TouchControls（UI_Common 分组），放在操作层（UiLayer.Controls：场景自己的界面、窗口都盖在它上面，先收到点击）。
    /// 要它的玩法场景进场景时打开（GameplayEntry.UsesTouchControls），切场景时 UI 系统关掉。
    /// GameInput.WantsTouchControls（触屏设备，或开发者面板设成 On）而且玩法输入没被挡住时显示内容，别的时候藏起来（摇杆、按钮随之松开）；每帧判断，
    /// 所以开发者面板切 Auto / On / Off、打开窗口、暂停都马上生效。不挡玩法输入、不处理返回键。
    /// </summary>
    public sealed class TouchControlsPanel : UiPanel
    {
        [Tooltip("显示 / 隐藏的内容（摇杆、按钮、转镜头区域的父节点）。根节点一直开着，好每帧判断。")]
        [SerializeField] GameObject _content;

        [SerializeField] TouchStick _stick;
        [SerializeField] TouchLookArea _lookArea;

        public override UiLayer Layer => UiLayer.Controls;
        public override bool HandlesBack => false;
        public override bool BlocksGameplayInput => false;

        /// <summary>内容正显示着。</summary>
        public bool IsShowing => _content != null && _content.activeSelf;

        public TouchStick Stick => _stick;
        public TouchLookArea LookArea => _lookArea;

        protected internal override void OnOpen(object args) => Refresh();

        void Update() => Refresh();

        void Refresh()
        {
            if (_content == null) return;
            bool show = GameInput.WantsTouchControls && !GameInput.IsBlocked;
            if (_content.activeSelf != show) _content.SetActive(show);
        }
    }
}
