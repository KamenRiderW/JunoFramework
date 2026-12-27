using System;
using System.Threading;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// 循环音的句柄：GameAudio.PlayLoop 返回它，绑着生命周期，结束时自动停。
    /// 循环的玩法音效（3D，在某个位置或跟着某个物体）和环境声（2D）都用它。
    /// - 开的时候必须绑定生命周期，结束时自动停；跟着的物体没了也停。Stop / Dispose 提前停（默认按 SystemSettings 的时长淡出）。
    /// - 同一条声音、同一类的循环音超了上限时，只有最响的几个出声，其余静着（IsActive 仍为 true、IsAudible 为 false，不占声音源），
    ///   靠近了（或别的停了）自己接上，从该到的位置接着放。WebGL 上解锁之前也是静着的。
    /// - 玩法暂停时跟着停、恢复后接着放；撤掉音效表时停（IsActive 变 false）。
    /// 没开成（名字找不到、类别不对、生命周期已经结束）时返回的句柄 IsActive 一开始就是 false，原因在 GameAudio.LastSkipReason。仅限主线程。
    /// </summary>
    public sealed class SoundLoop : IDisposable
    {
        internal SoundTable Table;
        internal SoundTable.Entry Entry;
        internal AudioClip Clip;
        internal bool Spatial;
        internal Transform Follow;
        internal bool Follows;
        internal Vector3 Pos;
        internal float Pitch = 1f;
        internal float Elapsed;
        internal float StartedAt;
        internal bool Active;
        internal bool EverAudible;
        internal float Fade;
        internal bool FadingOut;
        internal bool Stopping;
        internal float StopFadeSpeed;
        internal float Audibility;
        internal float Score;
        internal bool Wanted;
        internal GameAudio.LoopSlot Slot;
        internal CancellationTokenRegistration Lifetime;

        float _volume = 1f;

        internal SoundLoop()
        {
        }

        /// <summary>音效表里的名字（没开成时为 null）。</summary>
        public string Name => Entry?.Name;

        /// <summary>还在：没停、没被撤表、生命周期没结束（可能正静着，见 IsAudible）。</summary>
        public bool IsActive => Active;

        /// <summary>正在出声（有声音源、不在淡出）。超了上限、太远、WebGL 没解锁时为 false。</summary>
        public bool IsAudible => Active && Slot != null && !FadingOut && !Stopping;

        /// <summary>是 3D 的（玩法音效）；环境声为 false。</summary>
        public bool IsSpatial => Spatial;

        /// <summary>跟着某个物体（PlayLoop(名字, 物体, …)）；给 Position 赋值后不再跟。</summary>
        public bool IsFollowing => Follows;

        /// <summary>这一个的音量（0–1），再乘音效表里的音量和玩家的音效音量；也算进"谁更响"。比如引擎声随速度变。</summary>
        public float Volume
        {
            get => _volume;
            set => _volume = Mathf.Clamp01(float.IsNaN(value) ? 0f : value);
        }

        /// <summary>3D 的位置。跟着物体的读到物体的位置；赋值后停在这个位置、不再跟。环境声没有位置（赋值不起作用）。</summary>
        public Vector3 Position
        {
            get => Follows && Follow != null ? Follow.position : Pos;
            set
            {
                Pos = value;
                Follows = false;
                Follow = null;
            }
        }

        /// <summary>正在用的声音源（静着时为 null）。测试和排查用，不要拿来改。</summary>
        public AudioSource Source => Slot?.Source;

        /// <summary>停掉（fadeSeconds &lt; 0 用 SystemSettings 的循环音淡入淡出时长，0 立刻停）。停过的再调什么都不做。</summary>
        public void Stop(float fadeSeconds = -1f) => GameAudio.StopLoop(this, fadeSeconds);

        /// <summary>等于 Stop()（默认淡出）。</summary>
        public void Dispose() => Stop();
    }
}
