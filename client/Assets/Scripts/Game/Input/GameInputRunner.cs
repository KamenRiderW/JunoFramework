using UnityEngine;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// GameInput 的运行器：每帧开头在别的脚本之前结算这一帧的输入，切到后台时挡住玩法输入。
    /// 常驻，GameInput 在第一个场景加载前创建它。每帧开头结一次这一帧的输入（在别的脚本的 Update 之前），
    /// 包里切到后台 / 失去焦点时挡住玩法输入、回来时放开（Editor 经常失焦，不挡）。
    /// </summary>
    [DefaultExecutionOrder(-31000)]
    sealed class GameInputRunner : MonoBehaviour
    {
        void Update() => GameInput.Tick();

#if !UNITY_EDITOR
        void OnApplicationPause(bool paused) => GameInput.SetBackground(paused, destroyCancellationToken);

        void OnApplicationFocus(bool focus) => GameInput.SetBackground(!focus, destroyCancellationToken);
#endif
    }
}
