using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// Loading 画面的样子：背景、3D 展示、粒子、美术图这些，有随包的保底版和能热更的远程版两份。
    /// 它是 Loading 的表现层，挂在表现预制体的根节点上。两份是：
    /// 随包保底版（LoadingScreen 预制体里的 DefaultView，保持简单）和远程版（UI/LoadingView，UI_Loading 组，可以热更）。
    /// 进度条、提示和按钮这些功能部分不在这里，始终是 LoadingScreen 随包的那一份。
    /// 放进 Loading 后由 LoadingScreen 整理：画布下面的东西放 LoadingUI 层、走 UI 相机（排序在 Loading 界面之下）；
    /// 其余（模型、粒子、灯）放 LoadingStage 层，由 Loading 相机渲染；灯只照 LoadingStage 层。
    /// 不要依赖场景的灯光：Loading 显示时场景可能已经卸载了。环境光来自当前的活动场景。
    /// </summary>
    public sealed class LoadingView : MonoBehaviour
    {
        [Tooltip("Loading 相机的位置和朝向；为空时相机放在展示台前方 10 米、朝向展示台。")]
        [SerializeField] Transform _cameraAnchor;

        [Tooltip("Loading 相机在设计宽高比（GameScreen.DesignAspect：竖屏 9:16、横屏 16:9）下的竖直视角（度）。别的宽高比由 CameraFit 保证这个视野完整显示。")]
        [SerializeField] float _fieldOfView = 40f;

        [Tooltip("Loading 相机的清屏颜色（整个画面的底色）。")]
        [SerializeField] Color _background = new Color(0.06f, 0.07f, 0.09f, 1f);

        public Transform CameraAnchor => _cameraAnchor;
        public float FieldOfView => _fieldOfView;
        public Color Background => _background;
    }
}
