using Unity.Cinemachine;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 第三人称相机 rig（Cinemachine 3）：跟随玩家相机目标点，环绕/转镜头走 GameInput。
    /// 被环境挡住时由同一物体上的 CinemachineDeoccluder 拉近；场景的主相机上挂 CinemachineBrain + CameraFit。
    /// 相机留在随包的 JunoFramework.Game，玩法只认 <see cref="ICameraRig"/>。
    /// 暂停时镜头不动：暂停走 GameTime（timeScale = 0，Cinemachine 用缩放时间）且 GameInput.Block 让 Look 读到 0；
    /// 这个组件不另外关虚拟相机，避免恢复时镜头跳一下。
    /// 场景里只放一台主相机（MainCamera tag + CameraFit）；这个物体只是 CinemachineCamera，没有 Camera 组件。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ThirdPersonCameraRig : MonoBehaviour, ICameraRig
    {
        [Tooltip("场景里的 CinemachineCamera；空 = 同一物体上的那个。")]
        [SerializeField] CinemachineCamera _camera;

        [Tooltip("震屏用的脉冲源（可选）；空 = 震屏什么也不做。")]
        [SerializeField] CinemachineImpulseSource _impulse;

        /// <summary>震过几次（证据/调试看；暂停/死亡被叫停的不算）。</summary>
        public int Shakes { get; private set; }

        /// <summary>场景里的虚拟相机（同一物体上的那个）。</summary>
        public CinemachineCamera Camera => _camera != null ? _camera : _camera = GetComponent<CinemachineCamera>();

        /// <summary>虚拟相机现在开着（Brain 会用优先级最高的开着的那台）。</summary>
        public bool IsEnabled => Camera != null && Camera.enabled;

        /// <summary>现在的跟随目标（玩家相机目标点）；还没设置时为 null。</summary>
        public Transform Target => Camera != null ? Camera.Target.TrackingTarget : null;

        public void SetTarget(Transform target)
        {
            var camera = Camera;
            if (camera == null) return;
            camera.Target.TrackingTarget = target;
            // 换了目标以后从当前位置重新算镜头，不从上一个目标的方向插值过来（生成玩家时目标从 null 变成玩家）。
            camera.PreviousStateIsValid = false;
        }

        public void SetEnabled(bool enabled)
        {
            var camera = Camera;
            if (camera != null) camera.enabled = enabled;
        }

        public void Shake(float force) => Shake(force, -1f);

        public void Shake(float force, float durationSeconds)
        {
            if (_impulse == null || force <= 0f) return;
            // 原版 CameraShake 的时长是每次调用传的（玩家受击 0.4 s、打中 Chomper 0.1 s）；
            // Cinemachine 3 的时长在脉冲定义上，生成前改一下（只有一个相机，跟着调用走）。
            if (durationSeconds > 0f) _impulse.ImpulseDefinition.ImpulseDuration = durationSeconds;
            _impulse.GenerateImpulseWithForce(force);
            Shakes++;
        }

        public void StopShake()
        {
            // Cinemachine 的脉冲按缩放时间推进：暂停时信号冻在半路，镜头会停在偏移上；暂停/死亡时清掉。
            CinemachineImpulseManager.Instance.Clear();
        }
    }
}
