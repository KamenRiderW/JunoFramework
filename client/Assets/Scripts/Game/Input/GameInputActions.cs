using System;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// 标在"放动作名常量的静态类"上：出包前的输入规矩用反射找出这些类里的 const string，查每个名字都是输入动作资源
    /// （GameInputConfig 的 Gameplay 那一组）里的动作。热更代码给新动作写常量时，也放进标了它的类里。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class InputActionNamesAttribute : Attribute
    {
    }

    /// <summary>
    /// 框架预先放好的玩法动作名：移动、转镜头、跳、攻击、交互、暂停这几个动作的名字常量。
    /// 是 3D Game Kit 用得到的这几个，GameInput 的 Move、Look、JumpPressed 等属性读的就是它们；
    /// 别的动作按名字取（GameInput.WasPressed(名字) 等），名字写成常量、放进标了 [InputActionNames] 的类里。
    /// </summary>
    [InputActionNames]
    public static class GameInputActions
    {
        /// <summary>移动（二维：x 左右、y 前后，长度不超过 1）。</summary>
        public const string Move = "Move";

        /// <summary>转镜头（二维）。GameInput.Look 已经换算成这一帧转多少度；鼠标移动就转（玩法里配合光标锁定）。</summary>
        public const string Look = "Look";

        public const string Jump = "Jump";
        public const string Attack = "Attack";
        public const string Interact = "Interact";

        /// <summary>暂停 / 继续（手柄的 Start 键等）。不受"挡住玩法输入"影响。返回键不在这里（GameInput.BackPressed）。</summary>
        public const string Pause = "Pause";
    }
}
