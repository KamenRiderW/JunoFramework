using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Pooling;
using JunoFramework.Game;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Preload 组：测预加载以后再加载直接拿到、加载失败时跳过或重试、中途还掉作用域不漏。
    /// 测的是核心层，用自己的 manager，不碰全局界面。挂到场景任意物体上，进入 Play 模式自动运行，
    /// 结果看 Console 里的 [PreloadSmokeTest] 日志。失败分支用 FlakyAssetManager 模拟。
    /// 预期的额外日志：9 条 [Preload] 错误（各用例标注了数量）和 1 条 "expected test exception from a failure handler" 异常，其余不应出现。
    /// </summary>
    public class PreloadSmokeTest : MonoBehaviour
    {
        const string Tag = "[PreloadSmokeTest]";

        const string Label = AssetLabels.Preload_Test;

        static readonly AssetLocation[] Expected =
        {
            new AssetLocation(AssetKeys.Test_TestCube, typeof(GameObject)),
            new AssetLocation(AssetKeys.Test_TestPoolItem, typeof(GameObject)),
            new AssetLocation(AssetKeys.Test_TestPoolUi, typeof(GameObject)),
            new AssetLocation(AssetKeys.Test_TestSprite, typeof(Texture2D)),
            new AssetLocation(AssetKeys.Test_TestSprite, typeof(Sprite)),
        };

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
                _manager = new AddressablesAssetManager("PreloadSmokeTest");
                await _manager.InitializeAsync();
                Debug.Log("[PreloadSmokeTest] initialized");

                await Resolve();
                await PreloadThenLoadHitsCache();
                await EmptyAndUnknownLabels();
                await MultipleLabelsDeduplicated();
                await CancelledByScopeDispose();
                await FailuresWithoutHandler();
                await RetryThenSucceed();
                await SkipAllClosesPendingPromptsAndLaterFailures();
                await HandlerExceptionCountsAsSkip();
                await CancelWhileHandlerWaits();
                await PrewarmReportsProgress();
                LoadingProgressRanges();

                Debug.Log("[PreloadSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[PreloadSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                SmokeTestQueue.Exit();
            }
        }

        async UniTask Resolve()
        {
            Debug.Log("[PreloadSmokeTest] -- Resolve");
            var locations = await _manager.ResolveLabelAsync(Label);
            var set = new HashSet<AssetLocation>(locations);
            Check(locations.Count == Expected.Length && Expected.All(set.Contains),
                $"Preload_Test resolves to the 5 expected (key, type) pairs: {string.Join(", ", locations)}");
            Check(locations.Count(l => l.Key == AssetKeys.Test_TestSprite) == 2, "the sprite texture yields two locations (Texture2D and Sprite)");
        }

        async UniTask PreloadThenLoadHitsCache()
        {
            Debug.Log("[PreloadSmokeTest] -- PreloadThenLoadHitsCache");
            var scope = _manager.CreateScope("Preload");
            var reports = new List<float>();
            var result = await scope.PreloadAsync(Label, new Recorder(reports));
            Check(result.Total == 5 && result.Loaded == 5 && result.Failures.Count == 0, $"all loaded: {result}");
            Check(reports.Count == 7 && reports[0] == 0f && reports[reports.Count - 1] == 1f && IsMonotonic(reports),
                $"progress: 0, one report per item, then 1, never decreasing ({Format(reports)})");
            Check(Expected.All(e => RefCount(e.Key, e.Type) == 1) && _manager.Snapshot().Count == 5, "each (key, type) is held once by the scope");

            var cube = _manager.LoadAsync<GameObject>(AssetKeys.Test_TestCube);
            Check(cube.Status == UniTaskStatus.Succeeded, "after preload, LoadAsync<GameObject> completes in the same frame");
            var cubeHandle = await cube;
            Check(RefCount(AssetKeys.Test_TestCube, typeof(GameObject)) == 2, "and shares the preloaded entry (refCount 2)");

            var sprite = _manager.LoadAsync<Sprite>(AssetKeys.Test_TestSprite);
            Check(sprite.Status == UniTaskStatus.Succeeded, "LoadAsync<Sprite> on the sprite texture also hits the cache");
            var spriteHandle = await sprite;
            Check(spriteHandle.Asset is Sprite, "and returns a Sprite");

            var untyped = _manager.LoadAsync(AssetKeys.Test_TestPoolItem, typeof(GameObject));
            Check(untyped.Status == UniTaskStatus.Succeeded, "LoadAsync(key, Type) hits the same cache");
            var untypedHandle = await untyped;
            Check(untypedHandle.Asset is GameObject && RefCount(AssetKeys.Test_TestPoolItem, typeof(GameObject)) == 2,
                "LoadAsync(key, typeof(GameObject)) and LoadAsync<GameObject>(key) share one entry");

            cubeHandle.Dispose();
            spriteHandle.Dispose();
            untypedHandle.Dispose();
            Check(Expected.All(e => RefCount(e.Key, e.Type) == 1), "releasing the extra handles goes back to refCount 1");

            scope.Dispose();
            Check(_manager.Snapshot().Count == 0, "disposing the scope releases everything it preloaded");
        }

        async UniTask EmptyAndUnknownLabels()
        {
            Debug.Log("[PreloadSmokeTest] -- EmptyAndUnknownLabels");
            Check((await _manager.ResolveLabelAsync(AssetLabels.Boot)).Count == 0, "the Boot label exists but is empty for now");
            Check((await _manager.ResolveLabelAsync("Preload_DoesNotExist")).Count == 0, "an unknown label resolves to an empty list without throwing");

            var scope = _manager.CreateScope("Empty");
            var reports = new List<float>();
            var result = await scope.PreloadAsync(AssetLabels.Boot, new Recorder(reports));
            Check(result.Total == 0 && result.Failures.Count == 0 && reports.SequenceEqual(new[] { 0f, 1f }), "an empty label preloads nothing and reports 0 then 1");
            scope.Dispose();
        }

        async UniTask MultipleLabelsDeduplicated()
        {
            Debug.Log("[PreloadSmokeTest] -- MultipleLabelsDeduplicated");
            var scope = _manager.CreateScope("Multi");
            var result = await scope.PreloadAsync(new[] { Label, AssetLabels.Boot, Label });
            Check(result.Total == 5 && result.Loaded == 5 && Expected.All(e => RefCount(e.Key, e.Type) == 1),
                "the same asset in several labels is loaded once");
            scope.Dispose();
        }

        async UniTask CancelledByScopeDispose()
        {
            Debug.Log("[PreloadSmokeTest] -- CancelledByScopeDispose");
            var flaky = new FlakyAssetManager(_manager) { DelayFrames = 3 };
            var scope = flaky.CreateScope("Cancel");
            var task = scope.PreloadAsync(Label);
            await UniTask.Yield();
            Check(task.Status == UniTaskStatus.Pending, "the preload is still in progress");

            scope.Dispose();
            bool threw = false;
            try { await task; }
            catch (OperationCanceledException) { threw = true; }
            Check(threw, "disposing the scope mid-preload throws OperationCanceledException");

            await UniTask.DelayFrame(5);
            Check(_manager.Snapshot().Count == 0, "no leaks after the cancelled preload");
        }

        async UniTask FailuresWithoutHandler()
        {
            Debug.Log("[PreloadSmokeTest] -- FailuresWithoutHandler (expect 2 [Preload] errors)");
            var flaky = new FlakyAssetManager(_manager);
            flaky.FailKey(AssetKeys.Test_TestCube, int.MaxValue);
            flaky.FailKey(AssetKeys.Test_TestPoolUi, int.MaxValue);

            var scope = flaky.CreateScope("NoHandler");
            var reports = new List<float>();
            var result = await scope.PreloadAsync(Label, new Recorder(reports));
            var failed = new HashSet<string>(result.Failures.Select(f => f.Location.Key));
            Check(result.Total == 5 && result.Loaded == 3 && result.Failures.Count == 2, $"no handler: failures are skipped, the rest still load ({result})");
            Check(failed.SetEquals(new[] { AssetKeys.Test_TestCube, AssetKeys.Test_TestPoolUi }) && result.Failures.All(f => f.Attempt == 1 && f.Label == Label),
                "the result lists the skipped items with label and attempt");
            Check(reports[reports.Count - 1] == 1f && IsMonotonic(reports), "skipped items count as done: progress still reaches 1");
            Check(_manager.Snapshot().Count == 3, "only the successful items are held");
            scope.Dispose();
            Check(_manager.Snapshot().Count == 0, "no leaks");
        }

        async UniTask RetryThenSucceed()
        {
            Debug.Log("[PreloadSmokeTest] -- RetryThenSucceed (expect 2 [Preload] errors)");
            var flaky = new FlakyAssetManager(_manager);
            flaky.FailKey(AssetKeys.Test_TestCube, 2);

            int calls = 0;
            PreloadFailure last = null;
            PreloadFailureHandler retry = (failure, ct) =>
            {
                calls++;
                last = failure;
                return UniTask.FromResult(PreloadDecision.Retry);
            };

            var scope = flaky.CreateScope("Retry");
            var result = await scope.PreloadAsync(Label, null, retry);
            Check(result.Loaded == 5 && result.Failures.Count == 0, $"Retry reloads the item until it succeeds ({result})");
            Check(calls == 2 && last != null && last.Attempt == 2 && last.Location.Key == AssetKeys.Test_TestCube,
                "the handler is asked once per failed attempt, with the attempt number");
            scope.Dispose();
        }

        async UniTask SkipAllClosesPendingPromptsAndLaterFailures()
        {
            Debug.Log("[PreloadSmokeTest] -- SkipAllClosesPendingPromptsAndLaterFailures (expect 3 [Preload] errors)");
            var flaky = new FlakyAssetManager(_manager);
            flaky.FailKey(AssetKeys.Test_TestCube, int.MaxValue);
            flaky.FailKey(AssetKeys.Test_TestPoolUi, int.MaxValue);
            flaky.FailKey(AssetKeys.Test_TestPoolItem, int.MaxValue, delayFrames: 10); // 在 SkipAll 之后才失败

            int calls = 0;
            bool secondCancelled = false;
            PreloadFailureHandler handler = async (failure, ct) =>
            {
                int call = ++calls;
                if (call == 1)
                {
                    await UniTask.Yield();
                    return PreloadDecision.SkipAll;
                }
                try
                {
                    await UniTask.WaitUntil(() => false, cancellationToken: ct); // 像一个还没回答的对话框
                }
                catch (OperationCanceledException)
                {
                    secondCancelled = true;
                    throw;
                }
                return PreloadDecision.Retry;
            };

            var scope = flaky.CreateScope("SkipAll");
            var result = await scope.PreloadAsync(Label, null, handler);
            Check(result.Loaded == 2 && result.Failures.Count == 3, $"SkipAll: all three failures are skipped, the rest still load ({result})");
            Check(calls == 2 && secondCancelled, "SkipAll cancels the prompt that was still waiting, and later failures are not asked about");
            scope.Dispose();
        }

        async UniTask HandlerExceptionCountsAsSkip()
        {
            Debug.Log("[PreloadSmokeTest] -- HandlerExceptionCountsAsSkip (expect 1 [Preload] error + 1 handler exception)");
            var flaky = new FlakyAssetManager(_manager);
            flaky.FailKey(AssetKeys.Test_TestCube, int.MaxValue);
            PreloadFailureHandler broken = (failure, ct) => throw new InvalidOperationException("expected test exception from a failure handler");

            var scope = flaky.CreateScope("BrokenHandler");
            var result = await scope.PreloadAsync(Label, null, broken);
            Check(result.Loaded == 4 && result.Failures.Count == 1, "a handler that throws is logged and treated as Skip");
            scope.Dispose();
        }

        async UniTask CancelWhileHandlerWaits()
        {
            Debug.Log("[PreloadSmokeTest] -- CancelWhileHandlerWaits (expect 1 [Preload] error)");
            var flaky = new FlakyAssetManager(_manager);
            flaky.FailKey(AssetKeys.Test_TestCube, int.MaxValue);
            bool handlerCancelled = false;
            PreloadFailureHandler waiting = async (failure, ct) =>
            {
                try
                {
                    await UniTask.WaitUntil(() => false, cancellationToken: ct);
                }
                catch (OperationCanceledException)
                {
                    handlerCancelled = true;
                    throw;
                }
                return PreloadDecision.Skip;
            };

            var scope = flaky.CreateScope("CancelPrompt");
            var task = scope.PreloadAsync(Label, null, waiting);
            for (int i = 0; i < 60 && flaky.SimulatedFailures == 0; i++) await UniTask.Yield();
            await UniTask.Yield();

            scope.Dispose();
            bool threw = false;
            try { await task; }
            catch (OperationCanceledException) { threw = true; }
            Check(threw && handlerCancelled, "disposing the scope while a failure prompt is open cancels the prompt and the preload");
            await UniTask.DelayFrame(3);
            Check(_manager.Snapshot().Count == 0, "no leaks");
        }

        async UniTask PrewarmReportsProgress()
        {
            Debug.Log("[PreloadSmokeTest] -- PrewarmReportsProgress");
            var scope = _manager.CreateScope("Prewarm");
            var pool = await PrefabPool.CreateAsync(scope, AssetKeys.Test_TestPoolItem, new PoolOptions { MaxInactive = 16 });

            var reports = new List<float>();
            await pool.PrewarmAsync(10, perFrame: 4, progress: new Recorder(reports));
            Check(reports.Count >= 4 && reports[0] == 0f && reports[reports.Count - 1] == 1f && IsMonotonic(reports)
                  && reports.Any(r => r > 0f && r < 1f),
                $"PrewarmAsync reports 0, intermediate steps, then 1 ({Format(reports)})");

            reports.Clear();
            await pool.PrewarmAsync(10, progress: new Recorder(reports));
            Check(reports.SequenceEqual(new[] { 0f, 1f }), "an already-full pool reports 0 then 1");
            scope.Dispose();
        }

        static void LoadingProgressRanges()
        {
            Debug.Log("[PreloadSmokeTest] -- LoadingProgressRanges");
            var progress = new LoadingProgress();
            var a = progress.Range(0f, 0.2f, "A");
            var b = progress.Range(0.2f, 1f, "B");

            a.Report(0.5f);
            Check(Approx(progress.Value, 0.1f) && progress.Stage == "A", "a range maps 0–1 into its slice and sets the stage");
            a.Report(0.25f);
            Check(Approx(progress.Value, 0.1f), "a lower report does not move the total backwards");
            b.Report(0.5f);
            Check(Approx(progress.Value, 0.6f) && progress.Stage == "B", "the next stage continues from its own slice");
            b.Slice(0.5f, 1f).Report(0.5f);
            Check(Approx(progress.Value, 0.8f), "Slice subdivides a stage (0.2 + 0.8 * 0.75)");
            b.Report(2f);
            Check(Approx(progress.Value, 1f), "reports are clamped to 1");
            progress.Reset();
            Check(progress.Value == 0f && progress.Stage == "", "Reset starts over");
        }

        int RefCount(string key, Type type)
        {
            foreach (var info in _manager.Snapshot())
            {
                if (info.Key == key && info.Type == type) return info.RefCount;
            }
            return 0;
        }

        static bool IsMonotonic(List<float> values)
        {
            for (int i = 1; i < values.Count; i++)
            {
                if (values[i] < values[i - 1]) return false;
            }
            return true;
        }

        static bool Approx(float a, float b) => Mathf.Abs(a - b) < 0.0001f;

        static string Format(List<float> values) => string.Join(", ", values.Select(v => v.ToString("0.##")));

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        /// <summary>同步记录每次报告（System.Progress 会经由 SynchronizationContext 异步回调，不适合断言）。</summary>
        sealed class Recorder : IProgress<float>
        {
            readonly List<float> _values;
            public Recorder(List<float> values) => _values = values;
            public void Report(float value) => _values.Add(value);
        }
    }
}
