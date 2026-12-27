using JunoFramework.Core.Pooling;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>冒烟测试 Pool 组用的物体：记下创建、启用、从池里取出、放回时各被通知了几次和先后。对象池测试用：记录各生命周期回调被调用的次数和顺序。</summary>
    public class TestPoolable : MonoBehaviour, IPoolable
    {
        public int AwakeCount;
        public int EnableCount;
        public int DisableCount;
        public int SpawnCount;
        public int DespawnCount;

        /// <summary>每次 OnSpawn 时 Awake 和 OnEnable 都已执行过才保持为 true。</summary>
        public bool AwakeAndEnableRanBeforeSpawn = true;

        // 重入测试用的一次性标志：在对应的生命周期回调里把自己还回池，验证池不会递归、不会交出已入池的实例。
        [System.NonSerialized] public bool ReleaseOnSpawnOnce;
        [System.NonSerialized] public bool ReleaseOnSpawnAlways;
        [System.NonSerialized] public bool ReleaseOnEnableOnce;
        [System.NonSerialized] public bool ReleaseOnDespawnOnce;
        [System.NonSerialized] public bool ReleaseOnDisableOnce;

        PooledInstance _instance;

        void Awake()
        {
            AwakeCount++;
            _instance = GetComponentInParent<PooledInstance>();
        }

        void OnEnable()
        {
            EnableCount++;
            if (ReleaseOnEnableOnce)
            {
                ReleaseOnEnableOnce = false;
                SelfRelease();
            }
        }

        void OnDisable()
        {
            DisableCount++;
            if (ReleaseOnDisableOnce)
            {
                ReleaseOnDisableOnce = false;
                SelfRelease();
            }
        }

        public void OnSpawn()
        {
            SpawnCount++;
            if (AwakeCount == 0 || EnableCount == 0) AwakeAndEnableRanBeforeSpawn = false;
            if (ReleaseOnSpawnOnce)
            {
                ReleaseOnSpawnOnce = false;
                SelfRelease();
            }
            else if (ReleaseOnSpawnAlways) SelfRelease();
        }

        public void OnDespawn()
        {
            DespawnCount++;
            if (ReleaseOnDespawnOnce)
            {
                ReleaseOnDespawnOnce = false;
                SelfRelease();
            }
        }

        void SelfRelease()
        {
            if (_instance == null) _instance = GetComponentInParent<PooledInstance>();
            if (_instance != null) _instance.Release();
        }
    }
}
