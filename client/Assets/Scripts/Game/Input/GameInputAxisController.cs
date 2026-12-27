using System;
using Unity.Cinemachine;
using UnityEngine;

namespace JunoFramework.Game.Input
{
    /// <summary>
    /// Cinemachine 虚拟相机的镜头输入改从 GameInput 读，挡住玩法输入时镜头跟着停，触屏也能转镜头。
    /// 代替 Cinemachine 自带的 CinemachineInputAxisController（它直接读 Input System 的动作，
    /// 绕过 GameInput——挡住玩法输入时镜头不会停，触屏的转镜头区域也转不了）。
    /// 挂在 CinemachineCamera 上，自动找到要输入的轴（环绕跟随的 Look Orbit X / Y、PanTilt 的 Look X / Y 这些），每个轴选读 GameInput.Look 的哪个分量、乘多少。
    /// GameInput.Look 已经是"这一帧转多少度"（鼠标、手柄、触屏的灵敏度和反转 Y 在输入配置里），挡住玩法输入时为 0，镜头跟着停。
    /// 默认（加组件、新出现的轴时）：名字带 Look 的水平轴读 Look.x（×1）、竖直轴读 Look.y（×-1：往上看 = 竖直角变小）；别的轴（缩放这些）不读。
    /// 加减速和水平轴上限按原版 CameraRig FreeLook：X 轴 0.2/0.05 s、500 度/秒，Y 轴 0.5/0.1 s；在 Inspector 里还能改。
    /// **始终不受 timeScale 影响**（GameInput.Look 本来就按不受缩放的时间算）：Inspector 里从基类继承来的 Ignore Time Scale 勾不勾都一样，不读它。
    /// </summary>
    [AddComponentMenu("JunoFramework/Game Input Axis Controller")]
    public sealed class GameInputAxisController : InputAxisControllerBase<GameInputAxisController.Reader>
    {
        /// <summary>轴读 GameInput 的哪个值。</summary>
        public enum LookSource
        {
            None,
            /// <summary>GameInput.Look.x：往右转的度数。</summary>
            LookX,
            /// <summary>GameInput.Look.y：往上转的度数。</summary>
            LookY,
        }

        /// <summary>一个轴的读法。</summary>
        [Serializable]
        public sealed class Reader : IInputAxisReader
        {
            [Tooltip("读 GameInput.Look 的哪个分量（这一帧转多少度）。None = 这个轴不受输入。")]
            public LookSource Source;

            [Tooltip("乘多少再加到轴上。负数 = 反过来（竖直轴默认 -1：往上看时竖直角变小）。灵敏度在输入配置里调，这里一般只用 1 / -1。")]
            public float Gain = 1f;

            [Tooltip("最多每秒转多少（度/秒；0 = 不限）。水平轴按原版 CameraRig 的 X 轴 MaxSpeed 500 设。")]
            public float MaxDegreesPerSecond;

            public float GetValue(UnityEngine.Object context, IInputAxisOwner.AxisDescriptor.Hints hint)
            {
                float degrees = Source switch
                {
                    LookSource.LookX => GameInput.Look.x,
                    LookSource.LookY => GameInput.Look.y,
                    _ => 0f,
                };
                // 轴的驱动器把输入当"每秒多少"、乘 deltaTime 再加；GameInput.Look 已经是这一帧的量，先除掉（Update 用同一个 deltaTime）
                float dt = Time.unscaledDeltaTime;
                if (degrees == 0f || dt <= 0f) return 0f;
                float rate = degrees * Gain / dt;
                // 原版 FreeLook 的 X 轴 MaxSpeed 500：快速甩鼠标时角速度有上限（手柄/触屏同样经过这里）。
                return MaxDegreesPerSecond > 0f ? Mathf.Clamp(rate, -MaxDegreesPerSecond, MaxDegreesPerSecond) : rate;
            }
        }

        protected override void InitializeControllerDefaultsForAxis(in IInputAxisOwner.AxisDescriptor axis, Controller controller)
        {
            // 和 Cinemachine 自带控制器的默认一样按轴名认"转镜头"的轴（它的轴名都以 Look 开头），缩放、移动这些不默认接
            bool look = axis.Name != null && axis.Name.Contains("Look");
            controller.Input.Source = !look ? LookSource.None
                : axis.Hint == IInputAxisOwner.AxisDescriptor.Hints.X ? LookSource.LookX
                : axis.Hint == IInputAxisOwner.AxisDescriptor.Hints.Y ? LookSource.LookY
                : LookSource.None;
            controller.Input.Gain = controller.Input.Source == LookSource.LookY ? -1f : 1f;
            // 原版 CameraRig FreeLook 的加减速：X 轴 0.2/0.05 s、Y 轴 0.5/0.1 s；X 轴上限 500 度/秒。
            bool horizontal = controller.Input.Source == LookSource.LookX;
            controller.Driver = horizontal
                ? new DefaultInputAxisDriver { AccelTime = 0.2f, DecelTime = 0.05f }
                : new DefaultInputAxisDriver { AccelTime = 0.5f, DecelTime = 0.1f };
            controller.Input.MaxDegreesPerSecond = horizontal ? 500f : 0f;
        }

        void Update()
        {
            // 固定用不受缩放的时间（不看基类的 IgnoreTimeScale）：和 Reader.GetValue 里除掉的是同一个 deltaTime
            if (Application.isPlaying) UpdateControllers(Time.unscaledDeltaTime);
        }
    }
}
