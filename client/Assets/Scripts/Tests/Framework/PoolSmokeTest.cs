using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Pooling;
using JunoFramework.Generated;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Pool 组：测对象池的取出和归还、复用时位置大小复原、还两次或还错池子不出事。
    /// 挂到场景任意物体上，进入 Play 模式自动运行，结果看 Console 里的 [PoolSmokeTest] 日志。
    /// 标着"expect N [Pool] warning"的用例会故意触发池的警告，那些警告是预期的。
    /// </summary>
    public class PoolSmokeTest : MonoBehaviour
    {
        const string Tag = "[PoolSmokeTest]";

        const string ItemKey = AssetKeys.Test_TestPoolItem;
        const string UiKey = AssetKeys.Test_TestPoolUi;

        static readonly Vector3 PrefabPosition = new Vector3(1, 2, 3);
        static readonly Quaternion PrefabRotation = Quaternion.Euler(0, 90, 0);
        static readonly Vector3 PrefabScale = new Vector3(2, 3, 4);

        IAssetManager _manager;

        async void Start()
        {
            try
            {
#if UNITY_EDITOR
                // Editor 窗口失焦时 Play 模式帧循环会停；仅运行时生效，不改项目设置。
                Application.runInBackground = true;
#endif
                await SmokeTestQueue.EnterAsync(); // 和场景里其他冒烟测试排队依次运行，见 SmokeTestQueue
                _manager = new AddressablesAssetManager("PoolSmokeTest");
                await _manager.InitializeAsync();
                Debug.Log("[PoolSmokeTest] initialized");

                await ReuseAndCallbacks();
                await TransformReset();
                await Robustness();
                await ReentrancyOnDespawn();
                await ReentrancyOnSpawn();
                await ReentrancyOnEnable();
                await ReentrancyOnDisable();
                await OverflowDestroysExtras();
                await ReleaseAllReturnsActive();
                await ExternalDestroy();
                await PrewarmSpreadsOverFrames();
                await PrewarmCancelledByDispose();
                await ScopeDisposeDestroysPool();
                await ScopeRegisterOrder();
                await RectTransformPool();
                await SteadyStateAllocation();

                Debug.Log("[PoolSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[PoolSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                SmokeTestQueue.Exit();
            }
        }

        async UniTask ReuseAndCallbacks()
        {
            Debug.Log("[PoolSmokeTest] -- ReuseAndCallbacks");
            var scope = _manager.CreateScope("PoolReuse");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 3 });

            Check(_manager.Snapshot().Count == 1 && RefCount() == 1, $"prefab held once by the scope, refCount={RefCount()}");
            Check(pool.CountActive == 0 && pool.CountInactive == 0, "new pool is empty");

            var a = pool.Get();
            var pa = a.GetComponent<TestPoolable>();
            Check(a.activeInHierarchy, "Get activates the instance");
            Check(pa.AwakeCount == 1 && pa.SpawnCount == 1, $"Awake once, OnSpawn once (awake={pa.AwakeCount}, spawn={pa.SpawnCount})");
            Check(pa.AwakeAndEnableRanBeforeSpawn, "Awake and OnEnable ran before OnSpawn");
            Check(FindChildPoolable(a, pa).SpawnCount == 1, "poolable on an inactive child also gets OnSpawn");
            Check(pool.CountActive == 1 && pool.CountInactive == 0, "counts after Get");

            pool.Release(a);
            Check(!a.activeSelf, "Release deactivates");
            Check(pa.DespawnCount == 1 && FindChildPoolable(a, pa).DespawnCount == 1, "OnDespawn called on both poolables");
            Check(a.transform.parent == pool.Root, "released instance is parked under the pool root");
            Check(pool.CountActive == 0 && pool.CountInactive == 1, "counts after Release");

            var b = pool.Get();
            Check(a == b, "Get reuses the released instance");
            Check(pa.SpawnCount == 2 && pa.AwakeCount == 1, $"reused: OnSpawn twice, Awake still once (spawn={pa.SpawnCount}, awake={pa.AwakeCount})");

            pool.Release(b);
            scope.Dispose();
        }

        async UniTask TransformReset()
        {
            Debug.Log("[PoolSmokeTest] -- TransformReset");
            var scope = _manager.CreateScope("PoolTransform");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey);

            var a = pool.Get();
            Check(Approximately(a.transform.localScale, PrefabScale) && a.transform.localPosition == PrefabPosition,
                "fresh instance starts with the prefab's local scale/position");

            a.transform.localScale = Vector3.one * 9;
            a.transform.localPosition = new Vector3(9, 9, 9);
            a.transform.rotation = Quaternion.Euler(10, 20, 30);
            pool.Release(a);

            var b = pool.Get();
            Check(a == b, "same instance reused");
            Check(Approximately(b.transform.localScale, PrefabScale), "scale reset to prefab default");
            Check(b.transform.localPosition == PrefabPosition, "position reset to prefab default");
            Check(Quaternion.Angle(b.transform.localRotation, PrefabRotation) < 0.01f, "rotation reset to prefab default");
            pool.Release(b);

            var pos = new Vector3(5, 6, 7);
            var rot = Quaternion.Euler(0, 45, 0);
            var c = pool.Get(pos, rot);
            Check(c.transform.position == pos && Quaternion.Angle(c.transform.rotation, rot) < 0.01f, "Get(position, rotation) places the instance");
            Check(Approximately(c.transform.localScale, PrefabScale), "scale still default when a pose is given");
            pool.Release(c);

            var parent = new GameObject("PoolTestParent").transform;
            var d = pool.Get(parent);
            Check(d.transform.parent == parent, "Get(parent) parents the instance");
            pool.Release(d);
            Check(d.transform.parent == pool.Root, "Release moves it back under the pool root");

            Destroy(parent.gameObject);
            scope.Dispose();
        }

        async UniTask Robustness()
        {
            Debug.Log("[PoolSmokeTest] -- Robustness (expect 4 [Pool] warnings)");
            var scope = _manager.CreateScope("PoolRobust");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey);
            var other = await PrefabPool.CreateAsync(scope, ItemKey);

            var x = pool.Get();
            pool.Release(x);
            pool.Release(x); // 警告 1：重复归还
            Check(pool.CountInactive == 1 && pool.CountActive == 0, "double release ignored");

            var g1 = pool.Get();
            var g2 = pool.Get();
            Check(g1 != g2, "no instance is handed out twice after a double release");
            pool.Release(g1);
            pool.Release(g2);

            var foreign = new GameObject("foreign");
            int inactiveBefore = pool.CountInactive;
            pool.Release(foreign); // 警告 2：不属于任何池
            Check(foreign.activeSelf && pool.CountInactive == inactiveBefore, "foreign object rejected and left untouched");
            Destroy(foreign);

            var fromOther = other.Get();
            pool.Release(fromOther); // 警告 3：属于另一个池
            Check(other.CountActive == 1 && fromOther.activeSelf && pool.CountInactive == inactiveBefore, "instance of another pool rejected");
            other.Release(fromOther);

            pool.Release(null); // 警告 4：空对象
            Check(pool.CountInactive == inactiveBefore, "null release ignored");

            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask ReentrancyOnDespawn()
        {
            Debug.Log("[PoolSmokeTest] -- ReentrancyOnDespawn");
            var scope = _manager.CreateScope("PoolReenterDespawn");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 4 });

            var go = pool.Get();
            var pa = go.GetComponent<TestPoolable>();
            pa.ReleaseOnDespawnOnce = true;
            pool.Release(go);
            Check(pa.DespawnCount == 1 && pool.CountInactive == 1 && pool.CountActive == 0,
                $"releasing from OnDespawn is a no-op: one OnDespawn, one inactive entry (despawn={pa.DespawnCount}, inactive={pool.CountInactive}, active={pool.CountActive})");

            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask ReentrancyOnSpawn()
        {
            Debug.Log("[PoolSmokeTest] -- ReentrancyOnSpawn");
            var scope = _manager.CreateScope("PoolReenterSpawn");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 4 });

            var probe = pool.Get();
            var pa = probe.GetComponent<TestPoolable>();
            pool.Release(probe);

            pa.ReleaseOnSpawnOnce = true;
            var a = pool.Get();
            var inst = a == null ? null : a.GetComponent<PooledInstance>();
            bool valid = a != null && a.activeSelf && inst != null && !inst.IsInPool;
            Check(valid && pool.CountActive == 1 && pool.CountInactive == 0,
                $"releasing from OnSpawn is retried with another instance; Get returns a live one (returned={(a != null)}, active={a != null && a.activeSelf}, inPool={inst != null && inst.IsInPool}, activeCount={pool.CountActive}, inactiveCount={pool.CountInactive})");

            if (a != null) pool.Release(a);
            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask ReentrancyOnEnable()
        {
            Debug.Log("[PoolSmokeTest] -- ReentrancyOnEnable");
            var scope = _manager.CreateScope("PoolReenterEnable");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 4 });

            var probe = pool.Get();
            var pa = probe.GetComponent<TestPoolable>();
            pool.Release(probe);

            int spawnsBefore = pa.SpawnCount; // probe 自己那一次
            pa.ReleaseOnEnableOnce = true;
            var a = pool.Get();
            var inst = a == null ? null : a.GetComponent<PooledInstance>();
            // OnEnable 自归还的第一次取用作废：它不能收到 OnSpawn（SpawnCount 只多成功的那一次），
            // 也不能被交给调用方；池换实例重试后必须返回可用实例。
            bool valid = a != null && a.activeSelf && inst != null && !inst.IsInPool && pa.SpawnCount == spawnsBefore + 1;
            Check(valid && pool.CountActive == 1 && pool.CountInactive == 0,
                $"releasing from OnEnable is retried with another instance; the voided attempt gets no OnSpawn and Get returns a live one (returned={(a != null)}, active={a != null && a.activeSelf}, inPool={inst != null && inst.IsInPool}, spawns={pa.SpawnCount}, expectedSpawns={spawnsBefore + 1}, activeCount={pool.CountActive}, inactiveCount={pool.CountInactive})");

            if (a != null) pool.Release(a);
            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask ReentrancyOnDisable()
        {
            Debug.Log("[PoolSmokeTest] -- ReentrancyOnDisable (expect 1 [Pool] error)");
            var scope = _manager.CreateScope("PoolReenterDisable");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 4 });

            var go = pool.Get();
            var pa = go.GetComponent<TestPoolable>();
            pa.ReleaseOnDisableOnce = true;
            pool.Release(go);
            bool releaseOk = pa.DespawnCount == 1 && pool.CountInactive == 1 && pool.CountActive == 0;

            // 两次 Acquire：每次取出的实例都在 OnSpawn 里立刻还回来时，池重试耗尽后必须返回 null（并打一条 [Pool] 错误），
            // 而不是把已入池的实例交给调用方；恢复正常后再 Get 必须拿到可用实例。
            pa.ReleaseOnSpawnAlways = true;
            int errors;
            GameObject a;
            using (var logs = new SmokeTest.LogScope())
            {
                a = pool.Get();
                errors = logs.Count(LogType.Error, "[Pool] ");
            }
            pa.ReleaseOnSpawnAlways = false;
            var b = pool.Get();
            bool acquireOk = a == null && errors == 1 && b != null;
            Check(releaseOk && acquireOk,
                $"releasing from OnDisable is a no-op; when OnSpawn keeps returning the instance, Get gives null with one [Pool] error, then a live instance (despawn={pa.DespawnCount}, inactive={pool.CountInactive}, active={pool.CountActive}, first={(a == null ? "null" : "instance")}, second={(b == null ? "null" : "instance")}, errors={errors})");

            if (a != null) pool.Release(a);
            if (b != null) pool.Release(b);
            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask OverflowDestroysExtras()
        {
            Debug.Log("[PoolSmokeTest] -- OverflowDestroysExtras");
            var scope = _manager.CreateScope("PoolOverflow");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 3 });

            var all = new GameObject[5];
            for (int i = 0; i < all.Length; i++) all[i] = pool.Get();
            for (int i = 0; i < all.Length; i++) pool.Release(all[i]);
            Check(pool.CountInactive == 3, $"inactive capped at MaxInactive, actual={pool.CountInactive}");

            await UniTask.NextFrame();
            int destroyed = 0;
            for (int i = 0; i < all.Length; i++) if (all[i] == null) destroyed++;
            Check(destroyed == 2, $"the 2 overflow instances were destroyed, actual={destroyed}");

            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask ReleaseAllReturnsActive()
        {
            Debug.Log("[PoolSmokeTest] -- ReleaseAllReturnsActive");
            var scope = _manager.CreateScope("PoolReleaseAll");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 8 });

            var all = new GameObject[3];
            for (int i = 0; i < all.Length; i++) all[i] = pool.Get();
            Object.Destroy(all[2]); // 被外部销毁的实例 ReleaseAll 要跳过
            await UniTask.NextFrame();
            pool.ReleaseAll();
            Check(pool.CountActive == 0 && pool.CountInactive == 2 && !all[0].activeSelf && all[0].GetComponent<TestPoolable>().DespawnCount == 1,
                $"ReleaseAll returns every live instance (OnDespawn called) and skips destroyed ones (active={pool.CountActive}, inactive={pool.CountInactive})");

            scope.Dispose(); // 没有在用的实例：不应再有 "still in use" 警告
            await UniTask.NextFrame();
        }

        async UniTask ExternalDestroy()
        {
            Debug.Log("[PoolSmokeTest] -- ExternalDestroy");
            var scope = _manager.CreateScope("PoolExternal");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey);

            var active = pool.Get();
            Destroy(active);
            await UniTask.NextFrame();
            Check(pool.CountActive == 0, $"externally destroyed active instance is dropped, countActive={pool.CountActive}");

            var z = pool.Get();
            pool.Release(z);
            Destroy(z);
            await UniTask.NextFrame();
            Check(pool.CountInactive == 0, $"externally destroyed inactive instance is dropped, countInactive={pool.CountInactive}");
            var w = pool.Get();
            Check(w != null && w != z, "Get still works and returns a live instance");
            pool.Release(w);

            // 预热出来、从未激活过的实例被外部销毁：不会收到 OnDestroy，靠 CountInactive 的清理兜底
            await pool.PrewarmAsync(2, perFrame: 8);
            int before = pool.CountInactive;
            Destroy(pool.Root.GetChild(0).gameObject);
            await UniTask.NextFrame();
            Check(pool.CountInactive == before - 1, $"never-activated instance destroyed externally is pruned, before={before}, after={pool.CountInactive}");
            var v = pool.Get();
            Check(v != null, "Get skips destroyed entries");
            pool.Release(v);

            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask PrewarmSpreadsOverFrames()
        {
            Debug.Log("[PoolSmokeTest] -- PrewarmSpreadsOverFrames");
            var scope = _manager.CreateScope("PoolPrewarm");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 20 });

            int startFrame = Time.frameCount;
            var task = pool.PrewarmAsync(6, perFrame: 2);
            Check(pool.CountInactive == 2, $"first batch is created synchronously, the rest is deferred, actual={pool.CountInactive}");
            await task;
            int frames = Time.frameCount - startFrame;
            Check(pool.CountInactive == 6 && frames >= 2, $"prewarmed 6 instances over {frames} frames, actual={pool.CountInactive}");

            bool untouched = true;
            foreach (var p in pool.Root.GetComponentsInChildren<TestPoolable>(true))
                untouched &= p.AwakeCount == 0 && p.EnableCount == 0 && p.SpawnCount == 0;
            Check(untouched, "prewarmed instances did not run Awake/OnEnable/OnSpawn");

            var first = pool.Get();
            var fp = first.GetComponent<TestPoolable>();
            Check(fp.AwakeCount == 1 && fp.SpawnCount == 1 && fp.AwakeAndEnableRanBeforeSpawn, "first Get of a prewarmed instance runs Awake/OnEnable then OnSpawn");
            pool.Release(first);

            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask PrewarmCancelledByDispose()
        {
            Debug.Log("[PoolSmokeTest] -- PrewarmCancelledByDispose");
            var scope = _manager.CreateScope("PoolPrewarmCancel");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 100 });
            var root = pool.Root;

            var task = pool.PrewarmAsync(50, perFrame: 1);
            pool.Dispose();

            bool cancelled = false;
            try { await task; }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "Dispose cancels a running prewarm");

            await UniTask.NextFrame();
            Check(pool.IsDisposed && root == null, "pool disposed and its root destroyed, no instances left");
            scope.Dispose();
        }

        async UniTask ScopeDisposeDestroysPool()
        {
            Debug.Log("[PoolSmokeTest] -- ScopeDisposeDestroysPool (expect 1 [Pool] warning)");
            var scope = _manager.CreateScope("PoolScope");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey);
            var root = pool.Root;

            var held = pool.Get();
            var parked = pool.Get();
            pool.Release(parked);

            scope.Dispose(); // 警告：还有 1 个实例在用
            Check(pool.IsDisposed, "scope dispose disposes the pool");
            Check(_manager.Snapshot().Count == 0, $"prefab released after scope dispose, entries={_manager.Snapshot().Count}");

            await UniTask.NextFrame();
            Check(held == null && parked == null && root == null, "in-use and parked instances and the pool root are all destroyed");
        }

        async UniTask ScopeRegisterOrder()
        {
            Debug.Log("[PoolSmokeTest] -- ScopeRegisterOrder");
            var scope = _manager.CreateScope("PoolRegister");
            await scope.LoadAsync<GameObject>(ItemKey);

            int entriesWhenMarkerDisposed = -1;
            scope.Register(new ActionDisposable(() => entriesWhenMarkerDisposed = _manager.Snapshot().Count));
            scope.Dispose();
            Check(entriesWhenMarkerDisposed == 1, $"a resource registered after a load is disposed while that asset is still loaded, entries={entriesWhenMarkerDisposed}");
            Check(_manager.Snapshot().Count == 0, "the asset is released afterwards");

            bool threw = false;
            try { scope.Register(new ActionDisposable(() => { })); }
            catch (ObjectDisposedException) { threw = true; }
            Check(threw, "Register on a disposed scope throws ObjectDisposedException");
        }

        async UniTask RectTransformPool()
        {
            Debug.Log("[PoolSmokeTest] -- RectTransformPool");
            var scope = _manager.CreateScope("PoolUi");
            var pool = await PrefabPool.CreateAsync(scope, UiKey);
            var parent = new GameObject("PoolTestUiParent", typeof(RectTransform)).transform;

            var ui = pool.Get(parent);
            var rt = (RectTransform)ui.transform;
            Check(ui.transform.parent == parent && rt.sizeDelta == new Vector2(100, 50), "UI instance parented under a RectTransform, size from the prefab");

            rt.localScale = Vector3.one * 5;
            rt.anchoredPosition = new Vector2(7, 7);
            pool.Release(ui);
            var again = pool.Get(parent);
            Check(again == ui, "UI instance reused");
            Check(Approximately(rt.localScale, new Vector3(1.5f, 1.5f, 1.5f)), "RectTransform scale reset to prefab default");
            Check(rt.anchoredPosition == new Vector2(7, 7) && rt.sizeDelta == new Vector2(100, 50),
                "RectTransform position/size left alone (layout / IPoolable's job)");
            pool.Release(again);

            Destroy(parent.gameObject);
            scope.Dispose();
            await UniTask.NextFrame();
        }

        async UniTask SteadyStateAllocation()
        {
            Debug.Log("[PoolSmokeTest] -- SteadyStateAllocation");
            var scope = _manager.CreateScope("PoolAlloc");
            var pool = await PrefabPool.CreateAsync(scope, ItemKey, new PoolOptions { MaxInactive = 8 });
            await pool.PrewarmAsync(8, perFrame: 8);

            // 这个运行时里 GC.GetAllocatedBytesForCurrentThread 恒为 0，改用已用堆大小。
            // 先用探针确认它真的能反映分配，否则"没有增长"没有意义。
            long p0 = GC.GetTotalMemory(false);
            var junk = new byte[65536];
            long p1 = GC.GetTotalMemory(false);
            GC.KeepAlive(junk);
            if (p1 - p0 < 65536)
            {
                Debug.LogWarning($"[PoolSmokeTest] NOTE: heap counter unavailable (a 64KB probe showed {p1 - p0} bytes), skipping the allocation check.");
                scope.Dispose();
                return;
            }

            for (int i = 0; i < 20; i++) pool.Release(pool.Get()); // 热身

            long before = GC.GetTotalMemory(false);
            for (int i = 0; i < 1000; i++)
            {
                var go = pool.Get();
                pool.Release(go);
            }
            long grown = GC.GetTotalMemory(false) - before;
            // 每次调用哪怕只分配 32 字节，1000 次也有 32KB，远大于这里的阈值。
            Check(grown < 4096, $"1000 steady-state Get/Release grow the heap by {grown} bytes (< 4096; probe saw {p1 - p0} for 64KB)");

            scope.Dispose();
            await UniTask.NextFrame();
        }

        static TestPoolable FindChildPoolable(GameObject instance, TestPoolable root)
        {
            foreach (var p in instance.GetComponentsInChildren<TestPoolable>(true))
                if (p != root) return p;
            return null;
        }

        static bool Approximately(Vector3 a, Vector3 b) => (a - b).sqrMagnitude < 1e-6f;

        int RefCount()
        {
            var snap = _manager.Snapshot();
            return snap.Count > 0 ? snap[0].RefCount : 0;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        sealed class ActionDisposable : IDisposable
        {
            readonly Action _action;
            public ActionDisposable(Action action) => _action = action;
            public void Dispose() => _action();
        }
    }
}
