using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Core.Pooling
{
    /// <summary>
    /// 池自动加在每个物体上的组件：记着它属于哪个池、在不在池里，Release() 把它放回池里。
    /// 业务代码只需要用 Release()。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PooledInstance : MonoBehaviour
    {
        internal PrefabPool Pool;
        internal IPoolable[] Poolables;
        internal bool InPool;
        /// <summary>正在执行 Release：OnDespawn / OnDisable 里的自归还直接忽略，避免重复入池。</summary>
        internal bool Releasing;

        public bool IsInPool => InPool;

        /// <summary>把自己还给池（例如子弹命中后）。</summary>
        public void Release()
        {
            if (Pool == null)
            {
                GameLog.Warn($"[Pool] '{name}' is not attached to a live pool, Release ignored.", this);
                return;
            }
            Pool.Release(gameObject);
        }

        // 池销毁实例前会先把 Pool 置空，所以池主动销毁时不会回调；只有被外部 Destroy 时才会通知池。
        void OnDestroy() => Pool?.OnInstanceDestroyed(this);
    }
}
