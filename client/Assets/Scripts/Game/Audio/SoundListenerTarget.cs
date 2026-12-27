using System;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// 听者跟随的标记：挂在哪个物体上，听声音的位置就跟到哪，禁用、销毁时撤销。
    /// 标记组件：启用时让唯一的听者跟到这个物体上（位置跟它、朝向跟主相机），禁用 / 销毁时撤销。它不是 AudioListener。
    /// 有主角的游戏挂在主角头那个高度的子物体上；俯视、策略这类挂在相机看着的地面那一点上；都不挂时听者跟主相机。
    /// 几个同时启用时最后启用的生效，撤销后退回前一个（GameAudio.FollowListener，同一套规则）。
    /// </summary>
    [AddComponentMenu("JunoFramework/Sound Listener Target")]
    [DisallowMultipleComponent]
    public sealed class SoundListenerTarget : MonoBehaviour
    {
        IDisposable _follow;

        void OnEnable() => _follow = GameAudio.FollowListener(transform, destroyCancellationToken);

        void OnDisable()
        {
            _follow?.Dispose();
            _follow = null;
        }
    }
}
