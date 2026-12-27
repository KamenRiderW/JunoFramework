using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Pooling;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Generated;
using JunoFramework.Gameplay.TargetPractice;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量对象池预热时实例化、第一次取出各要多久，用来定每帧预热几个。
    /// 量的是预热对帧时间的影响，用来定 PrefabPool.PrewarmAsync 的 perFrame；来历：docs/decisions/performance-and-memory.md。
    /// 开发者面板的 "Prewarm Benchmark" 按钮或命令行参数 -runPrewarmBenchmark 触发（安卓：am start ... -e unity "-runPrewarmBenchmark"）。
    /// 进打靶场景并暂停（不让它自己生成靶子），对靶子、子弹、火花三种预制体各测：
    /// - 实例化：一次同步建 Count 个（在停用的池根节点下，不跑 Awake），平均每个多少毫秒；
    /// - 第一次激活：把这些实例一次全部 Get（Awake / OnEnable / 粒子、动画初始化），平均每个多少毫秒；
    /// - 再次取出：归还后再全部 Get 一次（每次 Get 都有的开销，例如 PooledEffect 的 Animator.Rebind），平均每个多少毫秒；
    /// - 按不同 perFrame 分帧预热 Count 个时，每帧那一批的耗时（最大 / 平均）。
    /// 结果打 [PrewarmBenchmark] 日志（一行一项，最后一条 SUMMARY），开发者模式下弹对话框。测完回主场景。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class PoolPrewarmBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Prewarm Benchmark";
        public const string RunArgument = "-runPrewarmBenchmark";

        const int Count = 32;
        static readonly int[] PerFrameValues = { 1, 2, 4, 8, 16 };
        static readonly string[] Keys = { AssetKeys.Char_PracticeTarget, AssetKeys.FX_PracticeBullet, AssetKeys.FX_PracticeHit };
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Object pool prewarm in Target Practice.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("PoolPrewarmBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<PoolPrewarmBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            TargetPracticeEntry entry = null;
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null,
                    cancellationToken: destroyCancellationToken);
                if (Services.Scenes.CurrentSceneKey != AssetKeys.Scene_TargetPractice)
                    await GameFlow.EnterGameplayAsync(AssetKeys.Scene_TargetPractice);
                entry = Services.Scenes.CurrentEntry as TargetPracticeEntry;
                if (entry == null) throw new InvalidOperationException("could not enter Scene/TargetPractice");
                entry.Pause(); // 不让它自己生成靶子；timeScale = 0 不影响按帧的测量

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {Screen.currentResolution.refreshRateRatio.value:F0} Hz, count {Count}");
                foreach (var key in Keys) await MeasureAsync(key, summary);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[PrewarmBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
            }

            // 回主场景（测失败了也回，不留在暂停着的打靶场景里）
            if (entry != null && entry == Services.Scenes.CurrentEntry)
            {
                try
                {
                    if (!await entry.QuitAsync()) summary.AppendLine("(could not return to the main scene)");
                }
                catch (Exception e) { summary.AppendLine($"(could not return to the main scene: {e.Message})"); }
            }

            Debug.Log($"[PrewarmBenchmark] SUMMARY\n{summary}");
            DevOverlay.ShowDialogAsync("Prewarm benchmark", summary.ToString(), OkButton, 0).Forget();
            Destroy(gameObject);
        }

        async UniTask MeasureAsync(string key, StringBuilder summary)
        {
            var ct = destroyCancellationToken;

            // 实例化 + 第一次激活。先建一个预热（JIT、着色器等只发生一次的开销不算进去）。
            double instantiateMs, activateMs, reuseMs;
            using (var scope = Services.Assets.CreateScope("PrewarmBenchmark"))
            {
                var pool = await PrefabPool.CreateAsync(scope, key, new PoolOptions { MaxInactive = 256 }, ct);
                await pool.PrewarmAsync(1, 1, null, ct);
                pool.Release(pool.Get(new Vector3(0f, -100f, 0f), Quaternion.identity));
                await UniTask.NextFrame(ct);

                var sw = Stopwatch.StartNew();
                await pool.PrewarmAsync(Count + 1, Count, null, ct); // 第一批同步建完，不跨帧
                instantiateMs = sw.Elapsed.TotalMilliseconds / Count;

                var instances = new List<GameObject>(Count + 1);
                sw.Restart();
                for (int i = 0; i < Count + 1; i++) instances.Add(pool.Get(new Vector3(0f, -100f, 0f), Quaternion.identity));
                activateMs = sw.Elapsed.TotalMilliseconds / (Count + 1);
                foreach (var instance in instances) pool.Release(instance);
                await UniTask.NextFrame(ct);

                // 再次取出（已经激活过的实例）：每次 Get 都有的开销（PooledEffect 的重置，例如 Animator.Rebind）。
                instances.Clear();
                sw.Restart();
                for (int i = 0; i < Count + 1; i++) instances.Add(pool.Get(new Vector3(0f, -100f, 0f), Quaternion.identity));
                reuseMs = sw.Elapsed.TotalMilliseconds / (Count + 1);
                foreach (var instance in instances) pool.Release(instance);
                await UniTask.NextFrame(ct);
            }

            var line = new StringBuilder($"{key}: instantiate {instantiateMs:F3} ms/each, first activation {activateMs:F3} ms/each, reuse (Get) {reuseMs:F3} ms/each; per-frame batch (max/avg ms):");
            foreach (int perFrame in PerFrameValues)
            {
                using (var scope = Services.Assets.CreateScope("PrewarmBenchmark"))
                {
                    var pool = await PrefabPool.CreateAsync(scope, key, new PoolOptions { MaxInactive = 256 }, ct);
                    double max = 0, total = 0;
                    int frames = 0;
                    var sw = new Stopwatch();
                    // 和 PrewarmAsync(Count, perFrame) 一样每帧建 perFrame 个；每批单独计时（PrewarmAsync 的第一批是同步的）。
                    while (pool.CountInactive < Count)
                    {
                        int target = Math.Min(Count, pool.CountInactive + perFrame);
                        sw.Restart();
                        await pool.PrewarmAsync(target, perFrame, null, ct);
                        double ms = sw.Elapsed.TotalMilliseconds;
                        max = Math.Max(max, ms);
                        total += ms;
                        frames++;
                        await UniTask.NextFrame(ct);
                    }
                    line.Append($" {perFrame}→{max:F2}/{total / frames:F2}");
                }
            }
            Debug.Log($"[PrewarmBenchmark] {line}");
            summary.AppendLine(line.ToString());
        }

    }
}
