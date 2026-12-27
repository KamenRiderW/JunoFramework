using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// GameScreen 的运行器：每帧开头核对一次屏幕，转屏、改窗口大小、安全区变了就重算并通知。
    /// 常驻，GameScreen 在第一个场景加载前创建它。核对的还有 SystemSettings 的值，变了就重算并发布 ScreenChangedEvent；原生手机上核对自动旋转的设置。排在 GameTimeRunner 之后、其他脚本之前，
    /// 这一帧里别的组件（UiScreenFit、SafeAreaFitter、CameraFit、UiManager）读到的都是新值。
    /// </summary>
    [DefaultExecutionOrder(-31000)]
    sealed class GameScreenRunner : MonoBehaviour
    {
        void Update()
        {
            GameScreen.Refresh();
            GameScreen.Watch();
        }
    }
}
