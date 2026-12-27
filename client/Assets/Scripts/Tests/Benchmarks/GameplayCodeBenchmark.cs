using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：同一份"敌人"代码随包、热更各放一批，量每帧花的时间，帮着定玩法代码放哪边。
    /// 先量再定。同一份"敌人"代码，随包一份（JunoFramework.Dev 的 GameplayBenchAot / GameplayBenchEnemyAot）、
    /// 热更一份（本程序集的 GameplayBenchHot / GameplayBenchEnemyHot），在试验场景 Test/Sandbox 里各放 N 个（10 / 30 / 100），量每帧这段代码花多少时间。
    /// IL2CPP 平台上热更的是 HybridCLR 解释执行的；Editor、Windows（Mono）上两边都是即时编译，应该差不多。开发包、Editor 里能用（正式包量不了）。
    /// 两种驱动方式：
    /// - **集中一个循环**：一帧调一次 TickAll，两份每帧都跑、轮流先后，各自用 Stopwatch 计时。两份的每个敌人最后应该在同一个位置（逐个比、取最大距离，核对代码确实一样）。
    /// - **每个敌人自己的 Update**：Update 阶段的总时间（UniTask 插在 Update 阶段最前和最后的两个时机之间，夹着所有脚本的 Update）；
    ///   "都不跑 / 随包的跑 / 热更的跑"三段轮流（每轮换一次先后），每段开头敌人回家、玩家回起点（各段看到的局面一样），减去"都不跑"那段，
    ///   包括引擎调每个脚本 Update 的开销。
    /// 每帧的时间按固定的 1/60 秒推进（结果可复现、不受帧率影响）。敌人在 Ignore Raycast 层（视线只被柱子挡），"玩家"绕着场地中心转圈。
    /// 触发：开发者面板 "Gameplay Code Benchmark"、命令行参数 -runGameplayCodeBenchmark（安卓：am start ... -e unity "-runGameplayCodeBenchmark"）、
    /// WebGL 网址参数 ?runGameplayCodeBenchmark。会切到试验场景，测完回原来的场景。结果打 [GameplayCodeBenchmark] 日志（一条 SUMMARY，再每行一条
    /// "[GameplayCodeBenchmark] | ..."），测完弹对话框。
    /// </summary>
    public sealed class GameplayCodeBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Gameplay Code Benchmark";
        public const string RunArgument = "-runGameplayCodeBenchmark";

        const string SceneKey = AssetKeys.Test_Sandbox;
        const string EnemyKey = AssetKeys.Test_BenchEnemy;
        static readonly int[] Counts = { 10, 30, 100 };
        const int GridSide = 10; // 10 × 10 个家，等于 Counts 的最大值
        const int WarmupFrames = 60;
        const int LoopFrames = 300;
        const int SegmentFrames = 20;
        const int SegmentSkip = 3; // 每段开头几帧刚切换，不算
        const int SegmentRounds = 11; // 第一轮当热身，不算
        const float FixedDelta = 1f / 60f;
        const float PlayerSpeed = 4f;
        const float PlayerPathFactor = 0.6f; // 玩家绕圈的半径 = 场地半边长 × 它
        const float HomeAreaFactor = 0.8f; // 敌人的家摆在场地半边长 × 它的范围里
        const int IgnoreRaycastLayer = 2;
        const int Seed = 19;
        const float AwayDistance = 0.5f;
        const double BudgetMs = 2.0;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        GameplayBenchEnemyAot[] _aot;
        GameplayBenchEnemyHot[] _hot;
        Vector3[] _homes;
        Transform _player;
        Vector3 _center;
        float _radius;
        float _angle;
        int _sightMask;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Built-in vs hot-update \"enemies\" per frame, in Sandbox.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject(nameof(GameplayCodeBenchmark));
            DontDestroyOnLoad(go);
            go.AddComponent<GameplayCodeBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            var ct = destroyCancellationToken;
            string returnTo = null;
            AssetScope scope = null;
            GameObject root = null;
            try
            {
                Application.runInBackground = true; // 和冒烟测试一样：窗口失焦、Editor 在后台时也接着跑
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                if (Services.Scenes.CurrentSceneKey != SceneKey)
                {
                    returnTo = Services.Scenes.CurrentSceneKey;
                    await Services.Scenes.LoadAsync(SceneKey);
                }
                var entry = Services.Scenes.CurrentEntry as SandboxEntry;
                if (entry == null) throw new InvalidOperationException($"the sandbox scene '{SceneKey}' did not load (current scene: {Services.Scenes.CurrentSceneKey})");

                scope = Services.Assets.CreateScope(nameof(GameplayCodeBenchmark));
                var prefab = await scope.LoadAsync<GameObject>(EnemyKey, ct);
                root = new GameObject("GameplayCodeBenchmark Objects");
                SceneManager.MoveGameObjectToScene(root, entry.gameObject.scene);
                Setup(entry, prefab, root.transform);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; code: {CodeLoader.Source}; " +
                                   $"ms per frame, median / mean; timer step {TimerStepMs():F4} ms (medians under a few steps mean little, use the means)");
                foreach (int n in Counts)
                {
                    var loop = await MeasureLoopAsync(n, ct);
                    summary.AppendLine($"{n} enemies, one loop: built in {loop.Aot}, hot {loop.Hot}, hot / built in = {Ratio(loop.Hot, loop.Aot)}; " +
                                       (loop.Difference < 0.001f ? "same positions" : $"POSITIONS DIFFER by up to {loop.Difference:F4} m") +
                                       $"; {loop.Away:F1} of {n} away from home on average");
                    var own = await MeasureOwnUpdateAsync(n, ct);
                    summary.AppendLine($"{n} enemies, own Update each: built in {own.Aot}, hot {own.Hot}, hot / built in = {Ratio(own.Hot, own.Aot)} " +
                                       $"(Update phase minus {own.Idle.Median:F3} ms without enemies)");
                }
                summary.AppendLine($"Rule of thumb (game layer item 19): hot at 30 enemies on the Android test device within {BudgetMs:F0} ms per frame -> " +
                                   "gameplay code all hot; above -> a built-in assembly for the per-frame layer");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[GameplayCodeBenchmark] failed: {e}");
            }
            finally
            {
                if (root != null) Destroy(root);
                scope?.Dispose();
                _running = false;
            }

            if (returnTo != null)
            {
                try
                {
                    await Services.Scenes.LoadAsync(returnTo);
                }
                catch (Exception e)
                {
                    summary.AppendLine($"(could not return to '{returnTo}': {e.Message})");
                }
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[GameplayCodeBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[GameplayCodeBenchmark] | " + line.TrimEnd());
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (this != null) Destroy(gameObject);
        }

        /// <summary>两份敌人各 GridSide² 个（家在场地里打散，前 N 个也分散），外加一个"玩家"；都在 Ignore Raycast 层、先关着。</summary>
        void Setup(SandboxEntry entry, GameObject prefab, Transform root)
        {
            _center = entry.ArenaCenter;
            float half = entry.ArenaHalfSize;
            _radius = half * PlayerPathFactor;
            _sightMask = entry.ObstacleLayers;

            float span = half * HomeAreaFactor;
            var homes = new Vector3[GridSide * GridSide];
            for (int z = 0; z < GridSide; z++)
            for (int x = 0; x < GridSide; x++)
                homes[z * GridSide + x] = _center + new Vector3(Mathf.Lerp(-span, span, x / (GridSide - 1f)), 0f, Mathf.Lerp(-span, span, z / (GridSide - 1f)));
            var random = new System.Random(Seed);
            for (int i = homes.Length - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                var swap = homes[i];
                homes[i] = homes[j];
                homes[j] = swap;
            }

            _homes = homes;
            _aot = new GameplayBenchEnemyAot[homes.Length];
            _hot = new GameplayBenchEnemyHot[homes.Length];
            for (int i = 0; i < homes.Length; i++)
            {
                _aot[i] = Spawn(prefab, root, $"Built-in {i}").AddComponent<GameplayBenchEnemyAot>();
                _aot[i].enabled = false;
                _aot[i].Init(homes[i]);
                _hot[i] = Spawn(prefab, root, $"Hot {i}").AddComponent<GameplayBenchEnemyHot>();
                _hot[i].enabled = false;
                _hot[i].Init(homes[i]);
            }
            _player = Spawn(prefab, root, "Player").transform;
            _player.gameObject.SetActive(true);
        }

        static GameObject Spawn(GameObject prefab, Transform parent, string name)
        {
            var go = Instantiate(prefab, parent);
            go.name = name;
            foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = IgnoreRaycastLayer;
            go.SetActive(false);
            return go;
        }

        /// <summary>只留前 n 个敌人（两份都是），组件关着、回到家里；玩家回到起点。</summary>
        void Prepare(int n)
        {
            for (int i = 0; i < _aot.Length; i++)
            {
                bool on = i < n;
                _aot[i].enabled = false;
                _hot[i].enabled = false;
                _aot[i].gameObject.SetActive(on);
                _hot[i].gameObject.SetActive(on);
            }
            ResetScene(n);
        }

        /// <summary>前 n 个敌人（两份）回到家里、待机；玩家回到起点。</summary>
        void ResetScene(int n)
        {
            for (int i = 0; i < n; i++)
            {
                _aot[i].ResetToHome();
                _hot[i].ResetToHome();
            }
            _angle = 0f;
            AdvancePlayer(0f);
        }

        void AdvancePlayer(float dt)
        {
            _angle += PlayerSpeed / _radius * dt;
            var position = _center + new Vector3(Mathf.Cos(_angle), 0f, Mathf.Sin(_angle)) * _radius;
            _player.position = position;
            GameplayBenchEnemyAot.Player = position;
            GameplayBenchEnemyAot.DeltaTime = FixedDelta;
            GameplayBenchEnemyAot.SightMask = _sightMask;
            GameplayBenchEnemyHot.Player = position;
            GameplayBenchEnemyHot.DeltaTime = FixedDelta;
            GameplayBenchEnemyHot.SightMask = _sightMask;
        }

        async UniTask<Result> MeasureLoopAsync(int n, CancellationToken ct)
        {
            Prepare(n);
            var aot = new List<double>(LoopFrames);
            var hot = new List<double>(LoopFrames);
            long away = 0;
            for (int frame = 0; frame < WarmupFrames + LoopFrames; frame++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, ct);
                AdvancePlayer(FixedDelta);
                double aotMs, hotMs;
                if ((frame & 1) == 0)
                {
                    aotMs = TimeAot(n);
                    hotMs = TimeHot(n);
                }
                else
                {
                    hotMs = TimeHot(n);
                    aotMs = TimeAot(n);
                }
                if (frame < WarmupFrames) continue;
                aot.Add(aotMs);
                hot.Add(hotMs);
                away += CountAway(n);
            }
            // 两份逐个比（加起来再比的话，相反的偏差会抵消）：取最大的距离
            float difference = 0f;
            for (int i = 0; i < n; i++) difference = Mathf.Max(difference, Vector3.Distance(_aot[i].transform.position, _hot[i].transform.position));
            return new Result { Aot = new Stats(aot), Hot = new Stats(hot), Difference = difference, Away = (float)away / LoopFrames };
        }

        /// <summary>离开家的敌人数（在追、在攻击或在回家的路上）：说明这段时间敌人确实在动，不是一直待机。</summary>
        int CountAway(int n)
        {
            int count = 0;
            for (int i = 0; i < n; i++)
                if ((_aot[i].transform.position - _homes[i]).sqrMagnitude > AwayDistance * AwayDistance) count++;
            return count;
        }

        double TimeAot(int n)
        {
            long start = Stopwatch.GetTimestamp();
            GameplayBenchAot.TickAll(_aot, n);
            return Milliseconds(start);
        }

        double TimeHot(int n)
        {
            long start = Stopwatch.GetTimestamp();
            GameplayBenchHot.TickAll(_hot, n);
            return Milliseconds(start);
        }

        /// <summary>
        /// "都不跑 / 随包的跑 / 热更的跑"三段轮流，每帧量整个 Update 阶段；返回都不跑的那段，和另外两段减去它以后的值。
        /// 每轮换一次三段的先后（第 r 轮从第 r % 3 种开始），每段开头敌人回家、玩家回起点：两份看到的局面一样，不会一份总在"玩家走远了"的时候跑。
        /// </summary>
        async UniTask<Result> MeasureOwnUpdateAsync(int n, CancellationToken ct)
        {
            Prepare(n);
            var samples = new[] { new List<double>(), new List<double>(), new List<double>() };
            for (int round = 0; round < SegmentRounds; round++)
            {
                for (int step = 0; step < 3; step++)
                {
                    int mode = (round + step) % 3;
                    ResetScene(n);
                    for (int i = 0; i < n; i++)
                    {
                        _aot[i].enabled = mode == 1;
                        _hot[i].enabled = mode == 2;
                    }
                    for (int frame = 0; frame < SegmentFrames; frame++)
                    {
                        await UniTask.Yield(PlayerLoopTiming.Update, ct); // Update 阶段最前面，在所有脚本的 Update 之前
                        AdvancePlayer(FixedDelta);
                        long start = Stopwatch.GetTimestamp();
                        await UniTask.Yield(PlayerLoopTiming.LastUpdate, ct); // 同一帧 Update 阶段最后面
                        double ms = Milliseconds(start);
                        if (round > 0 && frame >= SegmentSkip) samples[mode].Add(ms);
                    }
                }
            }
            for (int i = 0; i < n; i++)
            {
                _aot[i].enabled = false;
                _hot[i].enabled = false;
            }
            var idle = new Stats(samples[0]);
            return new Result { Idle = idle, Aot = new Stats(samples[1]).Minus(idle), Hot = new Stats(samples[2]).Minus(idle) };
        }

        static double Milliseconds(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        /// <summary>计时器最小能分辨的间隔（浏览器会把时间取整，比如 Chrome 上是 0.1 ms）：连着读，取读数变化的最小一步。</summary>
        static double TimerStepMs()
        {
            long previous = Stopwatch.GetTimestamp();
            long step = long.MaxValue;
            int changes = 0;
            for (int i = 0; i < 10_000_000 && changes < 20; i++)
            {
                long now = Stopwatch.GetTimestamp();
                if (now == previous) continue;
                step = Math.Min(step, now - previous);
                previous = now;
                changes++;
            }
            return step == long.MaxValue ? double.NaN : step * 1000.0 / Stopwatch.Frequency;
        }

        static string Ratio(Stats hot, Stats aot) => aot.Mean > 0.0005 ? $"{hot.Mean / aot.Mean:F1}x (means)" : "n/a";

        /// <summary>一种驱动方式、一个 N 的结果（用类不用值类型元组：IL2CPP 上热更的值类型作泛型参数要补充元数据，这里不去碰它）。</summary>
        sealed class Result
        {
            public Stats Aot;
            public Stats Hot;
            public Stats Idle;
            public float Difference;
            public float Away;
        }

        sealed class Stats
        {
            public readonly double Median;
            public readonly double Mean;

            public Stats(List<double> samples)
            {
                samples.Sort();
                Median = samples.Count > 0 ? samples[samples.Count / 2] : 0.0;
                double sum = 0.0;
                foreach (double s in samples) sum += s;
                Mean = samples.Count > 0 ? sum / samples.Count : 0.0;
            }

            Stats(double median, double mean)
            {
                Median = median;
                Mean = mean;
            }

            public Stats Minus(Stats other) => new Stats(Median - other.Median, Mean - other.Mean);

            public override string ToString() => $"{Median:F3} / {Mean:F3} ms";
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
