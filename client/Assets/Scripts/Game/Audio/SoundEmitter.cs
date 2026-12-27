using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// 场景、预制体里放的声源：关卡里循环的玩法音效、环境声用它，启用时开始放、禁用时停。
    /// 场景、预制体里不能放 AudioSource（声音规矩），关卡里的循环声音用它。
    /// - 选玩法音效 = 跟着自己的 3D 循环音（GameAudio.PlayLoop(名字, transform, …)）；选环境声 = 2D 的环境声底子（GameAudio.PlayLoop(名字, …)）。
    /// - 启用时开始、禁用 / 销毁时停（淡出）。在场景里的等场景进入以后（SceneEntry.HasEntered：场景的音效表登记了、Loading 隐藏了）才出声；
    ///   场景进入以后才生成的（预制体）马上出声。
    /// - 超了上限、太远时静着，靠近了自己接上（GameAudio 的规则）。
    /// 选中时场景视图里画出最近、最远距离两个球（编辑器代码 SoundEmitterGizmo）。一次性的声音由玩法代码调 GameAudio.Play(名字, 位置 / 物体)。
    /// </summary>
    [AddComponentMenu("JunoFramework/Sound Emitter")]
    [DisallowMultipleComponent]
    public sealed class SoundEmitter : MonoBehaviour
    {
        [Tooltip("要放的声音（音效表里的玩法音效或环境声；循环放）。玩法音效是 3D 的，跟着这个物体；环境声是 2D 的。")]
        [SoundName(SoundKind.Sfx, SoundKind.Ambience)] [SerializeField] string _sound = "";

        [Tooltip("这个声源自己的音量（0–1），再乘音效表里的音量和玩家的音效音量。")]
        [Range(0f, 1f)] [SerializeField] float _volume = 1f;

        SoundLoop _loop;
        CancellationTokenSource _enabled;

        /// <summary>声音名（改了下次启用时生效）。</summary>
        public string Sound
        {
            get => _sound;
            set => _sound = value ?? "";
        }

        /// <summary>音量（0–1，马上生效）。</summary>
        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Mathf.Clamp01(value);
                if (_loop != null) _loop.Volume = _volume;
            }
        }

        /// <summary>正在放的循环音（还没开始、没开成、停了时为 null）。测试和排查用。</summary>
        public SoundLoop Loop => _loop;

        void OnEnable()
        {
            _enabled = new CancellationTokenSource();
            StartWhenSceneEnteredAsync(_enabled.Token).Forget();
        }

        void OnDisable()
        {
            _enabled?.Cancel();
            _enabled?.Dispose();
            _enabled = null;
            _loop?.Stop();
            _loop = null;
        }

        async UniTaskVoid StartWhenSceneEnteredAsync(CancellationToken enabled)
        {
            if (string.IsNullOrEmpty(_sound)) return;
            // 场景加载时（这里是 OnEnable）场景还不算加载完，找不到入口：先等一帧再找（之后照样等到场景进入才出声）。
            if (await UniTask.Yield(PlayerLoopTiming.Update, enabled).SuppressCancellationThrow()) return;
            var entry = SceneEntry.Of(gameObject.scene);
            if (entry != null && !entry.HasEntered)
            {
                bool canceled = await UniTask.WaitUntil(() => entry == null || entry.HasEntered, cancellationToken: enabled).SuppressCancellationThrow();
                if (canceled || entry == null) return;
            }
            if (enabled.IsCancellationRequested) return;
            var kind = GameAudio.KindOf(_sound);
            _loop = kind == SoundKind.Ambience
                ? GameAudio.PlayLoop(_sound, destroyCancellationToken)
                : GameAudio.PlayLoop(_sound, transform, destroyCancellationToken);
            _loop.Volume = _volume;
        }
    }
}
