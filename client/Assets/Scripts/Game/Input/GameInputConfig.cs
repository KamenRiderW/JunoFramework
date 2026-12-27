using UnityEngine;
using UnityEngine.InputSystem;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 玩法输入的配置资源：按键绑定、转镜头的灵敏度、开不开多指触控。
    /// 按键绑定在输入动作资源里。多指触控是第 21 项。资源在 Assets/Data/Input/GameInput.asset（key Input/GameInput，
    /// Common 分组，能热更），第一次进场景前由 SceneLoader 交给 GameInput 加载、常驻。改按键、加动作只改资源（加动作时热更代码按名字取），不用发新包。
    /// </summary>
    [CreateAssetMenu(menuName = "JunoFramework/Input/Game Input Config", fileName = "GameInput")]
    public sealed class GameInputConfig : ScriptableObject
    {
        [Tooltip("玩法的输入动作资源（.inputactions）。玩法动作都在 Gameplay Map 那一组里。")]
        [SerializeField] InputActionAsset _actions;

        [Tooltip("玩法动作所在的 Action Map 名字。")]
        [SerializeField] string _gameplayMap = "Gameplay";

        [Tooltip("挡住玩法输入（GameInput.Block：Loading、暂停、打开窗口、切到后台……）时照样能用的动作。暂停键要在暂停时也能按（按它继续）。")]
        [SerializeField] string[] _unblockedActions = { GameInputActions.Pause };

        [Tooltip("鼠标转镜头：每移动一个像素转多少度（x 水平、y 竖直）。")]
        [SerializeField] Vector2 _mouseDegreesPerPixel = new Vector2(0.15f, 0.1f);

        [Tooltip("手柄右摇杆推到底时每秒转多少度（x 水平、y 竖直）。")]
        [SerializeField] Vector2 _stickDegreesPerSecond = new Vector2(180f, 120f);

        [Tooltip("触屏拖动转镜头：手指每移动一毫米转多少度（x 水平、y 竖直；按屏幕 DPI 换算，拿不到 DPI 时按 160 dpi）。")]
        [SerializeField] Vector2 _touchDegreesPerMillimeter = new Vector2(2.5f, 1.8f);

        [Tooltip("竖直方向反过来（往上推 = 往下看）。以后放进设置界面。")]
        [SerializeField] bool _invertLookY;

        [Tooltip("多指触控。关掉就是单指：第一根手指按着时，后来按下的手指从按下到抬起整段丢掉，界面、触屏控件、玩法都只看到一根。" +
                 "玩法要摇杆、按钮、转镜头同时用就开着；代码也能临时要求单指（GameInput.RequireSingleTouch）。")]
        [SerializeField] bool _multiTouch = true;

        public InputActionAsset Actions => _actions;
        public string GameplayMap => _gameplayMap;
        public string[] UnblockedActions => _unblockedActions;
        public Vector2 MouseDegreesPerPixel => _mouseDegreesPerPixel;
        public Vector2 StickDegreesPerSecond => _stickDegreesPerSecond;
        public Vector2 TouchDegreesPerMillimeter => _touchDegreesPerMillimeter;
        public bool InvertLookY => _invertLookY;
        public bool MultiTouch => _multiTouch;
    }
}
