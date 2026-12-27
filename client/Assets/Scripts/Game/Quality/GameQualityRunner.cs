using UnityEngine;

namespace JunoFramework.Game.Quality
{
    /// <summary>
    /// GameQuality 的运行器：每帧开头和结尾各核对一次画质等级，被别处改掉的改回。
    /// 常驻，GameQuality 在第一个场景加载前创建它。核对的是 Quality 等级，被绕过入口改掉的改回。
    /// 排在 GameTimeRunner 之前：改回等级后马上让 GameTime 重新设垂直同步，GameTime 的核对就不会再报一次"垂直同步被改了"。
    /// </summary>
    [DefaultExecutionOrder(-32100)]
    sealed class GameQualityRunner : MonoBehaviour
    {
        void Update() => GameQuality.Watch();

        void LateUpdate() => GameQuality.Watch();
    }
}
