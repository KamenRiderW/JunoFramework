using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 界面缩放：挂在界面的根画布上，按屏幕把设计区完整放进安全区，屏幕变了跟着变。
    /// 挂在游戏界面的根画布上、CanvasScaler 旁边；附加组件，运行时按"设计区完整放进这块画布里的安全区"
    /// 算缩放（GameScreen.UiScaleFor：竖屏模式设计区 720×1280，横屏 1280×720），屏幕多出来的地方露背景；转屏、改窗口大小、安全区变化时跟着变。
    /// 走 UI 相机的画布的像素区域就是 GameScreen 的画面区域（竖屏模式在平板、电脑上是中间的竖条）。
    /// 预制体里 CanvasScaler 设成 Scale With Screen Size + 设计区 + Expand（编辑时的预览和运行时几乎一样，只差安全区）；运行时这里把它改成固定缩放、
    /// 填算好的值。出包前检查（界面适配规矩）要求游戏界面的根画布都挂它；菜单 JunoFramework/资源/整理屏幕适配设置 会自动补上。
    /// </summary>
    [RequireComponent(typeof(Canvas), typeof(CanvasScaler))]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-100)] // 在 CanvasScaler.Update 之前，同一帧生效
    public sealed class UiScreenFit : MonoBehaviour
    {
        Canvas _canvas;
        CanvasScaler _scaler;
        int _version = -1;
        Rect _pixelRect;

        /// <summary>现在用的缩放（测试用）。</summary>
        public float AppliedScale { get; private set; }

        void Awake()
        {
            _canvas = GetComponent<Canvas>();
            _scaler = GetComponent<CanvasScaler>();
        }

        void OnEnable() => Apply(true);

        void Update() => Apply(false);

        /// <summary>按现在的屏幕套用（force：不管有没有变化）。嵌套的画布跟着根画布走，什么也不做。</summary>
        public void Apply(bool force)
        {
            if (_canvas == null) Awake();
            if (!_canvas.isRootCanvas) return;
            var rect = _canvas.pixelRect;
            if (!force && _version == GameScreen.Version && rect == _pixelRect) return;
            _version = GameScreen.Version;
            _pixelRect = rect;
            AppliedScale = GameScreen.UiScaleFor(rect);
            _scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            _scaler.scaleFactor = AppliedScale;
            _canvas.scaleFactor = AppliedScale;
        }
    }
}
