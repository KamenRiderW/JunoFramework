using JunoFramework.Game.Input;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 Input 组用的探针：抢在界面的事件系统之前读"按下"，看这时新的触摸按在界面上也认得出来。
    /// 在 EventSystem 之前读 GameInput.TryGetPointerDown（执行顺序 -30000；GameInput 的运行器是 -31000，
    /// EventSystem 是默认的 0），测"调用方比 EventSystem 先跑时，新的触摸按在界面上也认得出来"。记下第一次读到的按下，Clear 后再记。
    /// </summary>
    [DefaultExecutionOrder(-30000)]
    public sealed class InputSmokeProbe : MonoBehaviour
    {
        public bool Down { get; private set; }
        public Vector2 Position { get; private set; }
        public bool OverUi { get; private set; }

        public void Clear() => Down = false;

        void Update()
        {
            if (Down || !GameInput.TryGetPointerDown(out var position, out bool overUi)) return;
            Down = true;
            Position = position;
            OverUi = overUi;
        }
    }
}
