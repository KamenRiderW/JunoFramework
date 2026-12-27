using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.Core.Pooling
{
    /// <summary>
    /// 一个预制体的对象池：用完的物体收起来下次再用，池子挂在作用域上，比预制体先销毁。
    /// 生命周期挂在 AssetScope 上：作用域按倒序释放，池先于 Prefab 句柄被销毁，
    /// 所以不会出现"实例还在、Prefab 资源已卸载"。Dispose 会销毁所有实例，包括还在使用中的。
    /// 仅限主线程使用。
    /// </summary>
    public sealed class PrefabPool : IDisposable
    {
        readonly GameObject _prefab;
        readonly string _key;
        readonly int _maxInactive;
        readonly Transform _root;
        readonly bool _isRect;
        readonly Vector3 _defaultLocalPosition;
        readonly Quaternion _defaultLocalRotation;
        readonly Vector3 _defaultLocalScale;
        readonly List<PooledInstance> _inactive = new List<PooledInstance>();
        readonly HashSet<PooledInstance> _active = new HashSet<PooledInstance>();
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        bool _disposed;

        PrefabPool(GameObject prefab, string key, PoolOptions options)
        {
            _prefab = prefab;
            _key = key;
            _maxInactive = options.MaxInactive;

            var prefabTransform = prefab.transform;
            _isRect = prefabTransform is RectTransform;
            _defaultLocalPosition = prefabTransform.localPosition;
            _defaultLocalRotation = prefabTransform.localRotation;
            _defaultLocalScale = prefabTransform.localScale;

            // 根节点保持停用：在它下面实例化时 Awake / OnEnable 会推迟到第一次激活，预热不会触发任何副作用。
            var rootGo = new GameObject($"Pool_{key}");
            rootGo.SetActive(false);
            _root = rootGo.transform;
        }

        public string Key => _key;
        public bool IsDisposed => _disposed;

        /// <summary>闲置实例挂在这个节点下。销毁后为 null。</summary>
        public Transform Root => _root;

        public int CountActive => _active.Count;

        /// <summary>闲置实例数。会先清掉被外部销毁的实例，所以是准确值。</summary>
        public int CountInactive
        {
            get
            {
                _inactive.RemoveAll(IsDestroyedPredicate); // 缓存的委托：方法组每次调用都会新建一个委托
                return _inactive.Count;
            }
        }

        /// <summary>加载 Prefab、创建池，并登记到作用域（作用域 Dispose 时池会先被销毁）。</summary>
        public static async UniTask<PrefabPool> CreateAsync(AssetScope scope, string key, PoolOptions options = null, CancellationToken ct = default)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            var prefab = await scope.LoadAsync<GameObject>(key, ct);
            var pool = new PrefabPool(prefab, key, options ?? new PoolOptions());
            try
            {
                scope.Register(pool);
            }
            catch
            {
                pool.Dispose();
                throw;
            }
            return pool;
        }

        /// <summary>取一个实例。同步，热路径不 await。Get 会激活实例，无论 Prefab 本身是否处于激活状态。</summary>
        public GameObject Get(Transform parent = null) => Acquire(parent, false, default, default);

        public GameObject Get(Vector3 position, Quaternion rotation, Transform parent = null) => Acquire(parent, true, position, rotation);

        /// <summary>归还实例。重复归还、归还不属于本池的对象都会被拒绝并警告，不会破坏池。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：每个从池里取出的对象都要归还（子弹命中、靶子离场、PooledEffect 播完自动归还），战斗高频时每帧多次；这里是归还的唯一入口。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；PoolSmokeTest.SteadyStateAllocation 量过 1000 次 Get/Release 的堆增长 &lt; 4 KB（含 Acquire），没有单独到方法的字节数。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（IPoolable 的 OnDespawn、警告日志自己的分配另算）。
        /// 复查条件：归还/上限/销毁路径改动时，或性能巡检里战斗段的周期分配变多时，先跑 PoolSmokeTest / PerfTour。
        /// </remarks>
        [AllocCritical]
        public void Release(GameObject instance)
        {
            if (instance == null)
            {
                GameLog.Warn($"[Pool] Release called with a null or destroyed object (pool '{_key}').");
                return;
            }

            var inst = instance.GetComponent<PooledInstance>();
            if (inst == null || inst.Pool != this)
            {
                GameLog.Warn($"[Pool] '{instance.name}' does not belong to pool '{_key}' (or the pool was disposed), Release ignored.", instance);
                return;
            }
            // 正在归还：OnDespawn / OnDisable 里的自归还是 no-op（静默，不算重复归还）。
            if (inst.Releasing) return;
            if (inst.InPool)
            {
                GameLog.Warn($"[Pool] '{instance.name}' was already released to pool '{_key}', ignored.", instance);
                return;
            }

            // 先置状态、摘出活动集，再回调：OnDespawn 里再 Release 会被 Releasing 挡住，
            // 回调期间 IsInPool 已经是 true（契约见 IPoolable 和 docs/modules/assets-and-hot-update.md）。
            inst.InPool = true;
            _active.Remove(inst);

            inst.Releasing = true;
            try
            {
                NotifyDespawn(inst);

                // 先看便宜的 Count（热路径不分配、不扫列表）；看着满了再用 CountInactive 清掉被外部销毁的空项，不按它们占的位子误销毁活的实例。
                if (_maxInactive > 0 && _inactive.Count >= _maxInactive && CountInactive >= _maxInactive)
                {
                    DestroyInstance(inst);
                    return;
                }

                // 停用触发 OnDisable；整段都在 Releasing 里，OnDisable 的自归还同样忽略。
                inst.gameObject.SetActive(false);
                inst.transform.SetParent(_root, false);
                _inactive.Add(inst);
            }
            finally
            {
                inst.Releasing = false;
            }
        }

        /// <summary>
        /// 把所有在用的实例收回池里（依次 Release，超出 MaxInactive 的销毁），例如一局结束、离开场景前（SceneEntry.OnExit）。
        /// 不收回的话，作用域释放时 Dispose 会连同在用的实例一起销毁并打警告。
        /// </summary>
        public void ReleaseAll()
        {
            ThrowIfDisposed();
            if (_active.Count == 0) return;
            foreach (var inst in new List<PooledInstance>(_active))
            {
                if (inst != null) Release(inst.gameObject);
                else _active.Remove(inst);
            }
        }

        /// <summary>
        /// 分帧预热，使闲置实例数达到 count（不超过 MaxInactive）。第一批同步创建，其余每帧 perFrame 个。
        /// 预热出的实例还没有激活过，所以不会执行 Awake / OnEnable。
        /// progress 报告 0–1（按本次需要新建的个数计算），结束时为 1。
        /// </summary>
        public async UniTask PrewarmAsync(int count, int perFrame = 4, IProgress<float> progress = null, CancellationToken ct = default)
        {
            ThrowIfDisposed();
            if (perFrame < 1) perFrame = 1;
            if (_maxInactive > 0 && count > _maxInactive)
            {
                GameLog.Warn($"[Pool] Prewarm({count}) exceeds MaxInactive={_maxInactive} for pool '{_key}', clamped.");
                count = _maxInactive;
            }

            int startCount = CountInactive;
            int needed = count - startCount;
            progress?.Report(0f);

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct))
            {
                var token = linked.Token;
                while (CountInactive < count)
                {
                    token.ThrowIfCancellationRequested();
                    for (int i = 0; i < perFrame && _inactive.Count < count; i++)
                        _inactive.Add(CreateInstance());

                    if (needed > 0) progress?.Report(Mathf.Clamp01((float)(_inactive.Count - startCount) / needed));
                    // 用 NextFrame 而不是 Yield：调用方可能正处在 Update 之前的阶段（例如打包资源下 Addressables 加载完成的回调在 EarlyUpdate），
                    // 这时 Yield(Update) 会在同一帧里继续，一帧就建了两批。
                    if (CountInactive < count)
                        await UniTask.NextFrame(PlayerLoopTiming.Update, token);
                }
            }
            progress?.Report(1f);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            _cts.Dispose();

            if (_active.Count > 0)
                GameLog.Warn($"[Pool] '{_key}' disposed with {_active.Count} instance(s) still in use; destroying them.");

            foreach (var inst in _active) DestroyInstance(inst);
            _active.Clear();
            foreach (var inst in _inactive) DestroyInstance(inst);
            _inactive.Clear();

            if (_root != null) Object.Destroy(_root.gameObject);
        }

        internal void OnInstanceDestroyed(PooledInstance inst)
        {
            _active.Remove(inst);
            _inactive.Remove(inst);
        }

        /// <summary>从池里取一个实例：有闲置的就复用，没有就新建；重置 Transform、激活后通知 IPoolable。公开的 Get 重载都转到这里。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：公开的 Get 只是包装（Get → Acquire），真正的工作体在这里；战斗里每开一枪取子弹、每次命中取火花、每次生成靶子都走这里（TargetPracticeEntry），高频时每帧多次。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；PoolSmokeTest.SteadyStateAllocation 量过 1000 次 Get/Release 的堆增长 &lt; 4 KB（含 Release），没有单独到方法的字节数。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（CreateInstance 的 Instantiate、IPoolable 回调自己的分配另算）。
        /// 复查条件：取用路径（复用、新建、回调）改动时，或性能巡检里战斗段的周期分配变多时，先跑 PoolSmokeTest / PerfTour。
        /// </remarks>
        [AllocCritical]
        GameObject Acquire(Transform parent, bool hasPose, Vector3 position, Quaternion rotation)
        {
            ThrowIfDisposed();

            // 回调（OnEnable / OnSpawn）里可能把刚取出的实例又还回池里。这时不能把它交给调用方，
            // 换下一个实例重试；重试上限是池里已有的实例数（活动 + 闲置）。每次都被还回来（例如池是空的）
            // 就放弃，返回 null 并打 [Pool] 错误——调用方必须按“可能为 null”处理。
            int retries = _active.Count + _inactive.Count;
            PooledInstance inst = null;
            for (int attempt = 0; attempt <= retries; attempt++)
            {
                inst = PopInactive();
                if (inst == null) inst = CreateInstance();
                inst.InPool = false;
                _active.Add(inst);

                var t = inst.transform;
                t.SetParent(parent, false);
                ResetTransform(t);
                if (hasPose) t.SetPositionAndRotation(position, rotation);

                // 激活会执行 Awake / OnEnable；OnEnable 里自归还表示这次取用作废：不再通知 OnSpawn，
                // 下面的 InPool 检查会换实例重试。OnSpawn 里的自归还同样由这个检查作废。
                // OnDisable 的自归还由 Release 的 Releasing 守卫挡住。
                inst.gameObject.SetActive(true);
                if (inst != null && !inst.InPool) NotifySpawn(inst);

                if (inst != null && !inst.InPool) return inst.gameObject;
            }

            GameLog.Error($"[Pool] Get from pool '{_key}' failed: the instance was released again by its OnEnable/OnSpawn callback on all {retries + 1} attempt(s). Do not call Release from OnSpawn/OnEnable, or make the pool bigger.");
            return null;
        }

        PooledInstance CreateInstance()
        {
            if (_root == null)
                throw new InvalidOperationException($"Pool '{_key}' root was destroyed (scene unloaded?). Dispose the pool together with its AssetScope.");

            var go = Object.Instantiate(_prefab, _root);
            go.name = _prefab.name;
            go.SetActive(false);

            var inst = go.AddComponent<PooledInstance>();
            inst.Pool = this;
            inst.Poolables = go.GetComponentsInChildren<IPoolable>(true);
            inst.InPool = true;
            return inst;
        }

        PooledInstance PopInactive()
        {
            for (int i = _inactive.Count - 1; i >= 0; i--)
            {
                var inst = _inactive[i];
                _inactive.RemoveAt(i);
                // 只复用确实在池里的：回调重入可能让同一个实例的旧条目留在 _inactive 里
                // （它已经被另一个 Get 取走或在用），交出去就会有两个持有者。
                if (inst != null && inst.InPool) return inst;
            }
            return null;
        }

        void ResetTransform(Transform t)
        {
            t.localScale = _defaultLocalScale;
            t.localRotation = _defaultLocalRotation;
            // RectTransform 的位置由锚点和布局决定，直接写 localPosition 会破坏它，所以只对普通 Transform 恢复位置。
            if (!_isRect) t.localPosition = _defaultLocalPosition;
        }

        static void NotifySpawn(PooledInstance inst)
        {
            var poolables = inst.Poolables;
            for (int i = 0; i < poolables.Length; i++)
            {
                try { poolables[i].OnSpawn(); }
                catch (Exception e) { GameLog.Exception(e, inst); }
            }
        }

        static void NotifyDespawn(PooledInstance inst)
        {
            var poolables = inst.Poolables;
            for (int i = 0; i < poolables.Length; i++)
            {
                try { poolables[i].OnDespawn(); }
                catch (Exception e) { GameLog.Exception(e, inst); }
            }
        }

        static void DestroyInstance(PooledInstance inst)
        {
            if (inst == null) return;
            inst.Pool = null;
            Object.Destroy(inst.gameObject);
        }

        static bool IsDestroyed(PooledInstance inst) => inst == null;
        static readonly Predicate<PooledInstance> IsDestroyedPredicate = IsDestroyed;

        void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException($"PrefabPool '{_key}'");
        }
    }
}
