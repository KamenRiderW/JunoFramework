using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Asset 组：测资源的加载和释放、同时加载同一个资源、加载中途取消、作用域在加载中途被还掉。
    /// 挂到场景任意物体上，进入 Play 模式自动运行，结果看 Console 里的 [AssetSmokeTest] 日志。
    /// 用例：基本流程、并发加载引用计数、加载中途取消、作用域加载中途 Dispose、取消回调抛异常时的释放、类型不符时的诊断。
    /// </summary>
    public class AssetManagerSmokeTest : MonoBehaviour
    {
        const string Tag = "[AssetSmokeTest]";

        const string Key = AssetKeys.Test_TestCube;

        IAssetManager _manager;

        async void Start()
        {
            try
            {
#if UNITY_EDITOR
                // Editor 窗口失焦时 Play 模式帧循环会停，多帧的 async 用例会挂住；仅运行时生效，不改项目设置。
                Application.runInBackground = true;
#endif
                await SmokeTestQueue.EnterAsync(); // 和场景里其他冒烟测试排队依次运行，见 SmokeTestQueue
                _manager = new AddressablesAssetManager("SmokeTest");
                await _manager.InitializeAsync();
                Debug.Log("[AssetSmokeTest] initialized");

                await BasicFlow();
                await ConcurrentLoads();
                await PreCancelledToken();
                await CancelMidLoad();
                await CancelOneOfSharedLoads();
                await ScopeDisposeMidLoad();
                await ScopeUseAfterDispose();
                await ReloadRightAfterCancel();
                await ScopeDisposeWithThrowingCallback();
                await MismatchedTypeDiagnostic();
                await StageCatalogDiagnostics();

                Debug.Log("[AssetSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[AssetSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                SmokeTestQueue.Exit();
            }
        }

        async UniTask BasicFlow()
        {
            Debug.Log("[AssetSmokeTest] -- BasicFlow");
            var scope = _manager.CreateScope("Basic");
            var instance = await scope.InstantiateAsync(Key);
            Check(instance != null, "instance created");

            var snap = _manager.Snapshot();
            Check(snap.Count == 1 && snap[0].Key == Key && snap[0].RefCount == 1,
                $"snapshot after load: count={snap.Count}, refCount={RefCount()}");

            Destroy(instance);
            await UniTask.NextFrame(); // Destroy 帧末才生效；打包资源下这里可能处在 Update 之前的阶段，Yield 会留在同一帧
            Check(instance == null, "instance destroyed");

            scope.Dispose();
            Check(_manager.Snapshot().Count == 0, $"snapshot after scope dispose: count={_manager.Snapshot().Count}");
        }

        async UniTask ConcurrentLoads()
        {
            Debug.Log("[AssetSmokeTest] -- ConcurrentLoads");
            const int n = 5;
            var tasks = new UniTask<AssetHandle<GameObject>>[n];
            for (int i = 0; i < n; i++) tasks[i] = _manager.LoadAsync<GameObject>(Key);
            var handles = await UniTask.WhenAll(tasks);

            Check(_manager.Snapshot().Count == 1, $"one shared entry, count={_manager.Snapshot().Count}");
            Check(RefCount() == n, $"refCount == {n}, actual={RefCount()}");

            bool sameAsset = true;
            foreach (var h in handles) sameAsset &= h.Asset == handles[0].Asset && h.Asset != null;
            Check(sameAsset, "all handles point to the same non-null asset");

            handles[0].Dispose();
            handles[0].Dispose(); // 重复 Dispose 应安全
            handles[1].Dispose();
            Check(RefCount() == n - 2, $"refCount after 2 disposes (one double) == {n - 2}, actual={RefCount()}");
            Check(handles[2].Asset != null, "remaining handle still valid");

            for (int i = 2; i < n; i++) handles[i].Dispose();
            Check(_manager.Snapshot().Count == 0, $"snapshot empty after all disposed, count={_manager.Snapshot().Count}");
        }

        async UniTask CancelMidLoad()
        {
            Debug.Log("[AssetSmokeTest] -- CancelMidLoad");
            await Settle();
            var cts = new CancellationTokenSource();
            var task = _manager.LoadAsync<GameObject>(Key, cts.Token);
            bool pending = task.Status == UniTaskStatus.Pending;
            cts.Cancel();

            bool cancelled = false;
            try { (await task).Dispose(); }
            catch (OperationCanceledException) { cancelled = true; }
            CheckCancel(pending, cancelled, "cancelled load throws OperationCanceledException");

            await UniTask.DelayFrame(3);
            Check(_manager.Snapshot().Count == 0, $"no leaked entry after cancel, count={_manager.Snapshot().Count}");

            // 取消后同 key 仍能正常加载
            using (var again = await _manager.LoadAsync<GameObject>(Key))
                Check(again.Asset != null && RefCount() == 1, $"reload after cancel works, refCount={RefCount()}");
            Check(_manager.Snapshot().Count == 0, "released after reload");
            cts.Dispose();
        }

        async UniTask CancelOneOfSharedLoads()
        {
            Debug.Log("[AssetSmokeTest] -- CancelOneOfSharedLoads");
            await Settle();
            var cts = new CancellationTokenSource();
            var cancelledTask = _manager.LoadAsync<GameObject>(Key, cts.Token);
            var survivorTask = _manager.LoadAsync<GameObject>(Key);
            bool pending = cancelledTask.Status == UniTaskStatus.Pending;
            cts.Cancel();

            bool cancelled = false;
            try { (await cancelledTask).Dispose(); }
            catch (OperationCanceledException) { cancelled = true; }
            CheckCancel(pending, cancelled, "first waiter cancelled");

            var survivor = await survivorTask;
            Check(survivor.Asset != null, "other waiter of same key still gets a valid asset");
            Check(RefCount() == 1, $"refCount == 1 for survivor, actual={RefCount()}");

            survivor.Dispose();
            Check(_manager.Snapshot().Count == 0, "released after survivor disposed");
            cts.Dispose();
        }

        async UniTask ScopeDisposeMidLoad()
        {
            Debug.Log("[AssetSmokeTest] -- ScopeDisposeMidLoad");
            await Settle();
            var scope = _manager.CreateScope("MidLoad");
            var task = scope.LoadAsync<GameObject>(Key);
            bool pending = task.Status == UniTaskStatus.Pending;
            scope.Dispose();

            bool cancelled = false;
            try { await task; }
            catch (OperationCanceledException) { cancelled = true; }
            CheckCancel(pending, cancelled, "scope load cancelled by Dispose");

            await UniTask.DelayFrame(3);
            Check(_manager.Snapshot().Count == 0, $"no leaked entry after scope dispose, count={_manager.Snapshot().Count}");
        }

        async UniTask ScopeUseAfterDispose()
        {
            Debug.Log("[AssetSmokeTest] -- ScopeUseAfterDispose");
            var scope = _manager.CreateScope("Disposed");
            scope.Dispose();
            scope.Dispose(); // 重复 Dispose 应安全

            bool threw = false;
            try { await scope.LoadAsync<GameObject>(Key); }
            catch (ObjectDisposedException) { threw = true; }
            Check(threw, "LoadAsync on disposed scope throws ObjectDisposedException");
            Check(_manager.Snapshot().Count == 0, "nothing loaded");
        }

        /// <summary>
        /// 取消进行中的加载后，隔 0 / 1 / 3 / 10 帧再加载同一个 key。Addressables 的操作引用计数归零会立即销毁并回收复用，
        /// 哪怕它还在加载；这个用例确认"刚取消就重新加载"（例如开发者模式下 Retry 换新作用域重跑预加载）不会失败。
        /// </summary>
        async UniTask ReloadRightAfterCancel()
        {
            Debug.Log("[AssetSmokeTest] -- ReloadRightAfterCancel");
            foreach (int delay in new[] { 0, 1, 3, 10 })
            {
                await Settle();
                var cts = new CancellationTokenSource();
                var task = _manager.LoadAsync<GameObject>(Key, cts.Token);
                bool pending = task.Status == UniTaskStatus.Pending;
                cts.Cancel();
                try { (await task).Dispose(); }
                catch (OperationCanceledException) { }
                cts.Dispose();
                if (delay > 0) await UniTask.DelayFrame(delay);

                string outcome;
                try
                {
                    using (var again = await _manager.LoadAsync<GameObject>(Key))
                        outcome = again.Asset != null ? "ok" : "null asset";
                }
                catch (Exception e)
                {
                    outcome = $"{e.GetType().Name}: {e.Message}";
                }
                if (pending) Check(outcome == "ok", $"[mid-load] reload {delay} frame(s) after cancelling works ({outcome})");
                else Debug.LogWarning($"[AssetSmokeTest] NOTE: load already finished before cancel, delay {delay} not exercised ({outcome})");
            }
            await Settle();
            Check(_manager.Snapshot().Count == 0, "no leaked entries after the reload-after-cancel rounds");
        }

        /// <summary>
        /// 取消回调里抛异常时，其余回调仍要执行，CTS 和名下资源仍要释放；回调里再调 Dispose 是 no-op。
        /// 回调按登记的反序执行（LIFO），所以最后登记的那个先跑并抛异常，先登记的第二个必须仍然跑到。
        /// </summary>
        async UniTask ScopeDisposeWithThrowingCallback()
        {
            Debug.Log("[AssetSmokeTest] -- ScopeDisposeWithThrowingCallback");
            await Settle();

            var scope = _manager.CreateScope("ThrowingCallback");
            // 用句柄的 Register 路径：作用域负责释放它，Dispose 之后能看 IsReleased（scope.LoadAsync 只返回资源本身）。
            var handle = await _manager.LoadAsync<GameObject>(Key);
            scope.Register(handle);
            var resource = new CountingDisposable();
            scope.Register(resource);

            var order = new System.Collections.Generic.List<string>();
            bool secondRan = false, isDisposedInCallback = false, reentrantThrew = false;
            scope.Token.Register(() => { order.Add("second"); secondRan = true; });
            scope.Token.Register(() =>
            {
                order.Add("first");
                isDisposedInCallback = scope.IsDisposed;
                try { scope.Dispose(); } // 重入：IsDisposed 在 Cancel 之前已经置 true，这里直接返回
                catch (Exception) { reentrantThrew = true; }
                throw new InvalidOperationException("expected test exception: a cancellation callback throws");
            });

            try
            {
                bool disposeThrew = false;
                try { scope.Dispose(); }
                catch (Exception e) { disposeThrew = true; Debug.LogWarning($"[AssetSmokeTest] scope.Dispose() threw {e.GetType().Name}: {e.Message}"); }

                // 在兜底清理之前取快照/状态：否则旧码失败路径会被 finally 释放句柄“治好”，这 3 条 Check 就看不出 缺陷。
                bool released = handle.IsReleased;
                bool assetCleared = handle.Asset == null;
                int disposeCount = resource.DisposeCount;
                int snapshotAfterDispose = _manager.Snapshot().Count;

                Check(order.Count == 2 && order[0] == "first" && secondRan && !disposeThrew && isDisposedInCallback,
                    $"a throwing cancel callback runs first and doesn't stop the second callback; Dispose completes; IsDisposed is true inside (order={string.Join(",", order)}, disposeThrew={disposeThrew})");
                Check(!reentrantThrew && disposeCount == 1,
                    $"Dispose inside a cancel callback is a no-op and the registered resource is released once (threw={reentrantThrew}, disposeCount={disposeCount})");

                bool secondDisposeThrew = false;
                try { scope.Dispose(); } catch (Exception) { secondDisposeThrew = true; }
                Check(released && assetCleared && disposeCount == 1 && !secondDisposeThrew && snapshotAfterDispose == 0,
                    $"the scope still releases its handle and clears the snapshot; second Dispose is a no-op (released={released}, disposeCount={disposeCount}, secondThrew={secondDisposeThrew}, snapshot={snapshotAfterDispose})");
            }
            finally
            {
                // 旧码 Dispose 抛异常时会跳过名下句柄的清理；兜底释放本用例自己加载的句柄，避免把泄漏带进后面的用例（如 E-04 的快照基线）。
                if (!handle.IsReleased) handle.Dispose();
            }
        }

        /// <summary>
        /// 同一 (key, type) 的最后一个引用释放后，类型不符的诊断必须用释放前取到的实际结果拼消息，不能读已经销毁的句柄。
        /// 反射构造一个 RefCount=1 的私有 Entry，句柄用已经完成的 LoadAssetAsync&lt;GameObject&gt;，再按 Texture2D 取结果。
        /// </summary>
        async UniTask MismatchedTypeDiagnostic()
        {
            Debug.Log("[AssetSmokeTest] -- MismatchedTypeDiagnostic");
            await Settle();
            int snapshotBefore = _manager.Snapshot().Count; // 只比较本用例注入前/后的差，不受其它用例遗留条目影响

            var op = Addressables.LoadAssetAsync<GameObject>(Key);
            for (int frames = 0; !op.IsDone && frames < 300; frames++) await UniTask.Yield();
            if (!op.IsDone || op.Status != AsyncOperationStatus.Succeeded)
            {
                Check(false, $"could not load '{Key}' for the mismatch diagnostic (done={op.IsDone}, status={op.Status})");
                if (op.IsValid()) Addressables.Release(op);
                return;
            }

            var entryType = typeof(AddressablesAssetManager).GetNestedType("Entry", BindingFlags.NonPublic);
            if (entryType == null)
            {
                Check(false, "the private Entry type was not found");
                if (op.IsValid()) Addressables.Release(op);
                return;
            }

            var entry = Activator.CreateInstance(entryType, true);
            entryType.GetField("Key").SetValue(entry, Key);
            entryType.GetField("Type").SetValue(entry, typeof(Texture2D));
            entryType.GetField("Handle").SetValue(entry, (AsyncOperationHandle)op); // SetValue 不套用户定义的隐式转换
            entryType.GetField("RefCount").SetValue(entry, 1);
            var entries = (IDictionary)typeof(AddressablesAssetManager)
                .GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_manager);
            entries.Add((Key, typeof(Texture2D)), entry);

            string message = null;
            int snapshotAfter = -1;
            try
            {
                typeof(AddressablesAssetManager).GetMethod("ResultOf", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(_manager, new object[] { entry, typeof(Texture2D) });
            }
            catch (TargetInvocationException e) { message = e.InnerException?.Message; }
            finally
            {
                // 先记录 ResultOf 调用后的快照再无条件清理本用例注入的条目/句柄；对比的是本用例自己的基线，不是全局 0。
                snapshotAfter = _manager.Snapshot().Count;
                entries.Remove((Key, typeof(Texture2D)));
                if (op.IsValid()) Addressables.Release(op);
            }

            Check(message != null && message.Contains("not a Texture2D") && snapshotAfter == snapshotBefore,
                $"a mismatched type reports the actual type before releasing the last reference (message={message ?? "none"}, snapshotBefore={snapshotBefore}, snapshotAfter={snapshotAfter})");
        }

        /// <summary>
        /// 签名 catalog 暂存入口的边界：空字节/非法 JSON 在解析/注册前拒绝；拒绝路径不得增加 locator 注册计数。
        /// 真实验签/绑定/摘要拒绝在签名源夹具和 Windows Player 证据里；这里只锁定“只有已验证字节才进解析”的入口契约。
        /// </summary>
        async UniTask StageCatalogDiagnostics()
        {
            Debug.Log("[AssetSmokeTest] -- StageCatalogDiagnostics");
            await Settle();

            var before = _manager.CatalogRegistrationCounts;
            string emptyMessage = null;
            try { await _manager.StageVerifiedCatalogAsync(Array.Empty<byte>(), "http://example.invalid/catalog.json", "hash", "sha"); }
            catch (ArgumentException e) { emptyMessage = e.Message; }
            var afterEmpty = _manager.CatalogRegistrationCounts;
            Check(emptyMessage != null && afterEmpty.Registers == before.Registers,
                $"staging empty verified bytes is rejected before parsing/registering (message={emptyMessage ?? "none"}, registers {before.Registers}->{afterEmpty.Registers})");

            string jsonMessage = null;
            try
            {
                await _manager.StageVerifiedCatalogAsync(System.Text.Encoding.UTF8.GetBytes("{ this is not a catalog"),
                    "http://example.invalid/catalog.json", "hash", "sha");
            }
            catch (InvalidOperationException e) { jsonMessage = e.Message; }
            var afterJson = _manager.CatalogRegistrationCounts;
            Check(jsonMessage != null && jsonMessage.Contains("could not be parsed") && afterJson.Registers == before.Registers,
                $"bad catalog JSON is rejected before locator registration (message={jsonMessage ?? "none"}, registers {before.Registers}->{afterJson.Registers})");
        }

        /// <summary>计释放次数，测重入 Dispose 时不能多释放一次。</summary>
        sealed class CountingDisposable : IDisposable
        {
            public int DisposeCount { get; private set; }
            public void Dispose() => DisposeCount++;
        }

        /// <summary>只用于 StageCatalog 诊断的假 locator：没有 key，CatalogLocation 由 Addressables.AddResourceLocator 挂上。</summary>
        sealed class EmptyLocator : IResourceLocator
        {
            public EmptyLocator(string id) { LocatorId = id; }
            public string LocatorId { get; }
            public IEnumerable<object> Keys => Array.Empty<object>();
            public bool Locate(object key, Type type, out IList<IResourceLocation> locations)
            {
                locations = null;
                return false;
            }
#if ENABLE_BINARY_CATALOG
            public IEnumerable<IResourceLocation> AllLocations => Array.Empty<IResourceLocation>();
#endif
        }

        /// <summary>
        /// 上一个用例刚释放完，同一帧里再加载同一个 key，会同步完成，取不到"加载中途"（Fast Mode 和 Simulate Groups 都如此）。
        /// 隔几帧让底层真正卸载完再开始。
        /// </summary>
        static UniTask Settle() => UniTask.DelayFrame(5);

        int RefCount()
        {
            var snap = _manager.Snapshot();
            return snap.Count > 0 ? snap[0].RefCount : 0;
        }

        async UniTask PreCancelledToken()
        {
            Debug.Log("[AssetSmokeTest] -- PreCancelledToken");
            var cts = new CancellationTokenSource();
            cts.Cancel();

            bool cancelled = false;
            try { (await _manager.LoadAsync<GameObject>(Key, cts.Token)).Dispose(); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "already-cancelled token throws OperationCanceledException");
            Check(_manager.Snapshot().Count == 0, "no entry created for pre-cancelled load");
            cts.Dispose();
        }

        /// <summary>
        /// pending 表示取消发生时加载确实还在进行中（真正的"中途取消"），此时必须抛出取消异常，否则 FAIL。
        /// 如果加载在取消之前就已同步完成（例如刚释放某个 key 的同一帧里又加载它），
        /// 就没有可取消的东西，只打 NOTE，不算通过也不算失败。用例开头的 Settle() 就是为了避免这种情况。
        /// </summary>
        static void CheckCancel(bool pending, bool cancelled, string message)
        {
            if (pending) Check(cancelled, $"[mid-load] {message}");
            else Debug.LogWarning($"[AssetSmokeTest] NOTE: load already finished before cancel, mid-load cancel NOT exercised: {message}");
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
