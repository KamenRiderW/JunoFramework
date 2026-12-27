using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 玩法使用的相机 rig 接口：跟随目标、开关、震屏。玩法代码只认它，不引用 Cinemachine。
    /// 实现放在随包的 <see cref="ThirdPersonCameraRig"/>（Cinemachine 3）；玩法场景入口在生成玩家以后调 <see cref="SetTarget"/>。
    /// </summary>
    public interface ICameraRig
    {
        /// <summary>跟随这个目标（玩家的相机目标点）；null = 停止跟随。</summary>
        void SetTarget(Transform target);

        /// <summary>打开 / 关掉这台虚拟相机（关掉时相机由 CinemachineBrain 交给别的相机或基础相机）。</summary>
        void SetEnabled(bool enabled);

        /// <summary>震一下屏（力量按实现解释，默认用于轻微反馈）。没有震屏实现时什么也不做。</summary>
        void Shake(float force);

        /// <summary>震一下屏，并指定持续秒数（原版玩家受击 0.05/0.4 s、打中 Chomper 0.06/0.1 s）；≤ 0 = 用实现自己的默认时长。</summary>
        void Shake(float force, float durationSeconds);

        /// <summary>马上停掉正在震的屏（暂停/死亡时用，避免暂停期间镜头停在偏移上）。没有震屏实现时什么也不做。</summary>
        void StopShake();
    }
}
