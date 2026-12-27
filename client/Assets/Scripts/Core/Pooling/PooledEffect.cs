using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Core.Pooling
{
    /// <summary>
    /// 池化的特效用：每次从池里取出时重置粒子、拖尾、动画，还能在粒子播完后自动放回池里。
    /// 带动画的对象也能用。取出时把自己和子物体上的粒子、拖尾、Animator 重置到初始状态
    /// （粒子清空后从头播放，拖尾清空，动画回到默认状态的第 0 帧）。勾选 Release When Particles Finish 时，
    /// 粒子全部播完（含子粒子系统）后自动归还给池，适合命中火花这类一次性特效（粒子系统不能是 Looping，否则永远播不完）。
    /// 根粒子都不是 Play On Awake 时不会自动归还（没有真正启动的粒子可等），第一次取出打一条 [Pool] 警告；
    /// 这种特效要在 OnSpawn 里自己播放，或者不勾自动归还。
    /// 组件在第一次激活时缓存。只处理这三类组件；刚体速度、自己的状态仍在自己的 IPoolable 里重置。
    /// 只对从 PrefabPool 取出的实例起作用。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PooledEffect : MonoBehaviour, IPoolable
    {
        [Tooltip("粒子全部播完后自动归还给池（一次性特效用；粒子系统不能是 Looping）")]
        [SerializeField] bool _releaseWhenParticlesFinish;

        ParticleSystem[] _rootParticles;
        ParticleSystem[] _startedRoots;
        int _startedCount;
        TrailRenderer[] _trails;
        Animator[] _animators;
        PooledInstance _instance;
        bool _waitingForParticles;
        bool _warnedNoPlayOnAwake;

        public bool ReleaseWhenParticlesFinish
        {
            get => _releaseWhenParticlesFinish;
            set => _releaseWhenParticlesFinish = value;
        }

        void Awake() => Cache();

        public void OnSpawn()
        {
            if (_trails == null) Cache();

            // 只重启根粒子系统（Play(true) 连子系统一起），子发射器由它的父系统驱动，不能单独播放。
            // 不是 Play On Awake 的系统保持作者的意图，只清空、不播放；记下这次真正启动的，播完判断只看它们。
            int started = 0;
            foreach (var ps in _rootParticles)
            {
                ps.Clear(true);
                if (!ps.main.playOnAwake) continue;
                ps.Play(true);
                _startedRoots[started++] = ps;
            }
            _startedCount = started;
            foreach (var trail in _trails) trail.Clear();
            foreach (var animator in _animators)
            {
                animator.Rebind();
                animator.Update(0f);
            }

            // 勾了自动归还、但根粒子一个都没启动：实际什么都播放不了，不能按"播完了"立刻归还
            // （否则第一帧检查时没有活着的粒子，特效一闪都看不到就被收回）。这种效果应该在 OnSpawn 里自己播放，
            // 或者不该勾自动归还；只提醒一次，之后一直留在活动列表里，不会自动回池。
            if (_releaseWhenParticlesFinish && _rootParticles.Length > 0 && started == 0 && !_warnedNoPlayOnAwake)
            {
                _warnedNoPlayOnAwake = true;
                GameLog.Warn($"[Pool] '{name}' has Release When Particles Finish but none of its root ParticleSystems is Play On Awake, so it would return before playing; it stays active. Play it in OnSpawn or enable Play On Awake.", this);
            }
            _waitingForParticles = _releaseWhenParticlesFinish && started > 0;
        }

        public void OnDespawn() => _waitingForParticles = false;

        void LateUpdate()
        {
            if (!_waitingForParticles) return;
            for (int i = 0; i < _startedCount; i++)
                if (_startedRoots[i].IsAlive(true)) return;

            _waitingForParticles = false;
            if (_instance == null) _instance = GetComponent<PooledInstance>();
            if (_instance != null) _instance.Release();
            else GameLog.Warn($"[Pool] '{name}' has Release When Particles Finish but did not come from a PrefabPool; nothing to release to.", this);
        }

        void Cache()
        {
            var all = GetComponentsInChildren<ParticleSystem>(true);
            var roots = new System.Collections.Generic.List<ParticleSystem>(all.Length);
            foreach (var ps in all)
            {
                // 父物体上还有粒子系统的是子系统（由根系统的 Play(true) / IsAlive(true) 一起处理）。
                var parent = ps.transform.parent;
                if (parent == null || parent.GetComponentInParent<ParticleSystem>(true) == null) roots.Add(ps);
            }
            _rootParticles = roots.ToArray();
            _startedRoots = new ParticleSystem[_rootParticles.Length];
            _trails = GetComponentsInChildren<TrailRenderer>(true);
            _animators = GetComponentsInChildren<Animator>(true);
            _instance = GetComponent<PooledInstance>();
        }
    }
}
